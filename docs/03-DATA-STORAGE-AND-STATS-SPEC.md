# 03 - 流量统计核心算法、数据库设计与低资源性能规范

> 本文档定义 `FlowLens` 流量统计引擎的精确增量算法、防重算/防漏算机制、SQLite 数据库完整 DDL Schema、索引与归档策略，以及严格的系统资源占用预算与优化手段。

---

## 1. 流量统计的核心难点与精确算法设计

### 1.1 为什么大多数第三方流量统计都会算错？
Mihomo 的 `WS /connections` 每秒推送一次快照，其中每条连接的 `upload` 和 `download` 是**该连接自建立以来的累计字节数（Cumulative Bytes）**，而非过去 1 秒的增量。简单累加会直接翻倍爆炸；而如果处理不当，还会遇到以下 4 类典型边界问题：
1. **长连接重复计数**：一条长连接持续 30 分钟，每帧都携带越来越大的累计值。
2. **极短连接漏记**：某些 HTTP/DNS 请求存活不足 300ms，在两次 1 秒快照之间就已完成并消失。
3. **内核重启计数清零**：用户重启 Clash Verge 或切换配置后，全局 `downloadTotal` / `uploadTotal` 会归零，若直接做减法会出现极大负数！
4. **出站类型判反**：未确认 `chains` 数组顺序导致把直连记成代理、把代理记成直连。

### 1.2 增量差值状态机（`TrafficAggregationEngine`）

引擎在内存中维护两个核心状态对象：
- `_activeSnapshots`：`Dictionary<string, ConnState>`（Key = `conn.id`，记录上一帧该连接的累计 `Upload`、`Download`、归属 `AppId`、`Host`、`OutboundType`）
- `_globalTotals`：记录上一帧的 `downloadTotal`、`uploadTotal`（用于校验内核重启与兜底短连接差额）

**每一帧快照到达（周期 $T = 1\text{ s}$）的处理流程如下**：

```mermaid
flowchart TD
    S["收到 WS /connections 新快照帧"] --> R{"globalDownloadTotal < prevGlobalDownloadTotal<br/>或内核实例重启?"}
    R -- 是 --> Reset["清空 _activeSnapshots<br/>重置 _globalTotals 基准值<br/>(防止出现负差值)"]
    R -- 否 --> Diff["遍历本帧 connections[]"]
    Reset --> Diff

    Diff --> C{"conn.id 是否在<br/>_activeSnapshots 中?"}
    C -- 否(新连接) --> New["deltaUp = conn.upload<br/>deltaDown = conn.download<br/>解析 AppId/Host/OutboundType<br/>isNewConn = true"]
    C -- 是(存量连接) --> Old["deltaUp = max(0, conn.upload - prev.upload)<br/>deltaDown = max(0, conn.download - prev.download)<br/>isNewConn = false"]

    New & Old --> Accum["累加到内存脏数据聚合池 PendingBuckets<br/>Key = (HourUtc, AppId, Domain, OutboundType, PolicyGroup, NodeName)"]
    Accum --> Speed["累加本帧实时速率:<br/>proxyDownSpeed / directDownSpeed / ..."]
    Speed --> Sweep["清理本帧中已消失的 conn.id<br/>从 _activeSnapshots 移除"]
    Sweep --> Calib["全局差额校准:<br/>shortLivedDelta = (currGlobal - prevGlobal) - sum(connDeltas)<br/>若 shortLivedDelta > 0 记入瞬时短连接补偿桶"]
    Calib --> Flush{"距上次落盘 >= 15s<br/>或脏桶数 >= 200<br/>或程序即将退出?"}
    Flush -- 是 --> DB["异步单事务批量 UPSERT 到 SQLite"]
    Flush -- 否 --> End["推送最新实时速率到 UI (经节流)"]
```

### 1.3 关键字段规范化规则

| 字段 | 规范化逻辑 | 说明 |
| :--- | :--- | :--- |
| **`OutboundType`** | `0 = Direct` (`chains[0] == "DIRECT"`)<br>`1 = Proxy` (其他所有节点)<br>`2 = Rejected` (`chains[0]` 为 `REJECT` / `REJECT-DROP`) | 基于实机验证的 `chains` 顺序（出口在首位） |
| **`PolicyGroup`** | 当 `chains.Length >= 2` 时取 `chains[^1]`，否则取 `chains[0]` | 记录命中的顶层策略组（如 `主代理`、`国内直连`） |
| **`NodeName`** | 取 `chains[0]` | 记录实际出口节点名（或 `DIRECT` / `REJECT`） |
| **`Domain`** | 优先级：`metadata.host` → `metadata.sniffHost` → `metadata.destinationIP`；统一转小写并去除尾部点号 | 避免 `Example.com` 与 `example.com` 被拆成两条记录 |
| **`RootDomain`** | 使用内置轻量公共后缀表（PSL 子集，含 `.com.cn` / `.co.uk` 等）提取二级域名，如 `cdn.steamcontent.com` → `steamcontent.com` | 用于 UI 上推荐 `*.steamcontent.com` 通配规则及域名聚合展示 |
| **`BucketHourUtc`** | `DateTimeOffset.UtcNow` 向下取整到整小时的 Unix 时间戳（秒），如 `1797897600` | 按小时分桶既支持“今日按小时曲线”，又避免单日生成百万行碎片数据 |

---

## 2. SQLite 数据库完整设计

### 2.1 数据库配置与并发策略
- **文件路径**：`%LOCALAPPDATA%\FlowLens\data\flowlens.db`
- **初始化 Pragma（每次打开连接强制执行）**：
  ```sql
  PRAGMA journal_mode = WAL;          -- 读写并发无锁冲突，崩溃安全
  PRAGMA synchronous = NORMAL;        -- 极大降低 SSD 写入放大，WAL 下安全
  PRAGMA temp_store = MEMORY;         -- 临时排序表放内存
  PRAGMA cache_size = -8000;          -- 限制 SQLite 页缓存上限为 ~8 MB，严控内存
  PRAGMA foreign_keys = ON;
  PRAGMA busy_timeout = 3000;
  ```

### 2.2 实体关系图（ER Diagram）

```mermaid
erDiagram
    apps ||--o{ app_processes : "owns"
    apps ||--o{ traffic_hourly : "generates"
    apps ||--o{ traffic_daily : "aggregates"
    apps ||--o{ routing_rules : "targeted_by"
    preset_packs ||--o{ routing_rules : "provides"
    client_profiles ||--o{ audit_backups : "backs_up"

    apps {
        INTEGER id PK
        TEXT group_key UK
        TEXT display_name
        TEXT primary_exe_name
        TEXT primary_exe_path
        TEXT publisher
        TEXT icon_hash
        INTEGER is_uwp
        INTEGER is_pinned
        INTEGER first_seen_utc
        INTEGER last_seen_utc
    }

    app_processes {
        INTEGER id PK
        INTEGER app_id FK
        TEXT exe_name_lower
        TEXT exe_path_lower UK
        INTEGER is_manual_override
        INTEGER last_seen_utc
    }

    traffic_hourly {
        INTEGER bucket_hour_utc PK
        INTEGER app_id PK
        TEXT domain PK
        INTEGER outbound_type PK
        TEXT policy_group PK
        TEXT node_name PK
        TEXT root_domain
        INTEGER upload_bytes
        INTEGER download_bytes
        INTEGER conn_count
    }

    traffic_daily {
        INTEGER bucket_day_utc PK
        INTEGER app_id PK
        TEXT root_domain PK
        INTEGER outbound_type PK
        TEXT policy_group PK
        INTEGER upload_bytes
        INTEGER download_bytes
        INTEGER conn_count
    }

    routing_rules {
        TEXT id PK
        INTEGER app_id FK
        TEXT preset_id FK
        TEXT scope
        TEXT process_names_json
        TEXT match_type
        TEXT target_value
        TEXT action
        TEXT policy_group
        INTEGER priority
        INTEGER enabled
        TEXT note
        INTEGER created_utc
        INTEGER updated_utc
    }

    preset_packs {
        TEXT id PK
        TEXT version
        INTEGER enabled
        INTEGER installed_utc
    }

    client_profiles {
        TEXT id PK
        TEXT adapter_id
        TEXT display_name
        TEXT transport_type
        TEXT endpoint
        TEXT config_dir
        INTEGER is_active
        INTEGER last_connected_utc
    }

    audit_backups {
        TEXT id PK
        TEXT client_profile_id FK
        TEXT target_file_path
        TEXT backup_file_path
        TEXT sha256
        TEXT reason
        INTEGER created_utc
    }
```

### 2.3 完整可执行建表 DDL（`V001_InitialSchema.sql`）

```sql
-- 数据库版本迁移记录表
CREATE TABLE IF NOT EXISTS schema_migrations (
    version         INTEGER PRIMARY KEY,
    applied_utc     INTEGER NOT NULL,
    description     TEXT NOT NULL
);

-- 1. 逻辑应用表（归组后的软件实体，如 Steam / Chrome）
CREATE TABLE IF NOT EXISTS apps (
    id                  INTEGER PRIMARY KEY AUTOINCREMENT,
    group_key           TEXT NOT NULL UNIQUE,       -- 规范化唯一标识，如 "builtin:steam" 或 "path:<sha1>"
    display_name        TEXT NOT NULL,              -- 展示名，如 "Steam"
    primary_exe_name    TEXT NOT NULL,              -- 主进程名，如 "steam.exe"
    primary_exe_path    TEXT,                       -- 主可执行文件完整路径
    publisher           TEXT,                       -- 厂商名，如 "Valve Corporation"
    icon_hash           TEXT,                       -- 本地 icon-cache PNG 文件名（不含后缀）
    is_uwp              INTEGER NOT NULL DEFAULT 0, -- 0=Win32, 1=UWP/MSIX
    uwp_family_name     TEXT,                       -- UWP PackageFamilyName
    is_pinned           INTEGER NOT NULL DEFAULT 0, -- 是否置顶关注
    first_seen_utc      INTEGER NOT NULL,
    last_seen_utc       INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_apps_last_seen ON apps(last_seen_utc DESC);
CREATE INDEX IF NOT EXISTS idx_apps_exe_name ON apps(primary_exe_name COLLATE NOCASE);

-- 2. 应用与实际进程映射表（多进程归组）
CREATE TABLE IF NOT EXISTS app_processes (
    id                  INTEGER PRIMARY KEY AUTOINCREMENT,
    app_id              INTEGER NOT NULL REFERENCES apps(id) ON DELETE CASCADE,
    exe_name_lower      TEXT NOT NULL,              -- 小写进程名，如 "steamwebhelper.exe"
    exe_path_lower      TEXT NOT NULL UNIQUE,       -- 小写完整路径（若无法获取路径则存 "name:<exe_name_lower>"）
    is_manual_override  INTEGER NOT NULL DEFAULT 0, -- 1=用户手工合并/拆分，自动归组不得覆盖
    last_seen_utc       INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_app_processes_app_id ON app_processes(app_id);
CREATE INDEX IF NOT EXISTS idx_app_processes_exe_name ON app_processes(exe_name_lower);

-- 3. 小时级高精度流量统计表（保留最近 30 天，核心热表）
CREATE TABLE IF NOT EXISTS traffic_hourly (
    bucket_hour_utc     INTEGER NOT NULL,           -- 整小时 UTC Unix 秒
    app_id              INTEGER NOT NULL REFERENCES apps(id) ON DELETE CASCADE,
    domain              TEXT NOT NULL,              -- 规范化目标域名或 IP
    outbound_type       INTEGER NOT NULL,           -- 0=Direct, 1=Proxy, 2=Rejected
    policy_group        TEXT NOT NULL DEFAULT '',   -- 顶层策略组
    node_name           TEXT NOT NULL DEFAULT '',   -- 实际出口节点
    root_domain         TEXT NOT NULL DEFAULT '',   -- 提取的根域名（便于推荐通配规则）
    upload_bytes        INTEGER NOT NULL DEFAULT 0,
    download_bytes      INTEGER NOT NULL DEFAULT 0,
    conn_count          INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (bucket_hour_utc, app_id, domain, outbound_type, policy_group, node_name)
) WITHOUT ROWID;

-- 高频查询覆盖索引
CREATE INDEX IF NOT EXISTS idx_th_hour_outbound
    ON traffic_hourly(bucket_hour_utc, outbound_type);
CREATE INDEX IF NOT EXISTS idx_th_app_hour
    ON traffic_hourly(app_id, bucket_hour_utc DESC);
CREATE INDEX IF NOT EXISTS idx_th_domain_hour
    ON traffic_hourly(domain, bucket_hour_utc DESC);

-- 4. 天级长期归档统计表（超过 30 天由小时表自动卷起合并，长期极小体积）
CREATE TABLE IF NOT EXISTS traffic_daily (
    bucket_day_utc      INTEGER NOT NULL,           -- 当日 00:00:00 UTC Unix 秒
    app_id              INTEGER NOT NULL REFERENCES apps(id) ON DELETE CASCADE,
    root_domain         TEXT NOT NULL DEFAULT '',   -- 按根域名聚合压缩行数
    outbound_type       INTEGER NOT NULL,           -- 0=Direct, 1=Proxy, 2=Rejected
    policy_group        TEXT NOT NULL DEFAULT '',
    upload_bytes        INTEGER NOT NULL DEFAULT 0,
    download_bytes      INTEGER NOT NULL DEFAULT 0,
    conn_count          INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (bucket_day_utc, app_id, root_domain, outbound_type, policy_group)
) WITHOUT ROWID;

CREATE INDEX IF NOT EXISTS idx_td_day_outbound
    ON traffic_daily(bucket_day_utc, outbound_type);
CREATE INDEX IF NOT EXISTS idx_td_app_day
    ON traffic_daily(app_id, bucket_day_utc DESC);

-- 5. 内置/社区预设包状态表
CREATE TABLE IF NOT EXISTS preset_packs (
    id                  TEXT PRIMARY KEY,           -- 如 "steam-split"
    version             TEXT NOT NULL,
    enabled             INTEGER NOT NULL DEFAULT 0,
    installed_utc       INTEGER NOT NULL
);

-- 6. FlowLens 托管分流规则表
CREATE TABLE IF NOT EXISTS routing_rules (
    id                  TEXT PRIMARY KEY,           -- GUID
    app_id              INTEGER REFERENCES apps(id) ON DELETE SET NULL,
    preset_id           TEXT REFERENCES preset_packs(id) ON DELETE CASCADE,
    scope               TEXT NOT NULL,              -- "App" | "AppAndTarget" | "GlobalTarget"
    process_names_json  TEXT NOT NULL DEFAULT '[]', -- JSON 数组，如 ["steam.exe","steamwebhelper.exe"]
    match_type          TEXT NOT NULL DEFAULT 'None', -- "None"|"Domain"|"DomainSuffix"|"DomainKeyword"|"IpCidr"|"DstPort"
    target_value        TEXT,                       -- 如 "steamcontent.com"
    action              TEXT NOT NULL,              -- "Direct" | "Proxy" | "Reject"
    policy_group        TEXT,                       -- action="Proxy" 时的目标策略组名
    priority            INTEGER NOT NULL DEFAULT 100,
    enabled             INTEGER NOT NULL DEFAULT 1,
    note                TEXT,
    created_utc         INTEGER NOT NULL,
    updated_utc         INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_rules_enabled_priority
    ON routing_rules(enabled, priority ASC);
CREATE INDEX IF NOT EXISTS idx_rules_app_id
    ON routing_rules(app_id);

-- 7. 已发现或手动配置的 Clash 客户端连接表
CREATE TABLE IF NOT EXISTS client_profiles (
    id                  TEXT PRIMARY KEY,
    adapter_id          TEXT NOT NULL,              -- "clash-verge-rev" | "generic-mihomo" | "clash-sharp"
    display_name        TEXT NOT NULL,
    transport_type      TEXT NOT NULL,              -- "NamedPipe" | "Http"
    endpoint            TEXT NOT NULL,              -- 管道名或 http://127.0.0.1:9090
    secret_protected    TEXT,                       -- 使用 Windows DPAPI (ProtectedData) 加密存储，禁止明文！
    config_dir          TEXT,                       -- 客户端数据目录
    is_active           INTEGER NOT NULL DEFAULT 0,
    last_connected_utc  INTEGER
);

-- 8. 覆写操作审计与备份索引表
CREATE TABLE IF NOT EXISTS audit_backups (
    id                  TEXT PRIMARY KEY,
    client_profile_id   TEXT REFERENCES client_profiles(id) ON DELETE SET NULL,
    target_file_path    TEXT NOT NULL,              -- 如 "...\profiles\Merge.yaml"
    backup_file_path    TEXT NOT NULL,              -- 本地备份文件绝对路径
    sha256              TEXT NOT NULL,
    reason              TEXT NOT NULL,              -- 如 "ApplyRule: steam.exe -> steamcontent.com DIRECT"
    created_utc         INTEGER NOT NULL
);

-- 9. 键值设置表（与 UI 偏好同步）
CREATE TABLE IF NOT EXISTS app_settings (
    key                 TEXT PRIMARY KEY,
    value               TEXT NOT NULL,
    updated_utc         INTEGER NOT NULL
);
```

### 2.4 核心高频 SQL 查询设计

1. **批量增量落盘（单事务 `UPSERT`，每 15 秒一次）**：
   ```sql
   INSERT INTO traffic_hourly (
       bucket_hour_utc, app_id, domain, outbound_type, policy_group, node_name,
       root_domain, upload_bytes, download_bytes, conn_count
   ) VALUES (
       @BucketHourUtc, @AppId, @Domain, @OutboundType, @PolicyGroup, @NodeName,
       @RootDomain, @UploadBytes, @DownloadBytes, @ConnCount
   )
   ON CONFLICT (bucket_hour_utc, app_id, domain, outbound_type, policy_group, node_name)
   DO UPDATE SET
       upload_bytes   = upload_bytes + excluded.upload_bytes,
       download_bytes = download_bytes + excluded.download_bytes,
       conn_count     = conn_count + excluded.conn_count;
   ```

2. **指定时间范围按应用排行（自动分离代理 vs 直连流量）**：
   ```sql
   SELECT
       a.id AS AppId,
       a.display_name AS DisplayName,
       a.icon_hash AS IconHash,
       SUM(CASE WHEN t.outbound_type = 1 THEN t.download_bytes ELSE 0 END) AS ProxyDown,
       SUM(CASE WHEN t.outbound_type = 1 THEN t.upload_bytes   ELSE 0 END) AS ProxyUp,
       SUM(CASE WHEN t.outbound_type = 0 THEN t.download_bytes ELSE 0 END) AS DirectDown,
       SUM(CASE WHEN t.outbound_type = 0 THEN t.upload_bytes   ELSE 0 END) AS DirectUp,
       SUM(t.conn_count) AS ConnCount
   FROM traffic_hourly t
   JOIN apps a ON a.id = t.app_id
   WHERE t.bucket_hour_utc >= @StartUtc AND t.bucket_hour_utc < @EndUtc
   GROUP BY a.id
   ORDER BY (ProxyDown + ProxyUp) DESC
   LIMIT @TopN;
   ```

3. **指定应用下的域名排行（用于应用抽屉一键切直连）**：
   ```sql
   SELECT
       domain,
       root_domain,
       SUM(CASE WHEN outbound_type = 1 THEN download_bytes + upload_bytes ELSE 0 END) AS ProxyBytes,
       SUM(CASE WHEN outbound_type = 0 THEN download_bytes + upload_bytes ELSE 0 END) AS DirectBytes,
       MAX(CASE WHEN outbound_type = 1 THEN policy_group ELSE '' END) AS LastPolicyGroup
   FROM traffic_hourly
   WHERE app_id = @AppId
     AND bucket_hour_utc >= @StartUtc AND bucket_hour_utc < @EndUtc
   GROUP BY domain
   ORDER BY (ProxyBytes + DirectBytes) DESC
   LIMIT 100;
   ```

### 2.5 自动数据卷起归档策略（保持数据库常年小巧）
- 每天凌晨（或软件启动后空闲 60 秒）执行一次后台归档任务：
  1. 将 `traffic_hourly` 中早于 `Now - RetentionDays`（默认 30 天）的记录，按 `(bucket_day_utc, app_id, root_domain, outbound_type, policy_group)` `UPSERT` 卷起进 `traffic_daily`；
  2. 删除已卷起的旧 `traffic_hourly` 记录；
  3. 仅当数据库空闲页占比 > 30% 时按需执行一次 `PRAGMA incremental_vacuum;`（避免阻塞）。
- **体积估算**：普通高强度上网用户 30 天小时表约 `3~8 MB`，一年天级归档表约 `2~5 MB`，长期运行数据库总大小稳定在 **< 20 MB**。

---

## 3. 极低系统资源占用预算与优化手册

这是用户的核心硬指标之一。我们在开发全周期设立明确的**量化性能红线（Performance Budget）**：

| 运行场景 | 内存工作集 (Working Set) 目标 | CPU 占用目标 | 磁盘写入目标 |
| :--- | :--- | :--- | :--- |
| **托盘后台静默运行（关闭主窗口）** | **≤ 30–40 MB** *(v2.0 拆独立后台服务后 ≤ 15 MB)* | 平均 **< 0.5%** | 每 15 秒单次事务写入 < 20 KB |
| **前台打开主窗口（活跃浏览）** | **≤ 80–120 MB** | 平均 **< 2.0%** | 图标按需磁盘缓存读取 |
| **软件冷启动至界面可交互** | — | **< 1.2 秒** | 延迟加载已安装软件全量扫描 |

### 必须落地的 7 项低开销工程实践
1. **关闭窗口即卸载重型视觉树（最有效的省内存手段）**：
   - 用户点击窗口 `×` 隐藏到托盘时，将主 `NavigationView` 内的内容 `Frame.Content` 置空并清空 `BackStack`，释放实时图表、图片控件和列表虚拟化缓存，随后在空闲时调用一次轻量 `GC.Collect(2, GCCollectionMode.Optimized)` + Win32 `SetProcessWorkingSetSize(-1, -1)` 提示系统回收闲置物理页。
2. **窗口失焦/隐藏自动停绘 UI**：
   - 采集引擎持续在后台运行，但一旦主窗口处于隐藏或非活动状态，**完全停止派发 `DispatcherQueue` UI 刷新事件与图表重绘**，仅每 2 秒更新一次托盘 Tooltip 字符串。
3. **轻量化自绘/精简图表组件**：
   - 实时 60 秒波形图与堆叠柱状图避免引入臃肿的重型 WebView 图表；优先使用轻量原生 XAML `Polyline`/`Canvas` 或极简 **Win2D** 绘制，零额外浏览器进程、几乎 0 内存增量且丝滑 60fps。
4. **图片解码像素硬限制**：
   - 所有加载进 `ListView` 的软件图标 `BitmapImage` 必须设置 `DecodePixelWidth = 32`（详情页为 `48`），防止把 `256×256` 图标解码成未压缩大位图白吃内存。
5. **列表 UI 虚拟化 + 差量绑定**：
   - 应用列表、域名列表和实时连接表强制使用 WinUI 3 原生虚拟化 `ListView` / `ItemsRepeater`；实时更新使用 `ObservableCollection` 原地差量属性通知（`[ObservableProperty]`），**严禁每秒清空重建整个集合导致 GC 抖动**！
6. **JSON 零反射流式解析**：
   - Mihomo `/connections` 每秒反序列化全部采用 **`System.Text.Json` Source Generator（`[JsonSerializable]`）**，消除运行时反射开销与大量临时对象分配。
7. **延迟冷启动初始化**：
   - 注册表与 UWP 全量已安装应用扫描在后台低优先级线程延迟 3 秒执行（且将结果缓存，仅按需或每日增量刷新），绝不拖慢软件启动速度。
