using System.Diagnostics;
using Tideway.Core.Interfaces;
using Tideway.Core.Models;
using Tideway.Infrastructure.Transport;

namespace Tideway.Infrastructure.Adapters;

public sealed class ClashVergeRevAdapter : IClashClientAdapter
{
    private readonly ITrafficRepository _repo;
    private readonly string _backupDir;
    private readonly string _runtimeDir;

    public string AdapterId => "clash-verge-rev";
    public string DisplayName => "Clash Verge Rev";
    public ClientCapabilities Capabilities =>
        ClientCapabilities.NamedPipe |
        ClientCapabilities.HttpApi |
        ClientCapabilities.PersistentOverride |
        ClientCapabilities.HotReload |
        ClientCapabilities.SystemProxyControl;

    public ClashVergeRevAdapter(ITrafficRepository repo)
    {
        _repo = repo;
        var appData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Tideway");
        _backupDir = Path.Combine(appData, "backups", "clash-verge-rev");
        _runtimeDir = Path.Combine(appData, "runtime");
    }

    public async Task<ClientConnectionInfo?> DetectAsync(CancellationToken ct = default)
    {
        var configDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "io.github.clash-verge-rev.clash-verge-rev");
        var hasConfigDir = Directory.Exists(configDir);

        string clientVersion = DetectClashVergeProcessVersion();
        int mixedPort = 7897;
        bool sysProxy = false;
        bool tunEnabled = false;
        bool proxyGuard = false;
        string? httpController = null;
        string? secret = null;

        if (hasConfigDir)
        {
            var vergeYamlPath = Path.Combine(configDir, "verge.yaml");
            if (File.Exists(vergeYamlPath))
            {
                ParseSimpleYamlHints(vergeYamlPath, ref mixedPort, ref sysProxy, ref tunEnabled, ref proxyGuard);
            }

            var runtimeYamlPath = Path.Combine(configDir, "clash-verge.yaml");
            if (File.Exists(runtimeYamlPath))
            {
                ParseRuntimeYamlController(runtimeYamlPath, ref mixedPort, ref httpController, ref secret);
            }
        }

        // 1. 优先动态枚举 \\.\pipe\ 查找 verge-mihomo-*（实测 Clash Verge Rev 2.6.0 为 production-<sha256>）
        var candidatePipes = EnumerateVergeMihomoPipes();
        foreach (var pipe in candidatePipes)
        {
            try
            {
                await using var client = new MihomoApiClient(TransportType.NamedPipe, pipe);
                var ver = await client.GetVersionAsync(ct).ConfigureAwait(false);
                var cfg = await client.GetConfigAsync(ct).ConfigureAwait(false);

                var overridePath = hasConfigDir ? Path.Combine(configDir, "profiles", "Merge.yaml") : null;
                return new ClientConnectionInfo(
                    AdapterId,
                    DisplayName,
                    clientVersion,
                    ver.Version,
                    TransportType.NamedPipe,
                    pipe,
                    null,
                    hasConfigDir ? configDir : null,
                    cfg.MixedPort > 0 ? cfg.MixedPort : mixedPort,
                    cfg.TunEnabled || tunEnabled,
                    sysProxy,
                    proxyGuard,
                    overridePath);
            }
            catch
            {
                // 尝试下一个候选管道
            }
        }

        // 2. 回退：尝试从配置中读取到的 HTTP external-controller
        if (!string.IsNullOrWhiteSpace(httpController))
        {
            try
            {
                await using var client = new MihomoApiClient(TransportType.Http, httpController, secret);
                var ver = await client.GetVersionAsync(ct).ConfigureAwait(false);
                var cfg = await client.GetConfigAsync(ct).ConfigureAwait(false);
                var overridePath = hasConfigDir ? Path.Combine(configDir, "profiles", "Merge.yaml") : null;

                return new ClientConnectionInfo(
                    AdapterId,
                    DisplayName,
                    clientVersion,
                    ver.Version,
                    TransportType.Http,
                    httpController,
                    secret,
                    hasConfigDir ? configDir : null,
                    cfg.MixedPort > 0 ? cfg.MixedPort : mixedPort,
                    cfg.TunEnabled || tunEnabled,
                    sysProxy,
                    proxyGuard,
                    overridePath);
            }
            catch
            {
                // 探测失败
            }
        }

        return null;
    }

    public Task<IMihomoClient> CreateClientAsync(ClientConnectionInfo info, CancellationToken ct = default)
    {
        IMihomoClient client = new MihomoApiClient(info.Transport, info.Endpoint, info.Secret);
        return Task.FromResult(client);
    }

    public async Task<RuleApplyResult> ApplyManagedRulesAsync(
        ClientConnectionInfo info,
        IMihomoClient client,
        IReadOnlyList<string> compiledRules,
        bool ensureFindProcessAlways,
        string reason,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.ConfigDir) || string.IsNullOrWhiteSpace(info.OverrideFilePath))
        {
            return new RuleApplyResult(false, "未找到 Clash Verge 配置目录，无法写入持久化规则。", ErrorCode: "FL-2001");
        }

        Directory.CreateDirectory(_backupDir);
        Directory.CreateDirectory(_runtimeDir);

        var mergePath = info.OverrideFilePath;
        var originalMergeContent = File.Exists(mergePath) ? YamlSafeMerger.ReadAllTextUtf8(mergePath) : "";
        var backupId = Guid.NewGuid().ToString("N");
        var backupFile = Path.Combine(_backupDir, $"Merge_{DateTime.Now:yyyyMMdd_HHmmss}_{backupId[..6]}.yaml");

        try
        {
            // 1. 持久化写入前先创建滚动备份
            YamlSafeMerger.WriteAllTextAtomicUtf8(backupFile, originalMergeContent);
            var backupInfo = new ConfigBackupInfo(
                backupId,
                mergePath,
                backupFile,
                YamlSafeMerger.ComputeSha256(originalMergeContent),
                reason,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await _repo.SaveBackupRecordAsync(backupInfo, ct).ConfigureAwait(false);
            PruneOldBackupFiles(20);

            // 2. 安全注入 Merge.yaml 并做语法校验
            var updatedMerge = YamlSafeMerger.MergeIntoVergeMergeYaml(
                originalMergeContent,
                compiledRules,
                ensureFindProcessAlways);
            YamlSafeMerger.WriteAllTextAtomicUtf8(mergePath, updatedMerge);

            // 3. 构建运行时配置并通过 payload 内存热重载（避开 Clash Verge 服务模式的 SAFE_PATHS 文件路径限制）
            var runtimeSourcePath = Path.Combine(info.ConfigDir, "clash-verge.yaml");
            if (File.Exists(runtimeSourcePath))
            {
                var runtimeRaw = YamlSafeMerger.ReadAllTextUtf8(runtimeSourcePath);
                var activeConfig = YamlSafeMerger.BuildRuntimeActiveConfig(
                    runtimeRaw,
                    compiledRules,
                    ensureFindProcessAlways);
                var activeConfigPath = Path.Combine(_runtimeDir, "active-config.yaml");
                YamlSafeMerger.WriteAllTextAtomicUtf8(activeConfigPath, activeConfig);

                await client.ReloadConfigFromPayloadAsync(activeConfig, ct).ConfigureAwait(false);
            }

            return new RuleApplyResult(true, $"已安全更新 {compiledRules.Count} 条规则并热生效。", backupId);
        }
        catch (Exception ex)
        {
            // 内核拒绝或语法异常时立即自动回滚 Merge.yaml，确保不断网
            try
            {
                if (File.Exists(backupFile))
                {
                    YamlSafeMerger.WriteAllTextAtomicUtf8(mergePath, originalMergeContent);
                }
            }
            catch
            {
                // 忽略回滚次级异常
            }

            return new RuleApplyResult(
                false,
                $"规则应用失败，已自动回滚原配置：{ex.Message}",
                backupId,
                ErrorCode: "FL-2002");
        }
    }

    public Task<IReadOnlyList<ConfigBackupInfo>> ListBackupsAsync(CancellationToken ct = default)
        => _repo.GetBackupRecordsAsync(30, ct);

    public async Task<RuleApplyResult> RestoreBackupAsync(
        ClientConnectionInfo info,
        IMihomoClient client,
        string backupId,
        CancellationToken ct = default)
    {
        var backups = await _repo.GetBackupRecordsAsync(50, ct).ConfigureAwait(false);
        var target = backups.FirstOrDefault(b => b.Id == backupId);
        if (target is null || !File.Exists(target.BackupFilePath))
        {
            return new RuleApplyResult(false, "找不到指定的备份文件。", ErrorCode: "FL-2001");
        }

        try
        {
            var content = YamlSafeMerger.ReadAllTextUtf8(target.BackupFilePath);
            YamlSafeMerger.ValidateYamlSyntax(content);
            YamlSafeMerger.WriteAllTextAtomicUtf8(target.TargetFilePath, content);

            if (!string.IsNullOrWhiteSpace(info.ConfigDir))
            {
                var runtimeSourcePath = Path.Combine(info.ConfigDir, "clash-verge.yaml");
                if (File.Exists(runtimeSourcePath))
                {
                    var runtimeRaw = YamlSafeMerger.ReadAllTextUtf8(runtimeSourcePath);
                    var restoredRuntime = YamlSafeMerger.BuildRuntimeActiveConfig(runtimeRaw, [], false);
                    await client.ReloadConfigFromPayloadAsync(restoredRuntime, ct).ConfigureAwait(false);
                }
            }

            return new RuleApplyResult(true, "已成功恢复历史配置快照并重新加载。");
        }
        catch (Exception ex)
        {
            return new RuleApplyResult(false, $"恢复备份失败：{ex.Message}", ErrorCode: "FL-2002");
        }
    }

    private static List<string> EnumerateVergeMihomoPipes()
    {
        try
        {
            return Directory.GetFiles(@"\\.\pipe\")
                .Where(p =>
                    p.Contains("verge-mihomo", StringComparison.OrdinalIgnoreCase) &&
                    !p.Contains("clash-verge-service", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.Contains("production", StringComparison.OrdinalIgnoreCase))
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    private static string DetectClashVergeProcessVersion()
    {
        try
        {
            var proc = Process.GetProcessesByName("clash-verge").FirstOrDefault();
            var ver = proc?.MainModule?.FileVersionInfo.ProductVersion;
            if (!string.IsNullOrWhiteSpace(ver)) return ver;
        }
        catch
        {
            // 权限受限时忽略
        }
        return "2.x";
    }

    private static void ParseSimpleYamlHints(
        string vergeYamlPath,
        ref int mixedPort,
        ref bool sysProxy,
        ref bool tunEnabled,
        ref bool proxyGuard)
    {
        foreach (var line in File.ReadLines(vergeYamlPath))
        {
            var t = line.Trim();
            if (t.StartsWith("verge_mixed_port:", StringComparison.Ordinal) &&
                int.TryParse(t["verge_mixed_port:".Length..].Trim(), out var mp))
            {
                mixedPort = mp;
            }
            else if (t.StartsWith("enable_system_proxy:", StringComparison.Ordinal))
            {
                sysProxy = t.EndsWith("true", StringComparison.OrdinalIgnoreCase);
            }
            else if (t.StartsWith("enable_tun_mode:", StringComparison.Ordinal))
            {
                tunEnabled = t.EndsWith("true", StringComparison.OrdinalIgnoreCase);
            }
            else if (t.StartsWith("enable_proxy_guard:", StringComparison.Ordinal))
            {
                proxyGuard = t.EndsWith("true", StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    private static void ParseRuntimeYamlController(
        string runtimeYamlPath,
        ref int mixedPort,
        ref string? controller,
        ref string? secret)
    {
        foreach (var line in File.ReadLines(runtimeYamlPath))
        {
            if (line.StartsWith("mixed-port:", StringComparison.Ordinal) &&
                int.TryParse(line["mixed-port:".Length..].Trim(), out var mp))
            {
                mixedPort = mp;
            }
            else if (line.StartsWith("external-controller:", StringComparison.Ordinal))
            {
                var val = line["external-controller:".Length..].Trim().Trim('\'', '"');
                if (!string.IsNullOrWhiteSpace(val)) controller = val;
            }
            else if (line.StartsWith("secret:", StringComparison.Ordinal))
            {
                var val = line["secret:".Length..].Trim().Trim('\'', '"');
                if (!string.IsNullOrWhiteSpace(val)) secret = val;
            }
        }
    }

    private void PruneOldBackupFiles(int keepCount)
    {
        try
        {
            var files = new DirectoryInfo(_backupDir)
                .GetFiles("Merge_*.yaml")
                .OrderByDescending(f => f.CreationTimeUtc)
                .Skip(keepCount)
                .ToList();
            foreach (var f in files) f.Delete();
        }
        catch { }
    }
}

public sealed class GenericMihomoAdapter : IClashClientAdapter
{
    public string AdapterId => "generic-mihomo";
    public string DisplayName => "Mihomo / Clash (HTTP API)";
    public ClientCapabilities Capabilities =>
        ClientCapabilities.HttpApi | ClientCapabilities.HotReload | ClientCapabilities.SystemProxyControl;

    public async Task<ClientConnectionInfo?> DetectAsync(CancellationToken ct = default)
    {
        string[] commonUrls = ["http://127.0.0.1:9090", "http://127.0.0.1:9097"];
        foreach (var url in commonUrls)
        {
            try
            {
                await using var client = new MihomoApiClient(TransportType.Http, url);
                var ver = await client.GetVersionAsync(ct).ConfigureAwait(false);
                var cfg = await client.GetConfigAsync(ct).ConfigureAwait(false);
                return new ClientConnectionInfo(
                    AdapterId,
                    DisplayName,
                    ver.Version,
                    ver.Version,
                    TransportType.Http,
                    url,
                    null,
                    null,
                    cfg.MixedPort > 0 ? cfg.MixedPort : 7890,
                    cfg.TunEnabled,
                    false,
                    false,
                    null);
            }
            catch { }
        }
        return null;
    }

    public Task<IMihomoClient> CreateClientAsync(ClientConnectionInfo info, CancellationToken ct = default)
    {
        IMihomoClient client = new MihomoApiClient(info.Transport, info.Endpoint, info.Secret);
        return Task.FromResult(client);
    }

    public Task<RuleApplyResult> ApplyManagedRulesAsync(
        ClientConnectionInfo info,
        IMihomoClient client,
        IReadOnlyList<string> compiledRules,
        bool ensureFindProcessAlways,
        string reason,
        CancellationToken ct = default)
    {
        return Task.FromResult(new RuleApplyResult(
            false,
            "通用 HTTP 模式未关联本地覆写文件路径，请在设置页指定客户端配置目录。",
            ErrorCode: "FL-2001"));
    }

    public Task<IReadOnlyList<ConfigBackupInfo>> ListBackupsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<ConfigBackupInfo>>([]);

    public Task<RuleApplyResult> RestoreBackupAsync(
        ClientConnectionInfo info,
        IMihomoClient client,
        string backupId,
        CancellationToken ct = default)
        => Task.FromResult(new RuleApplyResult(false, "通用模式不支持自动回滚。"));
}

public sealed class ClashDiscoveryService
{
    private readonly IReadOnlyList<IClashClientAdapter> _adapters;

    public ClashDiscoveryService(IEnumerable<IClashClientAdapter> adapters)
    {
        _adapters = adapters.ToList();
    }

    public async Task<(IClashClientAdapter Adapter, ClientConnectionInfo Info)?> AutoDiscoverAsync(CancellationToken ct = default)
    {
        foreach (var adapter in _adapters)
        {
            var info = await adapter.DetectAsync(ct).ConfigureAwait(false);
            if (info is not null)
            {
                return (adapter, info);
            }
        }
        return null;
    }

    public IClashClientAdapter? GetAdapter(string adapterId)
        => _adapters.FirstOrDefault(a => string.Equals(a.AdapterId, adapterId, StringComparison.OrdinalIgnoreCase));
}
