using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tideway.Core.Interfaces;
using Tideway.Core.Models;

namespace Tideway.Infrastructure.Persistence;

public sealed class SqliteStorageRepository : ITrafficRepository, IRuleRepository
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public string DatabasePath { get; }

    public SqliteStorageRepository(string? customDbPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customDbPath))
        {
            DatabasePath = customDbPath;
        }
        else
        {
            var dataDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Tideway",
                "data");
            Directory.CreateDirectory(dataDir);
            DatabasePath = Path.Combine(dataDir, "tideway.db");
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        };
        _connectionString = builder.ToString();
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        using var pragma = conn.CreateCommand();
        pragma.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA temp_store = MEMORY;
            PRAGMA cache_size = -8000;
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 3000;
            """;
        await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return conn;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE IF NOT EXISTS apps (
                    id                  INTEGER PRIMARY KEY AUTOINCREMENT,
                    group_key           TEXT NOT NULL UNIQUE,
                    display_name        TEXT NOT NULL,
                    primary_exe_name    TEXT NOT NULL,
                    primary_exe_path    TEXT,
                    publisher           TEXT,
                    icon_hash           TEXT,
                    is_uwp              INTEGER NOT NULL DEFAULT 0,
                    uwp_family_name     TEXT,
                    is_pinned           INTEGER NOT NULL DEFAULT 0,
                    first_seen_utc      INTEGER NOT NULL,
                    last_seen_utc       INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_apps_last_seen ON apps(last_seen_utc DESC);

                CREATE TABLE IF NOT EXISTS app_processes (
                    id                  INTEGER PRIMARY KEY AUTOINCREMENT,
                    app_id              INTEGER NOT NULL REFERENCES apps(id) ON DELETE CASCADE,
                    exe_name_lower      TEXT NOT NULL,
                    exe_path_lower      TEXT NOT NULL UNIQUE,
                    is_manual_override  INTEGER NOT NULL DEFAULT 0,
                    last_seen_utc       INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_app_processes_app_id ON app_processes(app_id);

                CREATE TABLE IF NOT EXISTS traffic_hourly (
                    bucket_hour_utc     INTEGER NOT NULL,
                    app_id              INTEGER NOT NULL REFERENCES apps(id) ON DELETE CASCADE,
                    domain              TEXT NOT NULL,
                    outbound_type       INTEGER NOT NULL,
                    policy_group        TEXT NOT NULL DEFAULT '',
                    node_name           TEXT NOT NULL DEFAULT '',
                    root_domain         TEXT NOT NULL DEFAULT '',
                    upload_bytes        INTEGER NOT NULL DEFAULT 0,
                    download_bytes      INTEGER NOT NULL DEFAULT 0,
                    conn_count          INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (bucket_hour_utc, app_id, domain, outbound_type, policy_group, node_name)
                ) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS idx_th_hour_outbound ON traffic_hourly(bucket_hour_utc, outbound_type);
                CREATE INDEX IF NOT EXISTS idx_th_app_hour ON traffic_hourly(app_id, bucket_hour_utc DESC);

                CREATE TABLE IF NOT EXISTS traffic_daily (
                    bucket_day_utc      INTEGER NOT NULL,
                    app_id              INTEGER NOT NULL REFERENCES apps(id) ON DELETE CASCADE,
                    root_domain         TEXT NOT NULL DEFAULT '',
                    outbound_type       INTEGER NOT NULL,
                    policy_group        TEXT NOT NULL DEFAULT '',
                    upload_bytes        INTEGER NOT NULL DEFAULT 0,
                    download_bytes      INTEGER NOT NULL DEFAULT 0,
                    conn_count          INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (bucket_day_utc, app_id, root_domain, outbound_type, policy_group)
                ) WITHOUT ROWID;

                CREATE TABLE IF NOT EXISTS preset_packs (
                    id                  TEXT PRIMARY KEY,
                    version             TEXT NOT NULL,
                    enabled             INTEGER NOT NULL DEFAULT 0,
                    installed_utc       INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS routing_rules (
                    id                  TEXT PRIMARY KEY,
                    app_id              INTEGER REFERENCES apps(id) ON DELETE SET NULL,
                    preset_id           TEXT REFERENCES preset_packs(id) ON DELETE CASCADE,
                    scope               TEXT NOT NULL,
                    process_names_json  TEXT NOT NULL DEFAULT '[]',
                    match_type          TEXT NOT NULL DEFAULT 'None',
                    target_value        TEXT,
                    action              TEXT NOT NULL,
                    policy_group        TEXT,
                    priority            INTEGER NOT NULL DEFAULT 100,
                    enabled             INTEGER NOT NULL DEFAULT 1,
                    note                TEXT,
                    created_utc         INTEGER NOT NULL,
                    updated_utc         INTEGER NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_rules_enabled_priority ON routing_rules(enabled, priority ASC);

                CREATE TABLE IF NOT EXISTS audit_backups (
                    id                  TEXT PRIMARY KEY,
                    target_file_path    TEXT NOT NULL,
                    backup_file_path    TEXT NOT NULL,
                    sha256              TEXT NOT NULL,
                    reason              TEXT NOT NULL,
                    created_utc         INTEGER NOT NULL
                );

                CREATE TABLE IF NOT EXISTS app_settings (
                    key                 TEXT PRIMARY KEY,
                    value               TEXT NOT NULL,
                    updated_utc         INTEGER NOT NULL
                );
                """;
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<AppEntity> UpsertAppAsync(
        string groupKey,
        string displayName,
        string exeName,
        string? exePath,
        string? publisher,
        string? iconHash,
        bool isUwp,
        string? uwpFamilyName,
        CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            using var tx = conn.BeginTransaction();

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO apps (group_key, display_name, primary_exe_name, primary_exe_path, publisher, icon_hash, is_uwp, uwp_family_name, first_seen_utc, last_seen_utc)
                    VALUES ($gk, $dn, $exe, $path, $pub, $icon, $uwp, $fam, $now, $now)
                    ON CONFLICT(group_key) DO UPDATE SET
                        display_name     = CASE WHEN excluded.display_name <> '' THEN excluded.display_name ELSE apps.display_name END,
                        primary_exe_path = COALESCE(excluded.primary_exe_path, apps.primary_exe_path),
                        publisher        = COALESCE(excluded.publisher, apps.publisher),
                        icon_hash        = COALESCE(excluded.icon_hash, apps.icon_hash),
                        last_seen_utc    = excluded.last_seen_utc;
                    """;
                cmd.Parameters.AddWithValue("$gk", groupKey);
                cmd.Parameters.AddWithValue("$dn", displayName);
                cmd.Parameters.AddWithValue("$exe", exeName);
                cmd.Parameters.AddWithValue("$path", (object?)exePath ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$pub", (object?)publisher ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$icon", (object?)iconHash ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$uwp", isUwp ? 1 : 0);
                cmd.Parameters.AddWithValue("$fam", (object?)uwpFamilyName ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$now", now);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            AppEntity entity;
            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT id, group_key, display_name, primary_exe_name, primary_exe_path, publisher, icon_hash, is_uwp, uwp_family_name, is_pinned, first_seen_utc, last_seen_utc FROM apps WHERE group_key = $gk;";
                sel.Parameters.AddWithValue("$gk", groupKey);
                await using var reader = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await reader.ReadAsync(ct).ConfigureAwait(false);
                entity = ReadAppEntity(reader);
            }

            if (!string.IsNullOrWhiteSpace(exeName))
            {
                var exeLower = exeName.Trim().ToLowerInvariant();
                var pathKey = !string.IsNullOrWhiteSpace(exePath) ? exePath.Trim().ToLowerInvariant() : "name:" + exeLower;
                using var procCmd = conn.CreateCommand();
                procCmd.Transaction = tx;
                procCmd.CommandText = """
                    INSERT INTO app_processes (app_id, exe_name_lower, exe_path_lower, last_seen_utc)
                    VALUES ($aid, $en, $ep, $now)
                    ON CONFLICT(exe_path_lower) DO UPDATE SET last_seen_utc = excluded.last_seen_utc;
                    """;
                procCmd.Parameters.AddWithValue("$aid", entity.Id);
                procCmd.Parameters.AddWithValue("$en", exeLower);
                procCmd.Parameters.AddWithValue("$ep", pathKey);
                procCmd.Parameters.AddWithValue("$now", now);
                await procCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
            return entity;
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task BulkUpsertAppsAsync(
        IReadOnlyList<(string GroupKey, string DisplayName, string ExeName, string? ExePath, string? Publisher, string? IconHash, bool IsUwp, string? UwpFamilyName)> apps,
        CancellationToken ct = default)
    {
        if (apps.Count == 0) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            using var tx = conn.BeginTransaction();

            using var appCmd = conn.CreateCommand();
            appCmd.Transaction = tx;
            appCmd.CommandText = """
                INSERT INTO apps (group_key, display_name, primary_exe_name, primary_exe_path, publisher, icon_hash, is_uwp, uwp_family_name, first_seen_utc, last_seen_utc)
                VALUES ($gk, $dn, $exe, $path, $pub, $icon, $uwp, $fam, $now, $now)
                ON CONFLICT(group_key) DO UPDATE SET
                    display_name     = CASE WHEN excluded.display_name <> '' THEN excluded.display_name ELSE apps.display_name END,
                    primary_exe_path = COALESCE(excluded.primary_exe_path, apps.primary_exe_path),
                    publisher        = COALESCE(excluded.publisher, apps.publisher),
                    icon_hash        = COALESCE(excluded.icon_hash, apps.icon_hash);
                """;
            var pGk = appCmd.Parameters.Add("$gk", SqliteType.Text);
            var pDn = appCmd.Parameters.Add("$dn", SqliteType.Text);
            var pExe = appCmd.Parameters.Add("$exe", SqliteType.Text);
            var pPath = appCmd.Parameters.Add("$path", SqliteType.Text);
            var pPub = appCmd.Parameters.Add("$pub", SqliteType.Text);
            var pIcon = appCmd.Parameters.Add("$icon", SqliteType.Text);
            var pUwp = appCmd.Parameters.Add("$uwp", SqliteType.Integer);
            var pFam = appCmd.Parameters.Add("$fam", SqliteType.Text);
            var pNow = appCmd.Parameters.Add("$now", SqliteType.Integer);

            using var selIdCmd = conn.CreateCommand();
            selIdCmd.Transaction = tx;
            selIdCmd.CommandText = "SELECT id FROM apps WHERE group_key = $gk;";
            var pSelGk = selIdCmd.Parameters.Add("$gk", SqliteType.Text);

            using var procCmd = conn.CreateCommand();
            procCmd.Transaction = tx;
            procCmd.CommandText = """
                INSERT INTO app_processes (app_id, exe_name_lower, exe_path_lower, last_seen_utc)
                VALUES ($aid, $en, $ep, $now)
                ON CONFLICT(exe_path_lower) DO NOTHING;
                """;
            var pAid = procCmd.Parameters.Add("$aid", SqliteType.Integer);
            var pEn = procCmd.Parameters.Add("$en", SqliteType.Text);
            var pEp = procCmd.Parameters.Add("$ep", SqliteType.Text);
            var pPNow = procCmd.Parameters.Add("$now", SqliteType.Integer);

            foreach (var item in apps)
            {
                pGk.Value = item.GroupKey;
                pDn.Value = item.DisplayName;
                pExe.Value = item.ExeName;
                pPath.Value = (object?)item.ExePath ?? DBNull.Value;
                pPub.Value = (object?)item.Publisher ?? DBNull.Value;
                pIcon.Value = (object?)item.IconHash ?? DBNull.Value;
                pUwp.Value = item.IsUwp ? 1 : 0;
                pFam.Value = (object?)item.UwpFamilyName ?? DBNull.Value;
                pNow.Value = now;
                await appCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                if (!string.IsNullOrWhiteSpace(item.ExeName))
                {
                    pSelGk.Value = item.GroupKey;
                    var idObj = await selIdCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                    if (idObj is long appId)
                    {
                        var exeLower = item.ExeName.Trim().ToLowerInvariant();
                        var pathKey = !string.IsNullOrWhiteSpace(item.ExePath) ? item.ExePath.Trim().ToLowerInvariant() : "name:" + exeLower;
                        pAid.Value = appId;
                        pEn.Value = exeLower;
                        pEp.Value = pathKey;
                        pPNow.Value = now;
                        await procCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                }
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task UpdateAppIconHashAsync(long appId, string iconHash, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE apps SET icon_hash = $icon WHERE id = $id;";
            cmd.Parameters.AddWithValue("$icon", iconHash);
            cmd.Parameters.AddWithValue("$id", appId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<AppEntity>> GetAllAppsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, group_key, display_name, primary_exe_name, primary_exe_path, publisher, icon_hash, is_uwp, uwp_family_name, is_pinned, first_seen_utc, last_seen_utc FROM apps ORDER BY last_seen_utc DESC;";
        var list = new List<AppEntity>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(ReadAppEntity(reader));
        }
        return list;
    }

    public async Task<IReadOnlyDictionary<long, List<string>>> GetAppProcessesMapAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT app_id, exe_name_lower FROM app_processes ORDER BY app_id;";
        var dict = new Dictionary<long, List<string>>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var appId = reader.GetInt64(0);
            var exe = reader.GetString(1);
            if (!dict.TryGetValue(appId, out var list))
            {
                list = [];
                dict[appId] = list;
            }
            list.Add(exe);
        }
        return dict;
    }

    public async Task FlushBucketsAsync(IReadOnlyCollection<TrafficBucketDelta> deltas, CancellationToken ct = default)
    {
        if (deltas.Count == 0) return;
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO traffic_hourly (
                    bucket_hour_utc, app_id, domain, outbound_type, policy_group, node_name,
                    root_domain, upload_bytes, download_bytes, conn_count
                ) VALUES ($h, $aid, $dom, $out, $pg, $node, $rdom, $up, $down, $cnt)
                ON CONFLICT (bucket_hour_utc, app_id, domain, outbound_type, policy_group, node_name)
                DO UPDATE SET
                    upload_bytes   = upload_bytes + excluded.upload_bytes,
                    download_bytes = download_bytes + excluded.download_bytes,
                    conn_count     = conn_count + excluded.conn_count;
                """;

            var pH = cmd.Parameters.Add("$h", SqliteType.Integer);
            var pAid = cmd.Parameters.Add("$aid", SqliteType.Integer);
            var pDom = cmd.Parameters.Add("$dom", SqliteType.Text);
            var pOut = cmd.Parameters.Add("$out", SqliteType.Integer);
            var pPg = cmd.Parameters.Add("$pg", SqliteType.Text);
            var pNode = cmd.Parameters.Add("$node", SqliteType.Text);
            var pRdom = cmd.Parameters.Add("$rdom", SqliteType.Text);
            var pUp = cmd.Parameters.Add("$up", SqliteType.Integer);
            var pDown = cmd.Parameters.Add("$down", SqliteType.Integer);
            var pCnt = cmd.Parameters.Add("$cnt", SqliteType.Integer);

            foreach (var d in deltas)
            {
                pH.Value = d.BucketHourUtc;
                pAid.Value = d.AppId;
                pDom.Value = d.Domain;
                pOut.Value = (int)d.OutboundType;
                pPg.Value = d.PolicyGroup;
                pNode.Value = d.NodeName;
                pRdom.Value = d.RootDomain;
                pUp.Value = d.UploadBytes;
                pDown.Value = d.DownloadBytes;
                pCnt.Value = d.ConnCount;
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<AppTrafficSummary>> QueryAppTrafficAsync(long startUtc, long endUtc, int limit = 200, CancellationToken ct = default)
    {
        var procMap = await GetAppProcessesMapAsync(ct).ConfigureAwait(false);
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                a.id, a.group_key, a.display_name, a.primary_exe_name, a.primary_exe_path, a.icon_hash, a.last_seen_utc,
                COALESCE(SUM(CASE WHEN t.outbound_type = 1 THEN t.download_bytes ELSE 0 END), 0) AS proxy_down,
                COALESCE(SUM(CASE WHEN t.outbound_type = 1 THEN t.upload_bytes   ELSE 0 END), 0) AS proxy_up,
                COALESCE(SUM(CASE WHEN t.outbound_type = 0 THEN t.download_bytes ELSE 0 END), 0) AS direct_down,
                COALESCE(SUM(CASE WHEN t.outbound_type = 0 THEN t.upload_bytes   ELSE 0 END), 0) AS direct_up,
                COALESCE(SUM(t.conn_count), 0) AS conn_count
            FROM apps a
            LEFT JOIN traffic_hourly t
                ON t.app_id = a.id AND t.bucket_hour_utc >= $start AND t.bucket_hour_utc < $end
            GROUP BY a.id
            ORDER BY (proxy_down + proxy_up + direct_down + direct_up) DESC, a.last_seen_utc DESC
            LIMIT $lim;
            """;
        cmd.Parameters.AddWithValue("$start", startUtc);
        cmd.Parameters.AddWithValue("$end", endUtc);
        cmd.Parameters.AddWithValue("$lim", limit);

        var list = new List<AppTrafficSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var appId = reader.GetInt64(0);
            var primaryExe = reader.GetString(3);
            var procs = procMap.TryGetValue(appId, out var pl) && pl.Count > 0 ? pl : [primaryExe];
            list.Add(new AppTrafficSummary(
                appId,
                reader.GetString(1),
                reader.GetString(2),
                primaryExe,
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.IsDBNull(5) ? null : reader.GetString(5),
                procs,
                reader.GetInt64(7),
                reader.GetInt64(8),
                reader.GetInt64(9),
                reader.GetInt64(10),
                reader.GetInt64(11),
                reader.GetInt64(6)));
        }
        return list;
    }

    public async Task<IReadOnlyList<DomainTrafficSummary>> QueryDomainTrafficAsync(long startUtc, long endUtc, long? appId = null, int limit = 200, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        var appFilter = appId.HasValue ? "AND app_id = $aid" : "";
        cmd.CommandText = $"""
            SELECT
                domain,
                MAX(root_domain) AS root_domain,
                COALESCE(SUM(CASE WHEN outbound_type = 1 THEN download_bytes + upload_bytes ELSE 0 END), 0) AS proxy_bytes,
                COALESCE(SUM(CASE WHEN outbound_type = 0 THEN download_bytes + upload_bytes ELSE 0 END), 0) AS direct_bytes,
                COALESCE(SUM(CASE WHEN outbound_type = 2 THEN download_bytes + upload_bytes ELSE 0 END), 0) AS rej_bytes,
                COALESCE(SUM(conn_count), 0) AS conn_count,
                MAX(policy_group) AS last_pg,
                MAX(node_name) AS last_node
            FROM traffic_hourly
            WHERE bucket_hour_utc >= $start AND bucket_hour_utc < $end {appFilter}
            GROUP BY domain
            ORDER BY (proxy_bytes + direct_bytes + rej_bytes) DESC
            LIMIT $lim;
            """;
        cmd.Parameters.AddWithValue("$start", startUtc);
        cmd.Parameters.AddWithValue("$end", endUtc);
        cmd.Parameters.AddWithValue("$lim", limit);
        if (appId.HasValue) cmd.Parameters.AddWithValue("$aid", appId.Value);

        var list = new List<DomainTrafficSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new DomainTrafficSummary(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.IsDBNull(6) ? "" : reader.GetString(6),
                reader.IsDBNull(7) ? "" : reader.GetString(7)));
        }
        return list;
    }

    public async Task<IReadOnlyList<PolicyTrafficSummary>> QueryPolicyTrafficAsync(long startUtc, long endUtc, int limit = 100, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                policy_group,
                node_name,
                outbound_type,
                COALESCE(SUM(upload_bytes), 0),
                COALESCE(SUM(download_bytes), 0),
                COALESCE(SUM(conn_count), 0)
            FROM traffic_hourly
            WHERE bucket_hour_utc >= $start AND bucket_hour_utc < $end
            GROUP BY policy_group, node_name, outbound_type
            ORDER BY (SUM(upload_bytes) + SUM(download_bytes)) DESC
            LIMIT $lim;
            """;
        cmd.Parameters.AddWithValue("$start", startUtc);
        cmd.Parameters.AddWithValue("$end", endUtc);
        cmd.Parameters.AddWithValue("$lim", limit);

        var list = new List<PolicyTrafficSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new PolicyTrafficSummary(
                reader.GetString(0),
                reader.GetString(1),
                (OutboundType)reader.GetInt32(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                reader.GetInt64(5)));
        }
        return list;
    }

    public async Task<IReadOnlyList<TimeSeriesTrafficPoint>> QueryTimeSeriesAsync(long startUtc, long endUtc, bool groupByDay, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        var bucketExpr = groupByDay ? "(bucket_hour_utc / 86400) * 86400" : "bucket_hour_utc";
        cmd.CommandText = $"""
            SELECT
                {bucketExpr} AS bucket,
                COALESCE(SUM(CASE WHEN outbound_type = 1 THEN upload_bytes + download_bytes ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN outbound_type = 0 THEN upload_bytes + download_bytes ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN outbound_type = 1 THEN upload_bytes ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN outbound_type = 1 THEN download_bytes ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN outbound_type = 0 THEN upload_bytes ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN outbound_type = 0 THEN download_bytes ELSE 0 END), 0)
            FROM traffic_hourly
            WHERE bucket_hour_utc >= $start AND bucket_hour_utc < $end
            GROUP BY bucket
            ORDER BY bucket ASC;
            """;
        cmd.Parameters.AddWithValue("$start", startUtc);
        cmd.Parameters.AddWithValue("$end", endUtc);

        var list = new List<TimeSeriesTrafficPoint>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new TimeSeriesTrafficPoint(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetInt64(2),
                reader.GetInt64(3),
                reader.GetInt64(4),
                reader.GetInt64(5),
                reader.GetInt64(6)));
        }
        return list;
    }

    public async Task<(long ProxyUp, long ProxyDown, long DirectUp, long DirectDown)> QueryTotalsAsync(long startUtc, long endUtc, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                COALESCE(SUM(CASE WHEN outbound_type = 1 THEN upload_bytes ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN outbound_type = 1 THEN download_bytes ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN outbound_type = 0 THEN upload_bytes ELSE 0 END), 0),
                COALESCE(SUM(CASE WHEN outbound_type = 0 THEN download_bytes ELSE 0 END), 0)
            FROM traffic_hourly
            WHERE bucket_hour_utc >= $start AND bucket_hour_utc < $end;
            """;
        cmd.Parameters.AddWithValue("$start", startUtc);
        cmd.Parameters.AddWithValue("$end", endUtc);

        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
        }
        return (0, 0, 0, 0);
    }

    public async Task ArchiveOldHourlyDataAsync(int retainDays = 30, CancellationToken ct = default)
    {
        var cutoff = DateTimeOffset.UtcNow.AddDays(-retainDays).ToUnixTimeSeconds();
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO traffic_daily (bucket_day_utc, app_id, root_domain, outbound_type, policy_group, upload_bytes, download_bytes, conn_count)
                SELECT (bucket_hour_utc / 86400) * 86400, app_id, root_domain, outbound_type, policy_group,
                       SUM(upload_bytes), SUM(download_bytes), SUM(conn_count)
                FROM traffic_hourly
                WHERE bucket_hour_utc < $cutoff
                GROUP BY (bucket_hour_utc / 86400) * 86400, app_id, root_domain, outbound_type, policy_group
                ON CONFLICT (bucket_day_utc, app_id, root_domain, outbound_type, policy_group)
                DO UPDATE SET
                    upload_bytes   = upload_bytes + excluded.upload_bytes,
                    download_bytes = download_bytes + excluded.download_bytes,
                    conn_count     = conn_count + excluded.conn_count;

                DELETE FROM traffic_hourly WHERE bucket_hour_utc < $cutoff;
                """;
            cmd.Parameters.AddWithValue("$cutoff", cutoff);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task ClearTrafficHistoryAsync(CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM traffic_hourly; DELETE FROM traffic_daily; VACUUM;";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task SaveBackupRecordAsync(ConfigBackupInfo backup, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO audit_backups (id, target_file_path, backup_file_path, sha256, reason, created_utc)
                VALUES ($id, $target, $backup, $sha, $reason, $ts);
                """;
            cmd.Parameters.AddWithValue("$id", backup.Id);
            cmd.Parameters.AddWithValue("$target", backup.TargetFilePath);
            cmd.Parameters.AddWithValue("$backup", backup.BackupFilePath);
            cmd.Parameters.AddWithValue("$sha", backup.Sha256);
            cmd.Parameters.AddWithValue("$reason", backup.Reason);
            cmd.Parameters.AddWithValue("$ts", backup.CreatedUtc);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<IReadOnlyList<ConfigBackupInfo>> GetBackupRecordsAsync(int limit = 30, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, target_file_path, backup_file_path, sha256, reason, created_utc FROM audit_backups ORDER BY created_utc DESC LIMIT $lim;";
        cmd.Parameters.AddWithValue("$lim", limit);
        var list = new List<ConfigBackupInfo>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new ConfigBackupInfo(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt64(5)));
        }
        return list;
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_settings WHERE key = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        var res = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return res is string s ? s : null;
    }

    public async Task SetSettingAsync(string key, string value, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO app_settings (key, value, updated_utc)
                VALUES ($k, $v, $ts)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_utc = excluded.updated_utc;
                """;
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    // === IRuleRepository ===

    public async Task<IReadOnlyList<RoutingRule>> GetAllRulesAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, app_id, preset_id, scope, process_names_json, match_type, target_value,
                   action, policy_group, priority, enabled, note, created_utc, updated_utc
            FROM routing_rules
            ORDER BY priority ASC, created_utc ASC;
            """;
        var list = new List<RoutingRule>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var procs = JsonSerializer.Deserialize<List<string>>(reader.GetString(4)) ?? [];
            list.Add(new RoutingRule(
                reader.GetString(0),
                reader.IsDBNull(1) ? null : reader.GetInt64(1),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                Enum.TryParse<RuleScope>(reader.GetString(3), out var sc) ? sc : RuleScope.App,
                procs,
                Enum.TryParse<TargetMatchType>(reader.GetString(5), out var mt) ? mt : TargetMatchType.None,
                reader.IsDBNull(6) ? null : reader.GetString(6),
                Enum.TryParse<RuleAction>(reader.GetString(7), out var act) ? act : RuleAction.Direct,
                reader.IsDBNull(8) ? null : reader.GetString(8),
                reader.GetInt32(9),
                reader.GetInt32(10) == 1,
                reader.IsDBNull(11) ? null : reader.GetString(11),
                reader.GetInt64(12),
                reader.GetInt64(13)));
        }
        return list;
    }

    public async Task UpsertRuleAsync(RoutingRule rule, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO routing_rules (
                    id, app_id, preset_id, scope, process_names_json, match_type, target_value,
                    action, policy_group, priority, enabled, note, created_utc, updated_utc
                ) VALUES ($id, $aid, $pid, $sc, $procs, $mt, $tv, $act, $pg, $pri, $en, $note, $cu, $uu)
                ON CONFLICT(id) DO UPDATE SET
                    app_id = excluded.app_id,
                    scope = excluded.scope,
                    process_names_json = excluded.process_names_json,
                    match_type = excluded.match_type,
                    target_value = excluded.target_value,
                    action = excluded.action,
                    policy_group = excluded.policy_group,
                    priority = excluded.priority,
                    enabled = excluded.enabled,
                    note = excluded.note,
                    updated_utc = excluded.updated_utc;
                """;
            cmd.Parameters.AddWithValue("$id", rule.Id);
            cmd.Parameters.AddWithValue("$aid", (object?)rule.AppId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pid", (object?)rule.PresetId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$sc", rule.Scope.ToString());
            cmd.Parameters.AddWithValue("$procs", JsonSerializer.Serialize(rule.ProcessNames));
            cmd.Parameters.AddWithValue("$mt", rule.MatchType.ToString());
            cmd.Parameters.AddWithValue("$tv", (object?)rule.TargetValue ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$act", rule.Action.ToString());
            cmd.Parameters.AddWithValue("$pg", (object?)rule.PolicyGroup ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pri", rule.Priority);
            cmd.Parameters.AddWithValue("$en", rule.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$note", (object?)rule.Note ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$cu", rule.CreatedUtc);
            cmd.Parameters.AddWithValue("$uu", rule.UpdatedUtc);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteRuleAsync(string ruleId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM routing_rules WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", ruleId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task DeleteRulesByPresetAsync(string presetId, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM routing_rules WHERE preset_id = $pid;";
            cmd.Parameters.AddWithValue("$pid", presetId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<HashSet<string>> GetEnabledPresetIdsAsync(CancellationToken ct = default)
    {
        await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id FROM preset_packs WHERE enabled = 1;";
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            set.Add(reader.GetString(0));
        }
        return set;
    }

    public async Task SetPresetEnabledAsync(string presetId, string version, bool enabled, CancellationToken ct = default)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = await OpenConnectionAsync(ct).ConfigureAwait(false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO preset_packs (id, version, enabled, installed_utc)
                VALUES ($id, $ver, $en, $ts)
                ON CONFLICT(id) DO UPDATE SET version = excluded.version, enabled = excluded.enabled;
                """;
            cmd.Parameters.AddWithValue("$id", presetId);
            cmd.Parameters.AddWithValue("$ver", version);
            cmd.Parameters.AddWithValue("$en", enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static AppEntity ReadAppEntity(SqliteDataReader reader)
    {
        return new AppEntity(
            reader.GetInt64(0),
            reader.GetString(1),
            reader.GetString(2),
            reader.GetString(3),
            reader.IsDBNull(4) ? null : reader.GetString(4),
            reader.IsDBNull(5) ? null : reader.GetString(5),
            reader.IsDBNull(6) ? null : reader.GetString(6),
            reader.GetInt32(7) == 1,
            reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.GetInt32(9) == 1,
            reader.GetInt64(10),
            reader.GetInt64(11));
    }
}
