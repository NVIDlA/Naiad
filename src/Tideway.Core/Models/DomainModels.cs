namespace Tideway.Core.Models;

public enum OutboundType
{
    Direct = 0,
    Proxy = 1,
    Rejected = 2
}

public enum ProxyRunMode
{
    Rule,
    Global,
    Direct
}

public enum RuleScope
{
    App,
    AppAndTarget,
    GlobalTarget
}

public enum TargetMatchType
{
    None,
    Domain,
    DomainSuffix,
    DomainKeyword,
    IpCidr,
    DstPort
}

public enum RuleAction
{
    Direct,
    Proxy,
    Reject
}

public enum TransportType
{
    NamedPipe,
    Http
}

public sealed record MihomoVersionInfo(bool Meta, string Version);

public sealed record MihomoConfigSnapshot(
    string Mode,
    int MixedPort,
    bool TunEnabled,
    string FindProcessMode,
    bool AllowLan,
    string? RawJson = null);

public sealed record MihomoProxyGroup(
    string Name,
    string Type,
    string? CurrentSelection,
    IReadOnlyList<string> AllNodes);

public sealed record MihomoConnectionMetadata(
    string Network,
    string Type,
    string SourceIP,
    string SourcePort,
    string DestinationIP,
    string DestinationPort,
    string InboundIP,
    string InboundPort,
    string Host,
    string SniffHost,
    string Process,
    string ProcessPath);

public sealed record MihomoConnection(
    string Id,
    long Upload,
    long Download,
    DateTimeOffset Start,
    IReadOnlyList<string> Chains,
    string Rule,
    string RulePayload,
    MihomoConnectionMetadata Metadata);

public sealed record MihomoConnectionsSnapshot(
    long DownloadTotal,
    long UploadTotal,
    long Memory,
    IReadOnlyList<MihomoConnection> Connections);

public sealed record MihomoTrafficSample(long UpBytesPerSec, long DownBytesPerSec);

public sealed record ProcessInfo(
    int Pid,
    string ProcessName,
    string? ExePath,
    string? ProductName = null,
    string? Publisher = null,
    bool IsUwp = false,
    string? UwpFamilyName = null);

public sealed record AppEntity(
    long Id,
    string GroupKey,
    string DisplayName,
    string PrimaryExeName,
    string? PrimaryExePath,
    string? Publisher,
    string? IconHash,
    bool IsUwp,
    string? UwpFamilyName,
    bool IsPinned,
    long FirstSeenUtc,
    long LastSeenUtc);

public sealed record TrafficBucketDelta(
    long BucketHourUtc,
    long AppId,
    string Domain,
    string RootDomain,
    OutboundType OutboundType,
    string PolicyGroup,
    string NodeName,
    long UploadBytes,
    long DownloadBytes,
    int ConnCount);

public sealed record RealtimeTrafficTick(
    DateTimeOffset Timestamp,
    long ProxyUpSpeed,
    long ProxyDownSpeed,
    long DirectUpSpeed,
    long DirectDownSpeed,
    long TotalUpSpeed,
    long TotalDownSpeed,
    int ActiveConnectionCount,
    long CoreMemoryBytes,
    IReadOnlyList<ActiveConnectionView> ActiveConnections);

public sealed record ActiveConnectionView(
    string Id,
    long AppId,
    string AppDisplayName,
    string ProcessName,
    string? ExePath,
    string? IconPath,
    string Domain,
    string RootDomain,
    string DestinationPort,
    string Network,
    OutboundType OutboundType,
    string PolicyGroup,
    string NodeName,
    string MatchedRule,
    long UploadBytes,
    long DownloadBytes,
    long UpSpeed,
    long DownSpeed,
    DateTimeOffset StartTime);

public sealed record AppTrafficSummary(
    long AppId,
    string GroupKey,
    string DisplayName,
    string PrimaryExeName,
    string? PrimaryExePath,
    string? IconHash,
    IReadOnlyList<string> ProcessNames,
    long ProxyDownload,
    long ProxyUpload,
    long DirectDownload,
    long DirectUpload,
    long ConnCount,
    long LastSeenUtc)
{
    public long ProxyTotal => ProxyDownload + ProxyUpload;
    public long DirectTotal => DirectDownload + DirectUpload;
    public long GrandTotal => ProxyTotal + DirectTotal;
}

public sealed record DomainTrafficSummary(
    string Domain,
    string RootDomain,
    long ProxyBytes,
    long DirectBytes,
    long RejectedBytes,
    long ConnCount,
    string LastPolicyGroup,
    string LastNodeName)
{
    public long TotalBytes => ProxyBytes + DirectBytes + RejectedBytes;
}

public sealed record PolicyTrafficSummary(
    string PolicyGroup,
    string NodeName,
    OutboundType OutboundType,
    long UploadBytes,
    long DownloadBytes,
    long ConnCount)
{
    public long TotalBytes => UploadBytes + DownloadBytes;
}

public sealed record TimeSeriesTrafficPoint(
    long BucketUtc,
    long ProxyBytes,
    long DirectBytes,
    long ProxyUp,
    long ProxyDown,
    long DirectUp,
    long DirectDown);

public sealed record RoutingRule(
    string Id,
    long? AppId,
    string? PresetId,
    RuleScope Scope,
    IReadOnlyList<string> ProcessNames,
    TargetMatchType MatchType,
    string? TargetValue,
    RuleAction Action,
    string? PolicyGroup,
    int Priority,
    bool Enabled,
    string? Note,
    long CreatedUtc,
    long UpdatedUtc);

public sealed record PresetRuleTemplate(
    string Scope,
    IReadOnlyList<string> ProcessNames,
    string MatchType,
    string? TargetValue,
    string Action,
    string? PolicyGroup,
    int Priority);

public sealed record PresetPackDefinition(
    string Id,
    string Version,
    string IconGlyph,
    Dictionary<string, string> Name,
    Dictionary<string, string> Description,
    IReadOnlyList<PresetRuleTemplate> Rules);

public sealed record AppGroupingDefinition(
    string GroupKey,
    string DisplayName,
    IReadOnlyList<string> Processes);

public sealed record InstalledAppInfo(
    string DisplayName,
    string ExeName,
    string ExePath,
    string? Publisher,
    bool IsUwp,
    string? UwpFamilyName = null,
    string? ExplicitIconPath = null);

[Flags]
public enum ClientCapabilities
{
    None = 0,
    NamedPipe = 1 << 0,
    HttpApi = 1 << 1,
    PersistentOverride = 1 << 2,
    HotReload = 1 << 3,
    SystemProxyControl = 1 << 4
}

public sealed record ClientConnectionInfo(
    string AdapterId,
    string ClientName,
    string ClientVersion,
    string CoreVersion,
    TransportType Transport,
    string Endpoint,
    string? Secret,
    string? ConfigDir,
    int MixedPort,
    bool TunEnabled,
    bool SystemProxyEnabled,
    bool ProxyGuardEnabled,
    string? OverrideFilePath);

public sealed record RuleCompileResult(
    IReadOnlyList<string> CompiledLines,
    IReadOnlyList<string> Warnings,
    bool HasProcessRules);

public sealed record RuleApplyResult(
    bool Success,
    string Message,
    string? BackupId = null,
    int ClosedConnectionsCount = 0,
    string? ErrorCode = null);

public sealed record ConfigBackupInfo(
    string Id,
    string TargetFilePath,
    string BackupFilePath,
    string Sha256,
    string Reason,
    long CreatedUtc);
