using Tideway.Core.Interfaces;
using Tideway.Core.Models;

namespace Tideway.Core.Services;

public sealed class TrafficAggregationEngine
{
    private sealed record ConnTrackState(
        long Upload,
        long Download,
        long AppId,
        string AppDisplayName,
        string ProcessName,
        string? ExePath,
        string? IconHash,
        string Domain,
        string RootDomain,
        OutboundType OutboundType,
        string PolicyGroup,
        string NodeName);

    private readonly record struct BucketKey(
        long BucketHourUtc,
        long AppId,
        string Domain,
        OutboundType OutboundType,
        string PolicyGroup,
        string NodeName);

    private sealed class MutableBucket
    {
        public string RootDomain { get; init; } = string.Empty;
        public long UploadBytes;
        public long DownloadBytes;
        public int ConnCount;
    }

    private readonly IProcessResolver _processResolver;
    private readonly AppGroupingEngine _groupingEngine;
    private readonly IIconExtractor _iconExtractor;
    private readonly ITrafficRepository _repository;

    private readonly Dictionary<string, ConnTrackState> _activeSnapshots = new(StringComparer.Ordinal);
    private readonly Dictionary<BucketKey, MutableBucket> _pendingBuckets = new();
    private readonly Dictionary<string, AppEntity> _appCache = new(StringComparer.OrdinalIgnoreCase);

    private long _prevGlobalDown = -1;
    private long _prevGlobalUp = -1;
    private DateTimeOffset _lastFlushUtc = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastTickUtc = DateTimeOffset.MinValue;

    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(15);

    public TrafficAggregationEngine(
        IProcessResolver processResolver,
        AppGroupingEngine groupingEngine,
        IIconExtractor iconExtractor,
        ITrafficRepository repository)
    {
        _processResolver = processResolver;
        _groupingEngine = groupingEngine;
        _iconExtractor = iconExtractor;
        _repository = repository;
    }

    public static (OutboundType Outbound, string PolicyGroup, string NodeName) ClassifyChains(IReadOnlyList<string> chains)
    {
        if (chains is null || chains.Count == 0)
        {
            return (OutboundType.Direct, "DIRECT", "DIRECT");
        }

        // 实机验证确认：Mihomo chains[0] 为最终出站节点/DIRECT/REJECT，chains[^1] 为顶层命中的策略组
        var finalNode = chains[0]?.Trim() ?? "DIRECT";
        var topGroup = chains[^1]?.Trim() ?? finalNode;

        if (string.Equals(finalNode, "DIRECT", StringComparison.OrdinalIgnoreCase))
        {
            return (OutboundType.Direct, topGroup, "DIRECT");
        }

        if (finalNode.StartsWith("REJECT", StringComparison.OrdinalIgnoreCase))
        {
            return (OutboundType.Rejected, topGroup, finalNode);
        }

        return (OutboundType.Proxy, topGroup, finalNode);
    }

    public async Task<RealtimeTrafficTick> ProcessSnapshotAsync(
        MihomoConnectionsSnapshot snapshot,
        DateTimeOffset? nowOverride = null,
        CancellationToken ct = default)
    {
        var now = nowOverride ?? DateTimeOffset.UtcNow;
        var elapsedSec = _lastTickUtc == DateTimeOffset.MinValue
            ? 1.0
            : Math.Clamp((now - _lastTickUtc).TotalSeconds, 0.2, 10.0);
        _lastTickUtc = now;

        // 内核重启检测：累计总流量回落时重置基准，避免负差值
        if (_prevGlobalDown >= 0 &&
            (snapshot.DownloadTotal < _prevGlobalDown || snapshot.UploadTotal < _prevGlobalUp))
        {
            _activeSnapshots.Clear();
            _prevGlobalDown = snapshot.DownloadTotal;
            _prevGlobalUp = snapshot.UploadTotal;
        }

        _processResolver.BeginFrame();

        var hourBucket = AlignToHourUtc(now);
        var currentIds = new HashSet<string>(StringComparer.Ordinal);
        var activeViews = new List<ActiveConnectionView>(snapshot.Connections.Count);

        long proxyUpDelta = 0, proxyDownDelta = 0;
        long directUpDelta = 0, directDownDelta = 0;
        long totalConnDownDelta = 0, totalConnUpDelta = 0;

        foreach (var conn in snapshot.Connections)
        {
            currentIds.Add(conn.Id);

            long dUp, dDown;
            ConnTrackState state;
            bool isNew;

            if (_activeSnapshots.TryGetValue(conn.Id, out var prev))
            {
                isNew = false;
                dUp = Math.Max(0, conn.Upload - prev.Upload);
                dDown = Math.Max(0, conn.Download - prev.Download);
                state = prev with { Upload = conn.Upload, Download = conn.Download };
                _activeSnapshots[conn.Id] = state;
            }
            else
            {
                isNew = true;
                dUp = Math.Max(0, conn.Upload);
                dDown = Math.Max(0, conn.Download);

                var (outbound, policyGroup, nodeName) = ClassifyChains(conn.Chains);
                var domain = DomainUtils.NormalizeHost(conn.Metadata.Host, conn.Metadata.SniffHost, conn.Metadata.DestinationIP);
                var rootDomain = DomainUtils.ExtractRootDomain(domain);
                var app = await ResolveOrCreateAppAsync(conn.Metadata, ct).ConfigureAwait(false);

                var procName = !string.IsNullOrWhiteSpace(conn.Metadata.Process)
                    ? conn.Metadata.Process
                    : app.PrimaryExeName;

                state = new ConnTrackState(
                    conn.Upload,
                    conn.Download,
                    app.Id,
                    app.DisplayName,
                    procName,
                    app.PrimaryExePath,
                    app.IconHash,
                    domain,
                    rootDomain,
                    outbound,
                    policyGroup,
                    nodeName);
                _activeSnapshots[conn.Id] = state;
            }

            totalConnUpDelta += dUp;
            totalConnDownDelta += dDown;

            if (state.OutboundType == OutboundType.Proxy)
            {
                proxyUpDelta += dUp;
                proxyDownDelta += dDown;
            }
            else if (state.OutboundType == OutboundType.Direct)
            {
                directUpDelta += dUp;
                directDownDelta += dDown;
            }

            if (dUp > 0 || dDown > 0 || isNew)
            {
                var key = new BucketKey(hourBucket, state.AppId, state.Domain, state.OutboundType, state.PolicyGroup, state.NodeName);
                if (!_pendingBuckets.TryGetValue(key, out var bucket))
                {
                    bucket = new MutableBucket { RootDomain = state.RootDomain };
                    _pendingBuckets[key] = bucket;
                }

                bucket.UploadBytes += dUp;
                bucket.DownloadBytes += dDown;
                if (isNew) bucket.ConnCount++;
            }

            activeViews.Add(new ActiveConnectionView(
                conn.Id,
                state.AppId,
                state.AppDisplayName,
                state.ProcessName,
                state.ExePath,
                _iconExtractor.GetCachedIconPath(state.IconHash),
                state.Domain,
                state.RootDomain,
                conn.Metadata.DestinationPort,
                conn.Metadata.Network.ToUpperInvariant(),
                state.OutboundType,
                state.PolicyGroup,
                state.NodeName,
                string.IsNullOrWhiteSpace(conn.RulePayload) ? conn.Rule : $"{conn.Rule}({conn.RulePayload})",
                conn.Upload,
                conn.Download,
                (long)(dUp / elapsedSec),
                (long)(dDown / elapsedSec),
                conn.Start));
        }

        // 清理已关闭连接
        if (_activeSnapshots.Count > currentIds.Count)
        {
            var staleIds = _activeSnapshots.Keys.Where(id => !currentIds.Contains(id)).ToList();
            foreach (var staleId in staleIds)
            {
                _activeSnapshots.Remove(staleId);
            }
        }

        // 全局总速率校准
        long globalDownDelta = _prevGlobalDown < 0 ? totalConnDownDelta : Math.Max(0, snapshot.DownloadTotal - _prevGlobalDown);
        long globalUpDelta = _prevGlobalUp < 0 ? totalConnUpDelta : Math.Max(0, snapshot.UploadTotal - _prevGlobalUp);
        _prevGlobalDown = snapshot.DownloadTotal;
        _prevGlobalUp = snapshot.UploadTotal;

        var totalDownSpeed = (long)(Math.Max(totalConnDownDelta, globalDownDelta) / elapsedSec);
        var totalUpSpeed = (long)(Math.Max(totalConnUpDelta, globalUpDelta) / elapsedSec);

        if ((now - _lastFlushUtc) >= FlushInterval || _pendingBuckets.Count >= 200)
        {
            await FlushPendingAsync(ct).ConfigureAwait(false);
            _lastFlushUtc = now;
        }

        return new RealtimeTrafficTick(
            now,
            (long)(proxyUpDelta / elapsedSec),
            (long)(proxyDownDelta / elapsedSec),
            (long)(directUpDelta / elapsedSec),
            (long)(directDownDelta / elapsedSec),
            totalUpSpeed,
            totalDownSpeed,
            activeViews.Count,
            snapshot.Memory,
            activeViews);
    }

    public async Task FlushPendingAsync(CancellationToken ct = default)
    {
        if (_pendingBuckets.Count == 0) return;

        var batch = _pendingBuckets.Select(kv => new TrafficBucketDelta(
            kv.Key.BucketHourUtc,
            kv.Key.AppId,
            kv.Key.Domain,
            kv.Value.RootDomain,
            kv.Key.OutboundType,
            kv.Key.PolicyGroup,
            kv.Key.NodeName,
            kv.Value.UploadBytes,
            kv.Value.DownloadBytes,
            kv.Value.ConnCount)).ToList();

        _pendingBuckets.Clear();
        await _repository.FlushBucketsAsync(batch, ct).ConfigureAwait(false);
    }

    public void ResetState()
    {
        _activeSnapshots.Clear();
        _prevGlobalDown = -1;
        _prevGlobalUp = -1;
    }

    private async Task<AppEntity> ResolveOrCreateAppAsync(MihomoConnectionMetadata metadata, CancellationToken ct)
    {
        if (string.Equals(metadata.Type, "Inner", StringComparison.OrdinalIgnoreCase))
        {
            return await GetOrUpsertCachedAppAsync(
                "builtin:clash-inner",
                "Clash Core (Inner)",
                "verge-mihomo.exe",
                null,
                "MetaCubeX",
                null,
                false,
                null,
                ct).ConfigureAwait(false);
        }

        var resolved = _processResolver.ResolveFromConnection(metadata);
        var rawProc = !string.IsNullOrWhiteSpace(metadata.Process)
            ? metadata.Process
            : resolved?.ProcessName;
        var exePath = !string.IsNullOrWhiteSpace(metadata.ProcessPath)
            ? metadata.ProcessPath
            : resolved?.ExePath;

        var (groupKey, displayName, normalizedExe) = _groupingEngine.ResolveGroup(
            rawProc,
            exePath,
            resolved?.ProductName,
            resolved?.UwpFamilyName);

        if (_appCache.TryGetValue(groupKey, out var cached) &&
            (!string.IsNullOrWhiteSpace(cached.PrimaryExePath) || string.IsNullOrWhiteSpace(exePath)))
        {
            return cached;
        }

        var iconHash = _iconExtractor.EnsureCachedIcon(exePath);
        return await GetOrUpsertCachedAppAsync(
            groupKey,
            displayName,
            normalizedExe,
            exePath,
            resolved?.Publisher,
            iconHash,
            resolved?.IsUwp ?? false,
            resolved?.UwpFamilyName,
            ct).ConfigureAwait(false);
    }

    private async Task<AppEntity> GetOrUpsertCachedAppAsync(
        string groupKey,
        string displayName,
        string exeName,
        string? exePath,
        string? publisher,
        string? iconHash,
        bool isUwp,
        string? uwpFamilyName,
        CancellationToken ct)
    {
        if (_appCache.TryGetValue(groupKey, out var cached) &&
            (string.IsNullOrWhiteSpace(exePath) || !string.IsNullOrWhiteSpace(cached.PrimaryExePath)))
        {
            return cached;
        }

        var entity = await _repository.UpsertAppAsync(
            groupKey,
            displayName,
            exeName,
            exePath,
            publisher,
            iconHash,
            isUwp,
            uwpFamilyName,
            ct).ConfigureAwait(false);

        _appCache[groupKey] = entity;
        return entity;
    }

    public static long AlignToHourUtc(DateTimeOffset timestamp)
    {
        var utc = timestamp.ToUniversalTime();
        var aligned = new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
        return aligned.ToUnixTimeSeconds();
    }
}
