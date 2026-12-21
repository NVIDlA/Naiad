using Tideway.Core.Models;

namespace Tideway.Core.Interfaces;

public interface IMihomoClient : IAsyncDisposable
{
    Task<MihomoVersionInfo> GetVersionAsync(CancellationToken ct = default);
    Task<MihomoConfigSnapshot> GetConfigAsync(CancellationToken ct = default);
    Task PatchModeAsync(ProxyRunMode mode, CancellationToken ct = default);
    Task ReloadConfigFromPathAsync(string absoluteConfigPath, CancellationToken ct = default);
    Task ReloadConfigFromPayloadAsync(string yamlPayload, CancellationToken ct = default);
    Task<IReadOnlyList<MihomoProxyGroup>> GetProxyGroupsAsync(CancellationToken ct = default);
    Task SelectProxyAsync(string groupName, string nodeName, CancellationToken ct = default);
    Task<MihomoConnectionsSnapshot> GetConnectionsSnapshotAsync(CancellationToken ct = default);
    Task CloseConnectionAsync(string connectionId, CancellationToken ct = default);
    Task CloseAllConnectionsAsync(CancellationToken ct = default);
    IAsyncEnumerable<MihomoConnectionsSnapshot> StreamConnectionsAsync(CancellationToken ct = default);
}

public interface IClashClientAdapter
{
    string AdapterId { get; }
    string DisplayName { get; }
    ClientCapabilities Capabilities { get; }

    Task<ClientConnectionInfo?> DetectAsync(CancellationToken ct = default);
    Task<IMihomoClient> CreateClientAsync(ClientConnectionInfo info, CancellationToken ct = default);
    Task<RuleApplyResult> ApplyManagedRulesAsync(
        ClientConnectionInfo info,
        IMihomoClient client,
        IReadOnlyList<string> compiledRules,
        bool ensureFindProcessAlways,
        string reason,
        CancellationToken ct = default);
    Task<IReadOnlyList<ConfigBackupInfo>> ListBackupsAsync(CancellationToken ct = default);
    Task<RuleApplyResult> RestoreBackupAsync(
        ClientConnectionInfo info,
        IMihomoClient client,
        string backupId,
        CancellationToken ct = default);
}

public interface IProcessResolver
{
    void BeginFrame();
    ProcessInfo? ResolveFromConnection(MihomoConnectionMetadata metadata);
    ProcessInfo? ResolveFromPath(string exePath);
}

public interface IIconExtractor
{
    string? EnsureCachedIcon(string? exePath, string? explicitIconPath = null);
    string? GetCachedIconPath(string? iconHash);
}

public interface IInstalledAppScanner
{
    Task<IReadOnlyList<InstalledAppInfo>> ScanInstalledAppsAsync(CancellationToken ct = default);
}

public interface ISystemProxyController
{
    (bool Enabled, string? Server, string? Bypass) GetCurrentState();
    void SetSystemProxy(bool enabled, int port, string? bypass = null);
}

public interface ITrafficRepository
{
    Task InitializeAsync(CancellationToken ct = default);
    Task<AppEntity> UpsertAppAsync(
        string groupKey,
        string displayName,
        string exeName,
        string? exePath,
        string? publisher,
        string? iconHash,
        bool isUwp,
        string? uwpFamilyName,
        CancellationToken ct = default);
    Task BulkUpsertAppsAsync(
        IReadOnlyList<(string GroupKey, string DisplayName, string ExeName, string? ExePath, string? Publisher, string? IconHash, bool IsUwp, string? UwpFamilyName)> apps,
        CancellationToken ct = default);
    Task UpdateAppIconHashAsync(long appId, string iconHash, CancellationToken ct = default);
    Task<IReadOnlyList<AppEntity>> GetAllAppsAsync(CancellationToken ct = default);
    Task<IReadOnlyDictionary<long, List<string>>> GetAppProcessesMapAsync(CancellationToken ct = default);
    Task FlushBucketsAsync(IReadOnlyCollection<TrafficBucketDelta> deltas, CancellationToken ct = default);
    Task<IReadOnlyList<AppTrafficSummary>> QueryAppTrafficAsync(long startUtc, long endUtc, int limit = 200, CancellationToken ct = default);
    Task<IReadOnlyList<DomainTrafficSummary>> QueryDomainTrafficAsync(long startUtc, long endUtc, long? appId = null, int limit = 200, CancellationToken ct = default);
    Task<IReadOnlyList<PolicyTrafficSummary>> QueryPolicyTrafficAsync(long startUtc, long endUtc, int limit = 100, CancellationToken ct = default);
    Task<IReadOnlyList<TimeSeriesTrafficPoint>> QueryTimeSeriesAsync(long startUtc, long endUtc, bool groupByDay, CancellationToken ct = default);
    Task<(long ProxyUp, long ProxyDown, long DirectUp, long DirectDown)> QueryTotalsAsync(long startUtc, long endUtc, CancellationToken ct = default);
    Task ArchiveOldHourlyDataAsync(int retainDays = 30, CancellationToken ct = default);
    Task ClearTrafficHistoryAsync(CancellationToken ct = default);
    Task SaveBackupRecordAsync(ConfigBackupInfo backup, CancellationToken ct = default);
    Task<IReadOnlyList<ConfigBackupInfo>> GetBackupRecordsAsync(int limit = 30, CancellationToken ct = default);
    Task<string?> GetSettingAsync(string key, CancellationToken ct = default);
    Task SetSettingAsync(string key, string value, CancellationToken ct = default);
}

public interface IRuleRepository
{
    Task<IReadOnlyList<RoutingRule>> GetAllRulesAsync(CancellationToken ct = default);
    Task UpsertRuleAsync(RoutingRule rule, CancellationToken ct = default);
    Task DeleteRuleAsync(string ruleId, CancellationToken ct = default);
    Task DeleteRulesByPresetAsync(string presetId, CancellationToken ct = default);
    Task<HashSet<string>> GetEnabledPresetIdsAsync(CancellationToken ct = default);
    Task SetPresetEnabledAsync(string presetId, string version, bool enabled, CancellationToken ct = default);
}
