using Tideway.Core.Interfaces;
using Tideway.Core.Models;
using Tideway.Core.Services;
using Xunit;

namespace Tideway.Core.Tests;

public sealed class CoreEngineTests
{
    [Fact]
    public void ClassifyChains_ShouldUseFirstElementAsFinalOutbound()
    {
        var (outDirect, pgDirect, nodeDirect) = TrafficAggregationEngine.ClassifyChains(["DIRECT", "国内直连"]);
        Assert.Equal(OutboundType.Direct, outDirect);
        Assert.Equal("国内直连", pgDirect);
        Assert.Equal("DIRECT", nodeDirect);

        var (outProxy, pgProxy, nodeProxy) = TrafficAggregationEngine.ClassifyChains(["JP-Node-01", "JP-Auto", "主代理"]);
        Assert.Equal(OutboundType.Proxy, outProxy);
        Assert.Equal("主代理", pgProxy);
        Assert.Equal("JP-Node-01", nodeProxy);

        var (outReject, _, _) = TrafficAggregationEngine.ClassifyChains(["REJECT", "广告拦截"]);
        Assert.Equal(OutboundType.Rejected, outReject);
    }

    [Fact]
    public void RuleCompiler_ShouldOrderAppAndTargetBeforeAppRule()
    {
        var compiler = new RuleCompilerEngine();
        var rules = new[]
        {
            new RoutingRule("r1", 1, null, RuleScope.App, ["steam.exe"], TargetMatchType.None, null, RuleAction.Proxy, "{DEFAULT_PROXY}", 10, true, null, 1, 1),
            new RoutingRule("r2", 1, null, RuleScope.AppAndTarget, ["steam.exe", "steamwebhelper.exe"], TargetMatchType.DomainSuffix, "steamcontent.com", RuleAction.Direct, null, 50, true, null, 2, 2),
        };

        var result = compiler.Compile(rules, ["主代理", "备用"], "主代理");

        Assert.Equal(2, result.CompiledLines.Count);
        Assert.True(result.HasProcessRules);
        Assert.Equal("AND,((OR,((PROCESS-NAME,steam.exe),(PROCESS-NAME,steamwebhelper.exe))),(DOMAIN-SUFFIX,steamcontent.com)),DIRECT", result.CompiledLines[0]);
        Assert.Equal("PROCESS-NAME,steam.exe,主代理", result.CompiledLines[1]);
    }

    [Fact]
    public void DomainUtils_ShouldExtractRootDomainIncludingMultiPartTlds()
    {
        Assert.Equal("steamcontent.com", DomainUtils.ExtractRootDomain("cdn.steamcontent.com"));
        Assert.Equal("qq.com.cn", DomainUtils.ExtractRootDomain("a.b.qq.com.cn"));
        Assert.Equal("1.1.1.1", DomainUtils.ExtractRootDomain("1.1.1.1"));
    }

    [Fact]
    public async Task TrafficAggregationEngine_ShouldComputeIncrementalDeltaWithoutDoubleCounting()
    {
        var repo = new InMemoryTrafficRepo();
        var engine = new TrafficAggregationEngine(
            new FakeProcessResolver(),
            new AppGroupingEngine(),
            new NullIconExtractor(),
            repo)
        {
            FlushInterval = TimeSpan.Zero
        };

        var t0 = new DateTimeOffset(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
        var meta = new MihomoConnectionMetadata("tcp", "HTTPS", "127.0.0.1", "55000", "1.2.3.4", "443", "127.0.0.1", "7897", "cdn.steamcontent.com", "", "steam.exe", @"C:\Steam\steam.exe");

        // 第1帧：累计 1000 字节下载
        var snap1 = new MihomoConnectionsSnapshot(1000, 100, 50_000_000, [
            new MihomoConnection("c1", 100, 1000, t0, ["DIRECT", "国内直连"], "Match", "", meta)
        ]);
        await engine.ProcessSnapshotAsync(snap1, t0);

        // 第2帧：累计涨到 2500 字节下载 -> 增量应为 1500，总落盘 2500（绝不是 3500）
        var snap2 = new MihomoConnectionsSnapshot(2500, 300, 50_000_000, [
            new MihomoConnection("c1", 300, 2500, t0, ["DIRECT", "国内直连"], "Match", "", meta)
        ]);
        await engine.ProcessSnapshotAsync(snap2, t0.AddSeconds(1));

        Assert.Equal(2500, repo.Flushed.Sum(d => d.DownloadBytes));
        Assert.Equal(300, repo.Flushed.Sum(d => d.UploadBytes));

        // 第3帧：模拟内核重启计数归零 -> 不应出现负数
        var snap3 = new MihomoConnectionsSnapshot(500, 50, 40_000_000, [
            new MihomoConnection("c2", 50, 500, t0.AddSeconds(2), ["JP-01", "主代理"], "Match", "", meta)
        ]);
        await engine.ProcessSnapshotAsync(snap3, t0.AddSeconds(2));
        Assert.Equal(3000, repo.Flushed.Sum(d => d.DownloadBytes));
    }

    private sealed class FakeProcessResolver : IProcessResolver
    {
        public void BeginFrame() { }
        public ProcessInfo? ResolveFromConnection(MihomoConnectionMetadata metadata) => new(1, metadata.Process, metadata.ProcessPath);
        public ProcessInfo? ResolveFromPath(string exePath) => new(1, Path.GetFileName(exePath), exePath);
    }

    private sealed class NullIconExtractor : IIconExtractor
    {
        public string? EnsureCachedIcon(string? exePath, string? explicitIconPath = null) => null;
        public string? GetCachedIconPath(string? iconHash) => null;
    }

    private sealed class InMemoryTrafficRepo : ITrafficRepository
    {
        public List<TrafficBucketDelta> Flushed { get; } = [];
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<AppEntity> UpsertAppAsync(string groupKey, string displayName, string exeName, string? exePath, string? publisher, string? iconHash, bool isUwp, string? uwpFamilyName, CancellationToken ct = default)
            => Task.FromResult(new AppEntity(1, groupKey, displayName, exeName, exePath, publisher, iconHash, isUwp, uwpFamilyName, false, 0, 0));
        public Task BulkUpsertAppsAsync(IReadOnlyList<(string GroupKey, string DisplayName, string ExeName, string? ExePath, string? Publisher, string? IconHash, bool IsUwp, string? UwpFamilyName)> apps, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task UpdateAppIconHashAsync(long appId, string iconHash, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task<IReadOnlyList<AppEntity>> GetAllAppsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AppEntity>>([]);
        public Task<IReadOnlyDictionary<long, List<string>>> GetAppProcessesMapAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyDictionary<long, List<string>>>(new Dictionary<long, List<string>>());
        public Task FlushBucketsAsync(IReadOnlyCollection<TrafficBucketDelta> deltas, CancellationToken ct = default) { Flushed.AddRange(deltas); return Task.CompletedTask; }
        public Task<IReadOnlyList<AppTrafficSummary>> QueryAppTrafficAsync(long startUtc, long endUtc, int limit = 200, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AppTrafficSummary>>([]);
        public Task<IReadOnlyList<DomainTrafficSummary>> QueryDomainTrafficAsync(long startUtc, long endUtc, long? appId = null, int limit = 200, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DomainTrafficSummary>>([]);
        public Task<IReadOnlyList<PolicyTrafficSummary>> QueryPolicyTrafficAsync(long startUtc, long endUtc, int limit = 100, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PolicyTrafficSummary>>([]);
        public Task<IReadOnlyList<TimeSeriesTrafficPoint>> QueryTimeSeriesAsync(long startUtc, long endUtc, bool groupByDay, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TimeSeriesTrafficPoint>>([]);
        public Task<(long ProxyUp, long ProxyDown, long DirectUp, long DirectDown)> QueryTotalsAsync(long startUtc, long endUtc, CancellationToken ct = default) => Task.FromResult((0L, 0L, 0L, 0L));
        public Task ArchiveOldHourlyDataAsync(int retainDays = 30, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearTrafficHistoryAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveBackupRecordAsync(ConfigBackupInfo backup, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<ConfigBackupInfo>> GetBackupRecordsAsync(int limit = 30, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ConfigBackupInfo>>([]);
        public Task<string?> GetSettingAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SetSettingAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
    }
}
