using System.Text;
using System.Text.Json;
using Tideway.Core.Interfaces;
using Tideway.Core.Models;
using Tideway.Core.Services;
using Tideway.Infrastructure.Adapters;
using Tideway.Infrastructure.Persistence;
using Tideway.Infrastructure.Transport;
using Tideway.Infrastructure.Windows;

namespace Tideway.App.Services;

public sealed record SpeedPoint(long ProxyDown, long DirectDown, long ProxyUp, long DirectUp);

public sealed class TidewayController : IAsyncDisposable
{
    private readonly SqliteStorageRepository _storage;
    private readonly ClashDiscoveryService _discovery;
    private readonly AppGroupingEngine _grouping;
    private readonly RuleCompilerEngine _compiler;
    private readonly TrafficAggregationEngine _trafficEngine;
    private readonly ShellIconExtractor _iconExtractor;
    private readonly InstalledAppsScanner _installedScanner;
    private readonly SystemProxyController _sysProxy;

    private readonly CancellationTokenSource _cts = new();
    private readonly Queue<SpeedPoint> _speedHistory = new(64);
    private readonly object _historyLock = new();

    private IClashClientAdapter? _activeAdapter;
    private IMihomoClient? _activeClient;
    private Task? _monitorLoopTask;

    public LocalizationService Localization { get; }
    public ClientConnectionInfo? ConnectionInfo { get; private set; }
    public ProxyRunMode CurrentMode { get; private set; } = ProxyRunMode.Rule;
    public bool IsSystemProxyEnabled { get; private set; }
    public bool EnsureFindProcessAlways { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public string ThemePreference { get; set; } = "System";

    public IReadOnlyList<MihomoProxyGroup> ProxyGroups { get; private set; } = [];
    public IReadOnlyList<PresetPackDefinition> BuiltinPresets { get; private set; } = [];
    public IReadOnlyList<RoutingRule> CachedRules { get; private set; } = [];
    public HashSet<string> EnabledPresetIds { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    public RealtimeTrafficTick? LatestTick { get; private set; }
    public string? LastStatusMessage { get; private set; }

    public event Action<RealtimeTrafficTick>? TickUpdated;
    public event Action? ConnectionStateChanged;
    public event Action? RulesChanged;

    public ITrafficRepository TrafficRepo => _storage;
    public IRuleRepository RuleRepo => _storage;
    public IIconExtractor IconExtractor => _iconExtractor;

    public TidewayController()
    {
        Localization = new LocalizationService();
        _storage = new SqliteStorageRepository();
        _iconExtractor = new ShellIconExtractor();
        _installedScanner = new InstalledAppsScanner();
        _sysProxy = new SystemProxyController();
        _compiler = new RuleCompilerEngine();

        var groupPath = Path.Combine(AppContext.BaseDirectory, "presets", "app-grouping-rules.json");
        _grouping = AppGroupingEngine.LoadFromJsonFile(groupPath);

        var processResolver = new TcpTableProcessResolver();
        _trafficEngine = new TrafficAggregationEngine(processResolver, _grouping, _iconExtractor, _storage);

        _discovery = new ClashDiscoveryService([
            new ClashVergeRevAdapter(_storage),
            new GenericMihomoAdapter()
        ]);
    }

    public async Task InitializeAsync()
    {
        await _storage.InitializeAsync(_cts.Token).ConfigureAwait(false);
        await LoadSettingsAsync().ConfigureAwait(false);
        LoadBuiltinPresets();
        await RefreshRulesCacheAsync().ConfigureAwait(false);

        IsSystemProxyEnabled = _sysProxy.GetCurrentState().Enabled;

        // 后台归档超期小时数据和扫描已安装应用，不阻塞界面冷启动
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(2500, _cts.Token).ConfigureAwait(false);
                await _storage.ArchiveOldHourlyDataAsync(30, _cts.Token).ConfigureAwait(false);
                await ScanAndCacheInstalledAppsAsync(_cts.Token).ConfigureAwait(false);
            }
            catch { }
        });

        _monitorLoopTask = Task.Run(() => RunConnectionAndStreamLoopAsync(_cts.Token));
    }

    private async Task LoadSettingsAsync()
    {
        var lang = await _storage.GetSettingAsync("language").ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(lang)) Localization.SetLanguage(lang, notify: false);

        var theme = await _storage.GetSettingAsync("theme").ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(theme)) ThemePreference = theme;

        var fp = await _storage.GetSettingAsync("ensure_find_process_always").ConfigureAwait(false);
        if (bool.TryParse(fp, out var fpVal)) EnsureFindProcessAlways = fpVal;

        var ctt = await _storage.GetSettingAsync("close_to_tray").ConfigureAwait(false);
        if (bool.TryParse(ctt, out var cttVal)) CloseToTray = cttVal;
    }

    private void LoadBuiltinPresets()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "presets", "builtin-presets.json");
            if (!File.Exists(path)) return;
            var json = File.ReadAllText(path, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<PresetPackDefinition>>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            if (list is not null) BuiltinPresets = list;
        }
        catch { }
    }

    public async Task ScanAndCacheInstalledAppsAsync(CancellationToken ct = default)
    {
        AppLogger.Info("Scanner", "开始扫描本机已安装应用（单事务批量入库，图标按需懒加载）");
        var installed = await _installedScanner.ScanInstalledAppsAsync(ct).ConfigureAwait(false);
        var batch = new List<(string, string, string, string?, string?, string?, bool, string?)>(installed.Count);
        foreach (var app in installed)
        {
            if (ct.IsCancellationRequested) break;
            var (groupKey, displayName, exeName) = _grouping.ResolveGroup(
                app.ExeName, app.ExePath, app.DisplayName, app.UwpFamilyName);
            batch.Add((groupKey, displayName, exeName, app.ExePath, app.Publisher, null, app.IsUwp, app.UwpFamilyName));
        }

        await _storage.BulkUpsertAppsAsync(batch, ct).ConfigureAwait(false);
        AppLogger.Info("Scanner", $"已批量同步 {batch.Count} 个本机应用到数据库");
    }

    public string? EnsureAppIconLazy(long appId, string? existingHash, string? exePath)
    {
        var cached = _iconExtractor.GetCachedIconPath(existingHash);
        if (cached is not null) return cached;
        if (string.IsNullOrWhiteSpace(exePath)) return null;

        var newHash = _iconExtractor.EnsureCachedIcon(exePath);
        if (!string.IsNullOrWhiteSpace(newHash))
        {
            _ = Task.Run(() => _storage.UpdateAppIconHashAsync(appId, newHash));
            return _iconExtractor.GetCachedIconPath(newHash);
        }
        return null;
    }

    public async Task<bool> RedetectAsync(CancellationToken ct = default)
    {
        var found = await _discovery.AutoDiscoverAsync(ct).ConfigureAwait(false);
        if (found is null)
        {
            AppLogger.Warn("Discovery", "未自动发现运行中的 Clash 客户端");
            ConnectionInfo = null;
            ConnectionStateChanged?.Invoke();
            return false;
        }

        AppLogger.Info("Discovery", $"自动发现 {found.Value.Info.ClientName} {found.Value.Info.ClientVersion} via {found.Value.Info.Transport} (Core {found.Value.Info.CoreVersion})");
        await AttachClientAsync(found.Value.Adapter, found.Value.Info, ct).ConfigureAwait(false);
        return true;
    }

    public async Task<(bool Ok, string Message)> ConnectManualHttpAsync(string url, string? secret, CancellationToken ct = default)
    {
        try
        {
            var client = new MihomoApiClient(TransportType.Http, url, secret);
            var ver = await client.GetVersionAsync(ct).ConfigureAwait(false);
            var cfg = await client.GetConfigAsync(ct).ConfigureAwait(false);
            var adapter = _discovery.GetAdapter("generic-mihomo") ?? new GenericMihomoAdapter();
            var info = new ClientConnectionInfo(
                adapter.AdapterId,
                "Mihomo (Manual HTTP)",
                ver.Version,
                ver.Version,
                TransportType.Http,
                url,
                secret,
                null,
                cfg.MixedPort > 0 ? cfg.MixedPort : 7890,
                cfg.TunEnabled,
                _sysProxy.GetCurrentState().Enabled,
                false,
                null);

            await AttachClientAsync(adapter, info, ct).ConfigureAwait(false);
            return (true, $"已连接到 Mihomo {ver.Version}");
        }
        catch (Exception ex)
        {
            return (false, $"连接失败：{ex.Message}");
        }
    }

    private async Task AttachClientAsync(IClashClientAdapter adapter, ClientConnectionInfo info, CancellationToken ct)
    {
        if (_activeClient is not null)
        {
            try { await _activeClient.DisposeAsync().ConfigureAwait(false); } catch { }
        }

        _activeAdapter = adapter;
        ConnectionInfo = info;
        _activeClient = await adapter.CreateClientAsync(info, ct).ConfigureAwait(false);

        var cfg = await _activeClient.GetConfigAsync(ct).ConfigureAwait(false);
        CurrentMode = ParseRunMode(cfg.Mode);
        IsSystemProxyEnabled = _sysProxy.GetCurrentState().Enabled;
        ProxyGroups = await _activeClient.GetProxyGroupsAsync(ct).ConfigureAwait(false);

        ConnectionStateChanged?.Invoke();
    }

    private async Task RunConnectionAndStreamLoopAsync(CancellationToken ct)
    {
        int backoffMs = 1500;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_activeClient is null || ConnectionInfo is null)
                {
                    var ok = await RedetectAsync(ct).ConfigureAwait(false);
                    if (!ok)
                    {
                        await Task.Delay(Math.Min(backoffMs, 6000), ct).ConfigureAwait(false);
                        backoffMs = Math.Min(backoffMs + 1000, 6000);
                        continue;
                    }
                    backoffMs = 1500;
                }

                await foreach (var snap in _activeClient!.StreamConnectionsAsync(ct).ConfigureAwait(false))
                {
                    backoffMs = 1500;
                    var tick = await _trafficEngine.ProcessSnapshotAsync(snap, ct: ct).ConfigureAwait(false);
                    LatestTick = tick;

                    lock (_historyLock)
                    {
                        _speedHistory.Enqueue(new SpeedPoint(tick.ProxyDownSpeed, tick.DirectDownSpeed, tick.ProxyUpSpeed, tick.DirectUpSpeed));
                        while (_speedHistory.Count > 60) _speedHistory.Dequeue();
                    }

                    IsSystemProxyEnabled = _sysProxy.GetCurrentState().Enabled;
                    TickUpdated?.Invoke(tick);
                }

                // WebSocket 正常结束后短延迟重连
                await Task.Delay(1200, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // 若连接断开则置空触发重发现
                ConnectionInfo = null;
                if (_activeClient is not null)
                {
                    try { await _activeClient.DisposeAsync().ConfigureAwait(false); } catch { }
                    _activeClient = null;
                }
                ConnectionStateChanged?.Invoke();
                await Task.Delay(Math.Min(backoffMs, 8000), ct).ConfigureAwait(false);
                backoffMs = Math.Min(backoffMs * 2, 8000);
            }
        }
    }

    public IReadOnlyList<SpeedPoint> GetSpeedHistorySnapshot()
    {
        lock (_historyLock) return _speedHistory.ToList();
    }

    public string GetDefaultProxyGroupName()
    {
        var preferred = ProxyGroups.FirstOrDefault(g =>
            string.Equals(g.Type, "Selector", StringComparison.OrdinalIgnoreCase) &&
            !g.Name.Contains("直连", StringComparison.OrdinalIgnoreCase) &&
            !g.Name.Contains("DIRECT", StringComparison.OrdinalIgnoreCase));
        return preferred?.Name ?? ProxyGroups.FirstOrDefault()?.Name ?? "PROXY";
    }

    public async Task SetSystemProxyAsync(bool enabled)
    {
        var port = ConnectionInfo?.MixedPort ?? 7897;
        _sysProxy.SetSystemProxy(enabled, port);
        IsSystemProxyEnabled = enabled;
        ConnectionStateChanged?.Invoke();
        await Task.CompletedTask;
    }

    public async Task SetRunModeAsync(ProxyRunMode mode)
    {
        if (_activeClient is null) return;
        await _activeClient.PatchModeAsync(mode).ConfigureAwait(false);
        CurrentMode = mode;
        ConnectionStateChanged?.Invoke();
    }

    public async Task<AppEntity> RegisterManualExecutableAsync(string exePath)
    {
        var exeName = Path.GetFileName(exePath);
        var resolver = new TcpTableProcessResolver();
        var proc = resolver.ResolveFromPath(exePath);
        var (groupKey, displayName, normExe) = _grouping.ResolveGroup(exeName, exePath, proc?.ProductName);
        var iconHash = _iconExtractor.EnsureCachedIcon(exePath);
        return await _storage.UpsertAppAsync(groupKey, displayName, normExe, exePath, proc?.Publisher, iconHash, false, null).ConfigureAwait(false);
    }

    public async Task RefreshRulesCacheAsync()
    {
        CachedRules = await _storage.GetAllRulesAsync().ConfigureAwait(false);
        EnabledPresetIds = await _storage.GetEnabledPresetIdsAsync().ConfigureAwait(false);
        RulesChanged?.Invoke();
    }

    public async Task<RuleApplyResult> SetAppDefaultPolicyAsync(
        AppTrafficSummary app,
        RuleAction? action,
        string? policyGroup,
        bool disconnectExisting = true)
    {
        var existingAppRules = CachedRules
            .Where(r => r.PresetId is null && r.Scope == RuleScope.App && r.AppId == app.AppId)
            .ToList();

        foreach (var old in existingAppRules)
        {
            await _storage.DeleteRuleAsync(old.Id).ConfigureAwait(false);
        }

        RoutingRule? newRule = null;
        if (action.HasValue)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            newRule = new RoutingRule(
                Guid.NewGuid().ToString("N"),
                app.AppId,
                null,
                RuleScope.App,
                app.ProcessNames.Count > 0 ? app.ProcessNames : [app.PrimaryExeName],
                TargetMatchType.None,
                null,
                action.Value,
                action.Value == RuleAction.Proxy ? (policyGroup ?? GetDefaultProxyGroupName()) : null,
                100,
                true,
                $"App: {app.DisplayName}",
                now,
                now);
            await _storage.UpsertRuleAsync(newRule).ConfigureAwait(false);
        }

        await RefreshRulesCacheAsync().ConfigureAwait(false);
        return await ApplyAllRulesToClientAsync(
            $"SetAppPolicy:{app.DisplayName}={action?.ToString() ?? "Default"}",
            disconnectExisting ? newRule : null).ConfigureAwait(false);
    }

    public async Task<RuleApplyResult> SetSubRequestRuleAsync(
        AppTrafficSummary? app,
        string domainOrTarget,
        TargetMatchType matchType,
        RuleScope scope,
        RuleAction? action,
        string? policyGroup,
        bool disconnectExisting = true)
    {
        var normalizedTarget = domainOrTarget.Trim().TrimStart('*', '.').ToLowerInvariant();
        var existing = CachedRules.Where(r =>
            r.PresetId is null &&
            r.Scope == scope &&
            r.AppId == (scope == RuleScope.GlobalTarget ? null : app?.AppId) &&
            string.Equals(r.TargetValue, normalizedTarget, StringComparison.OrdinalIgnoreCase)).ToList();

        foreach (var old in existing)
        {
            await _storage.DeleteRuleAsync(old.Id).ConfigureAwait(false);
        }

        RoutingRule? newRule = null;
        if (action.HasValue)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var procs = scope == RuleScope.GlobalTarget || app is null
                ? Array.Empty<string>()
                : (app.ProcessNames.Count > 0 ? app.ProcessNames : [app.PrimaryExeName]);

            newRule = new RoutingRule(
                Guid.NewGuid().ToString("N"),
                scope == RuleScope.GlobalTarget ? null : app?.AppId,
                null,
                scope,
                procs,
                matchType,
                normalizedTarget,
                action.Value,
                action.Value == RuleAction.Proxy ? (policyGroup ?? GetDefaultProxyGroupName()) : null,
                20,
                true,
                $"{(app?.DisplayName ?? "Global")} -> {normalizedTarget}",
                now,
                now);
            await _storage.UpsertRuleAsync(newRule).ConfigureAwait(false);
        }

        await RefreshRulesCacheAsync().ConfigureAwait(false);
        return await ApplyAllRulesToClientAsync(
            $"SubRule:{app?.DisplayName ?? "Global"}:{normalizedTarget}={action?.ToString() ?? "Reset"}",
            disconnectExisting ? newRule : null).ConfigureAwait(false);
    }

    public async Task<RuleApplyResult> TogglePresetAsync(PresetPackDefinition preset, bool enabled)
    {
        await _storage.SetPresetEnabledAsync(preset.Id, preset.Version, enabled).ConfigureAwait(false);
        await _storage.DeleteRulesByPresetAsync(preset.Id).ConfigureAwait(false);

        if (enabled)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var tmpl in preset.Rules)
            {
                var scope = Enum.TryParse<RuleScope>(tmpl.Scope, true, out var sc) ? sc : RuleScope.App;
                var mt = Enum.TryParse<TargetMatchType>(tmpl.MatchType, true, out var m) ? m : TargetMatchType.None;
                var act = Enum.TryParse<RuleAction>(tmpl.Action, true, out var a) ? a : RuleAction.Direct;
                var rule = new RoutingRule(
                    Guid.NewGuid().ToString("N"),
                    null,
                    preset.Id,
                    scope,
                    tmpl.ProcessNames,
                    mt,
                    tmpl.TargetValue,
                    act,
                    tmpl.PolicyGroup,
                    tmpl.Priority,
                    true,
                    $"Preset:{preset.Id}",
                    now,
                    now);
                await _storage.UpsertRuleAsync(rule).ConfigureAwait(false);
            }
        }

        await RefreshRulesCacheAsync().ConfigureAwait(false);
        return await ApplyAllRulesToClientAsync($"Preset:{preset.Id}={(enabled ? "ON" : "OFF")}", null).ConfigureAwait(false);
    }

    public async Task<RuleApplyResult> ToggleRuleEnabledAsync(RoutingRule rule, bool enabled)
    {
        var updated = rule with { Enabled = enabled, UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds() };
        await _storage.UpsertRuleAsync(updated).ConfigureAwait(false);
        await RefreshRulesCacheAsync().ConfigureAwait(false);
        return await ApplyAllRulesToClientAsync($"ToggleRule:{rule.Id}={enabled}", enabled ? updated : null).ConfigureAwait(false);
    }

    public async Task<RuleApplyResult> DeleteRuleAsync(string ruleId)
    {
        await _storage.DeleteRuleAsync(ruleId).ConfigureAwait(false);
        await RefreshRulesCacheAsync().ConfigureAwait(false);
        return await ApplyAllRulesToClientAsync($"DeleteRule:{ruleId}", null).ConfigureAwait(false);
    }

    public RuleCompileResult PreviewCompiledRules()
    {
        var groups = ProxyGroups.Select(g => g.Name).ToList();
        return _compiler.Compile(CachedRules, groups, GetDefaultProxyGroupName());
    }

    public async Task<RuleApplyResult> ApplyAllRulesToClientAsync(string reason, RoutingRule? disconnectMatchingRule = null)
    {
        if (_activeAdapter is null || _activeClient is null || ConnectionInfo is null)
        {
            return new RuleApplyResult(false, "规则已保存到本地，但当前未连接 Clash 客户端，连接后可点击重新热加载。", ErrorCode: "FL-1001");
        }

        var compiled = PreviewCompiledRules();
        AppLogger.Info("Rules", $"准备应用规则: reason={reason}, count={compiled.CompiledLines.Count}, hasProc={compiled.HasProcessRules}");
        var applyRes = await _activeAdapter.ApplyManagedRulesAsync(
            ConnectionInfo,
            _activeClient,
            compiled.CompiledLines,
            EnsureFindProcessAlways && compiled.HasProcessRules,
            reason).ConfigureAwait(false);

        AppLogger.Info("Rules", $"规则应用结果: success={applyRes.Success}, code={applyRes.ErrorCode}, msg={applyRes.Message}");

        int closedCount = 0;
        if (applyRes.Success && disconnectMatchingRule is not null && LatestTick is not null)
        {
            foreach (var conn in LatestTick.ActiveConnections)
            {
                if (RuleCompilerEngine.DoesConnectionMatchRule(conn, disconnectMatchingRule))
                {
                    try
                    {
                        await _activeClient.CloseConnectionAsync(conn.Id).ConfigureAwait(false);
                        closedCount++;
                    }
                    catch { }
                }
            }
        }

        LastStatusMessage = applyRes.Success && closedCount > 0
            ? $"{applyRes.Message} 已断开 {closedCount} 条旧连接使其立即按新规则重连。"
            : applyRes.Message;

        return applyRes with { ClosedConnectionsCount = closedCount, Message = LastStatusMessage };
    }

    public async Task<RuleApplyResult> RestoreBackupAsync(string backupId)
    {
        if (_activeAdapter is null || _activeClient is null || ConnectionInfo is null)
        {
            return new RuleApplyResult(false, "当前未连接 Clash 客户端，无法重载恢复后的配置。");
        }
        return await _activeAdapter.RestoreBackupAsync(ConnectionInfo, _activeClient, backupId).ConfigureAwait(false);
    }

    public async Task CloseConnectionAsync(string connId)
    {
        if (_activeClient is not null)
        {
            await _activeClient.CloseConnectionAsync(connId).ConfigureAwait(false);
        }
    }

    public async Task CloseAllConnectionsAsync()
    {
        if (_activeClient is not null)
        {
            await _activeClient.CloseAllConnectionsAsync().ConfigureAwait(false);
        }
    }

    public async Task SaveSettingAsync(string key, string value)
    {
        await _storage.SetSettingAsync(key, value).ConfigureAwait(false);
    }

    public async Task FlushPendingTrafficAsync()
    {
        await _trafficEngine.FlushPendingAsync().ConfigureAwait(false);
    }

    public async Task<string> ExportAnalyticsCsvAsync(long startUtc, long endUtc, string outputPath)
    {
        var apps = await _storage.QueryAppTrafficAsync(startUtc, endUtc, 500).ConfigureAwait(false);
        var sb = new StringBuilder();
        sb.AppendLine("App,PrimaryExe,ProxyDownloadBytes,ProxyUploadBytes,ProxyTotal,DirectDownloadBytes,DirectUploadBytes,DirectTotal,Connections");
        foreach (var a in apps)
        {
            sb.AppendLine($"\"{a.DisplayName.Replace("\"", "\"\"")}\",\"{a.PrimaryExeName}\",{a.ProxyDownload},{a.ProxyUpload},{a.ProxyTotal},{a.DirectDownload},{a.DirectUpload},{a.DirectTotal},{a.ConnCount}");
        }
        await File.WriteAllTextAsync(outputPath, sb.ToString(), new UTF8Encoding(true)).ConfigureAwait(false);
        return outputPath;
    }

    private static ProxyRunMode ParseRunMode(string mode) => mode.ToLowerInvariant() switch
    {
        "global" => ProxyRunMode.Global,
        "direct" => ProxyRunMode.Direct,
        _ => ProxyRunMode.Rule
    };

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_monitorLoopTask is not null)
        {
            try { await _monitorLoopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
        }
        try { await _trafficEngine.FlushPendingAsync().ConfigureAwait(false); } catch { }
        if (_activeClient is not null)
        {
            try { await _activeClient.DisposeAsync().ConfigureAwait(false); } catch { }
        }
        _cts.Dispose();
    }
}
