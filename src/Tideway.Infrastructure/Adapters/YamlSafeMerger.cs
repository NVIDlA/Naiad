using System.Security.Cryptography;
using System.Text;
using YamlDotNet.RepresentationModel;

namespace Tideway.Infrastructure.Adapters;

public static class YamlSafeMerger
{
    public const string StartMarkerToken = "# >>> Tideway Managed Rules START";
    public const string EndMarkerToken = "# <<< Tideway Managed Rules END";
    public const string StartMarkerText = "# >>> Tideway Managed Rules START (Do Not Edit Manually) >>>";
    public const string EndMarkerText = "# <<< Tideway Managed Rules END <<<";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string MergeIntoVergeMergeYaml(
        string? existingContent,
        IReadOnlyList<string> compiledRules,
        bool ensureFindProcessAlways)
    {
        var baseText = string.IsNullOrWhiteSpace(existingContent)
            ? "# Profile Enhancement Merge Template for Clash Verge\n\nprofile:\n  store-selected: true\n\nprepend-rules:\n"
            : existingContent.Replace("\r\n", "\n");

        var lines = baseText.Split('\n').ToList();

        // 1. 移除旧的 Tideway 托管区块
        RemoveExistingManagedBlock(lines);

        // 2. 确保 find-process-mode: always（若需要）
        if (ensureFindProcessAlways)
        {
            var fpIdx = lines.FindIndex(l => l.StartsWith("find-process-mode:", StringComparison.Ordinal));
            if (fpIdx >= 0)
            {
                lines[fpIdx] = "find-process-mode: always";
            }
            else
            {
                var prIdx = lines.FindIndex(l => l.StartsWith("prepend-rules:", StringComparison.Ordinal));
                var insertAt = prIdx >= 0 ? prIdx : lines.Count;
                lines.Insert(insertAt, "find-process-mode: always");
                lines.Insert(insertAt + 1, "");
            }
        }

        // 3. 定位顶层 prepend-rules: 并检测其下原有列表项的实际缩进（0空格或2空格）
        var prependIdx = lines.FindIndex(l => l.StartsWith("prepend-rules:", StringComparison.Ordinal));
        if (prependIdx >= 0)
        {
            if (lines[prependIdx].Contains("[]"))
            {
                lines[prependIdx] = "prepend-rules:";
            }

            if (compiledRules.Count > 0)
            {
                var indent = DetectSequenceIndent(lines, prependIdx, defaultIndent: "  ");
                var block = BuildRuleBlock(compiledRules, indent);
                lines.InsertRange(prependIdx + 1, block);
            }
        }
        else if (compiledRules.Count > 0)
        {
            if (lines.Count > 0 && !string.IsNullOrWhiteSpace(lines[^1]))
            {
                lines.Add("");
            }
            lines.Add("prepend-rules:");
            lines.AddRange(BuildRuleBlock(compiledRules, "  "));
        }

        var merged = string.Join("\n", lines).TrimEnd() + "\n";
        ValidateYamlSyntax(merged);
        return merged;
    }

    /// <summary>
    /// 基于当前运行时配置（如 clash-verge.yaml），将托管规则安全注入顶层 rules: 顶部并自动匹配原列表缩进（如 Clash Verge 输出的 0 空格缩进）。
    /// </summary>
    public static string BuildRuntimeActiveConfig(
        string runtimeConfigContent,
        IReadOnlyList<string> compiledRules,
        bool ensureFindProcessAlways)
    {
        var text = runtimeConfigContent.Replace("\r\n", "\n");
        var lines = text.Split('\n').ToList();

        RemoveExistingManagedBlock(lines);

        if (ensureFindProcessAlways)
        {
            var fpIdx = lines.FindIndex(l => l.StartsWith("find-process-mode:", StringComparison.Ordinal));
            if (fpIdx >= 0)
            {
                lines[fpIdx] = "find-process-mode: always";
            }
            else
            {
                lines.Insert(0, "find-process-mode: always");
            }
        }

        // 仅匹配顶层（列 0 开始的）rules:，避免误匹配 sub-rules 或嵌套对象里的字段
        var rulesIdx = lines.FindIndex(l => l == "rules:" || l.StartsWith("rules:", StringComparison.Ordinal));
        if (rulesIdx >= 0 && compiledRules.Count > 0)
        {
            if (lines[rulesIdx].Contains("[]"))
            {
                lines[rulesIdx] = "rules:";
            }

            // 关键：自动匹配原 clash-verge.yaml 列表缩进（实测为 0 空格 "- DOMAIN-SUFFIX,..."）
            var indent = DetectSequenceIndent(lines, rulesIdx, defaultIndent: "");
            var block = BuildRuleBlock(compiledRules, indent);
            lines.InsertRange(rulesIdx + 1, block);
        }

        var result = string.Join("\n", lines).TrimEnd() + "\n";
        ValidateYamlSyntax(result);
        return result;
    }

    private static void RemoveExistingManagedBlock(List<string> lines)
    {
        while (true)
        {
            var startIdx = lines.FindIndex(l => l.TrimStart().StartsWith(StartMarkerToken, StringComparison.Ordinal));
            var endIdx = lines.FindIndex(l => l.TrimStart().StartsWith(EndMarkerToken, StringComparison.Ordinal));
            if (startIdx >= 0 && endIdx >= startIdx)
            {
                lines.RemoveRange(startIdx, endIdx - startIdx + 1);
            }
            else
            {
                break;
            }
        }
    }

    private static string DetectSequenceIndent(List<string> lines, int keyLineIndex, string defaultIndent)
    {
        for (int i = keyLineIndex + 1; i < lines.Count; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith('#')) continue;

            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed == "-")
            {
                int leadingSpaces = line.Length - trimmed.Length;
                return new string(' ', leadingSpaces);
            }

            // 遇到下一个顶层 key，说明该列表目前为空
            break;
        }
        return defaultIndent;
    }

    private static List<string> BuildRuleBlock(IReadOnlyList<string> compiledRules, string indent)
    {
        var block = new List<string>(compiledRules.Count + 2)
        {
            indent + StartMarkerText
        };
        foreach (var rule in compiledRules)
        {
            var escaped = rule.Replace("\\", "\\\\").Replace("\"", "\\\"");
            block.Add($"{indent}- \"{escaped}\"");
        }
        block.Add(indent + EndMarkerText);
        return block;
    }

    public static void ValidateYamlSyntax(string yamlContent)
    {
        var yaml = new YamlStream();
        using var reader = new StringReader(yamlContent);
        yaml.Load(reader);
    }

    public static void WriteAllTextAtomicUtf8(string targetPath, string content)
    {
        var dir = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

        var tempPath = targetPath + ".tideway.tmp";
        File.WriteAllText(tempPath, content, Utf8NoBom);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    public static string ReadAllTextUtf8(string path) => File.ReadAllText(path, Utf8NoBom);

    public static string ComputeSha256(string content)
    {
        var hash = SHA256.HashData(Utf8NoBom.GetBytes(content));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
