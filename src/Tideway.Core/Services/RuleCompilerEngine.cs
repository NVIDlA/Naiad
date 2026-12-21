using Tideway.Core.Models;

namespace Tideway.Core.Services;

public sealed class RuleCompilerEngine
{
    public const string DefaultProxyPlaceholder = "{DEFAULT_PROXY}";

    public RuleCompileResult Compile(
        IEnumerable<RoutingRule> rules,
        IReadOnlyCollection<string> availablePolicyGroups,
        string fallbackProxyGroup)
    {
        var warnings = new List<string>();
        var compiled = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasProcessRules = false;

        var policySet = new HashSet<string>(availablePolicyGroups, StringComparer.OrdinalIgnoreCase);
        var defaultProxy = string.IsNullOrWhiteSpace(fallbackProxyGroup) ? "PROXY" : fallbackProxyGroup;

        // 严格分层优先级：1. 应用+目标域名(最具体) -> 2. 全局目标域名 -> 3. 整软进程规则
        var ordered = rules
            .Where(r => r.Enabled)
            .OrderBy(r => GetScopeTier(r.Scope))
            .ThenBy(r => r.Priority)
            .ThenBy(r => r.CreatedUtc)
            .ToList();

        foreach (var rule in ordered)
        {
            var targetOutbound = ResolveActionTarget(rule, policySet, defaultProxy, warnings);
            if (targetOutbound is null) continue;

            var line = BuildMihomoRuleLine(rule, targetOutbound, out var usesProcess, warnings);
            if (string.IsNullOrWhiteSpace(line)) continue;

            if (usesProcess) hasProcessRules = true;
            if (seen.Add(line))
            {
                compiled.Add(line);
            }
        }

        return new RuleCompileResult(compiled, warnings, hasProcessRules);
    }

    private static int GetScopeTier(RuleScope scope) => scope switch
    {
        RuleScope.AppAndTarget => 0,
        RuleScope.GlobalTarget => 1,
        RuleScope.App => 2,
        _ => 3
    };

    private static string? ResolveActionTarget(
        RoutingRule rule,
        HashSet<string> policySet,
        string fallbackProxy,
        List<string> warnings)
    {
        return rule.Action switch
        {
            RuleAction.Direct => "DIRECT",
            RuleAction.Reject => "REJECT",
            RuleAction.Proxy => ResolveProxyGroup(rule.PolicyGroup, policySet, fallbackProxy, warnings),
            _ => null
        };
    }

    private static string ResolveProxyGroup(
        string? requestedGroup,
        HashSet<string> policySet,
        string fallbackProxy,
        List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(requestedGroup) ||
            string.Equals(requestedGroup, DefaultProxyPlaceholder, StringComparison.OrdinalIgnoreCase))
        {
            return fallbackProxy;
        }

        if (policySet.Count == 0 || policySet.Contains(requestedGroup))
        {
            return requestedGroup;
        }

        warnings.Add($"策略组 '{requestedGroup}' 在当前订阅中不存在，已自动降级为 '{fallbackProxy}'。");
        return fallbackProxy;
    }

    private static string? BuildMihomoRuleLine(
        RoutingRule rule,
        string targetOutbound,
        out bool usesProcess,
        List<string> warnings)
    {
        usesProcess = false;
        var processes = rule.ProcessNames
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        switch (rule.Scope)
        {
            case RuleScope.App:
            {
                if (processes.Count == 0)
                {
                    warnings.Add($"规则 {rule.Id} 缺少进程名，已跳过。");
                    return null;
                }

                usesProcess = true;
                if (processes.Count == 1)
                {
                    return $"PROCESS-NAME,{processes[0]},{targetOutbound}";
                }

                var orClause = string.Join(",", processes.Select(p => $"(PROCESS-NAME,{p})"));
                return $"OR,({orClause}),{targetOutbound}";
            }

            case RuleScope.GlobalTarget:
            {
                var targetExpr = BuildTargetCondition(rule.MatchType, rule.TargetValue);
                if (targetExpr is null)
                {
                    warnings.Add($"规则 {rule.Id} 缺少有效目标匹配值，已跳过。");
                    return null;
                }

                return $"{targetExpr},{targetOutbound}";
            }

            case RuleScope.AppAndTarget:
            {
                var targetExpr = BuildTargetCondition(rule.MatchType, rule.TargetValue);
                if (processes.Count == 0 || targetExpr is null)
                {
                    warnings.Add($"复合规则 {rule.Id} 缺少进程或目标条件，已跳过。");
                    return null;
                }

                usesProcess = true;
                string procCondition = processes.Count == 1
                    ? $"(PROCESS-NAME,{processes[0]})"
                    : $"(OR,({string.Join(",", processes.Select(p => $"(PROCESS-NAME,{p})"))}))";

                return $"AND,({procCondition},({targetExpr})),{targetOutbound}";
            }

            default:
                return null;
        }
    }

    private static string? BuildTargetCondition(TargetMatchType matchType, string? targetValue)
    {
        if (string.IsNullOrWhiteSpace(targetValue)) return null;
        var val = targetValue.Trim().TrimStart('*', '.');
        if (string.IsNullOrWhiteSpace(val)) return null;

        return matchType switch
        {
            TargetMatchType.Domain => DomainUtils.IsIpAddress(val)
                ? $"IP-CIDR,{val}/{(val.Contains(':') ? "128" : "32")},no-resolve"
                : $"DOMAIN,{val}",
            TargetMatchType.DomainSuffix => DomainUtils.IsIpAddress(val)
                ? $"IP-CIDR,{val}/{(val.Contains(':') ? "128" : "32")},no-resolve"
                : $"DOMAIN-SUFFIX,{val}",
            TargetMatchType.DomainKeyword => $"DOMAIN-KEYWORD,{val}",
            TargetMatchType.IpCidr => val.Contains('/')
                ? $"IP-CIDR,{val},no-resolve"
                : $"IP-CIDR,{val}/{(val.Contains(':') ? "128" : "32")},no-resolve",
            TargetMatchType.DstPort => $"DST-PORT,{val}",
            _ => null
        };
    }

    public static bool DoesConnectionMatchRule(ActiveConnectionView conn, RoutingRule rule)
    {
        if (rule.Scope is RuleScope.App or RuleScope.AppAndTarget)
        {
            var procMatched = rule.ProcessNames.Any(p =>
                string.Equals(p, conn.ProcessName, StringComparison.OrdinalIgnoreCase));
            if (!procMatched) return false;
        }

        if (rule.Scope is RuleScope.GlobalTarget or RuleScope.AppAndTarget)
        {
            if (string.IsNullOrWhiteSpace(rule.TargetValue)) return false;
            var target = rule.TargetValue.Trim().TrimStart('*', '.').ToLowerInvariant();
            var host = conn.Domain.ToLowerInvariant();

            return rule.MatchType switch
            {
                TargetMatchType.Domain => host == target,
                TargetMatchType.DomainSuffix => host == target || host.EndsWith("." + target, StringComparison.Ordinal),
                TargetMatchType.DomainKeyword => host.Contains(target, StringComparison.Ordinal),
                TargetMatchType.DstPort => conn.DestinationPort == target,
                TargetMatchType.IpCidr => host == target.Split('/')[0],
                _ => false
            };
        }

        return true;
    }
}
