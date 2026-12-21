# 02 - 系统架构、Clash 通信接口与核心引擎规范

> 本文档详述 `FlowLens` 的分层架构、基于实机验证的 `Clash Verge Rev 2.6.0` & `Mihomo v1.19.x` IPC 协议、双保险进程识别与图标抓取引擎、安全覆写与热重载机制，以及面向未来多客户端（含 `ClashSharp`）的适配器设计。

---

## 1. 总体分层架构

设计核心原则：**领域核心（`FlowLens.Core`）与 UI 框架（`WinUI 3`）彻底解耦**。这不仅保证极高的可测试性与极低内存开销，更让未来与同技术栈项目（如 `ClashSharp`）共享模块或整合代码时几乎零摩擦。

```mermaid
flowchart TB
    subgraph UI["表现层 FlowLens.App (WinUI 3 + MVVM)"]
        Pages["Pages: Dashboard / Apps / Analytics / Rules / Live / Settings"]
        VMs["ViewModels (CommunityToolkit.Mvvm)"]
        Tray["System Tray Controller (H.NotifyIcon)"]
        I18n["Localization Service (.resw)"]
    end

    subgraph Core["领域核心层 FlowLens.Core (纯 .NET 8 类库，零 UI 依赖)"]
        StatsEngine["TrafficAggregationEngine<br/>增量状态机 + 分桶聚合"]
        RuleCompiler["RuleCompilerEngine<br/>规则排序/冲突检测/YAML 生成"]
        AppGrouper["AppGroupingEngine<br/>多进程归组 + 预设匹配"]
        Interfaces["抽象接口契约<br/>IMihomoClient / IClashClientAdapter / IProcessResolver / ITrafficRepository"]
    end

    subgraph Infra["基础设施层 FlowLens.Infrastructure"]
        MihomoClient["MihomoPipeAndHttpClient<br/>SocketsHttpHandler + NamedPipe + WS"]
        Adapters["客户端适配器集群<br/>ClashVergeRev2Adapter / GenericMihomoAdapter / ClashSharpAdapter(预留)"]
        Win32["Win32 原生引擎<br/>GetExtendedTcpTable / IconExtractor / UwpEnumerator / WinINET SysProxy"]
        Repo["SQLite 仓储层 (WAL + 批量 UPSERT)"]
        Backup["YamlSafeMerger & BackupManager"]
    end

    subgraph External["本机运行环境"]
        Pipe["Named Pipe<br/>\\.\pipe\verge-mihomo-*"]
        Files["Clash Verge 配置目录<br/>verge.yaml / profiles.yaml / Merge.yaml / clash-verge.yaml"]
        DB[("SQLite DB<br/>flowlens.db")]
        OS["Windows 11 OS<br/>TCP表 / Shell图标 / 注册表"]
    end

    Pages <--> VMs
    VMs --> StatsEngine & RuleCompiler & AppGrouper
    Tray --> VMs
    StatsEngine & RuleCompiler & AppGrouper --> Interfaces
    Interfaces -.实现.-> MihomoClient & Adapters & Win32 & Repo & Backup
    MihomoClient <--> Pipe
    Adapters & Backup <--> Files
    Repo <--> DB
    Win32 <--> OS
```

---

## 2. Clash Verge Rev 2.6.0 与 Mihomo 通信协议规范

### 2.1 自动发现策略（Discovery Pipeline）

基于本机实测：`Clash Verge Rev 2.6.0` 默认关闭了 TCP 外部控制（`enable_external_controller: false`），并采用含 64 位 SHA-256 哈希后缀的动态 Windows Named Pipe（例如 `\\.\pipe\verge-mihomo-production-<hash>`）。因此自动发现必须严格按以下优先级链执行：

1. **阶段 1：运行进程扫描**
   - 扫描系统进程，识别客户端外壳与内核进程：
     - `clash-verge` + `verge-mihomo` / `clash-verge-service` → 命中 `ClashVergeRevAdapter`
     - `mihomo-party` / `sparkle` → 命中 `MihomoPartyAdapter`（v1.1）
     - `clash-nyanpasu` → 命中 `ClashNyanpasuAdapter`（v1.1）
     - `ClashSharp` → 命中 `ClashSharpAdapter`（v1.1 预留）
     - 独立 `mihomo` / `clash-meta` → 命中 `GenericMihomoAdapter`
2. **阶段 2：动态枚举本机 Named Pipe（零配置、免密钥最高优先级）**
   - 调用 `Directory.GetFiles(@"\\.\pipe\")` 过滤匹配正则 `^\\\\\.\\pipe\\(verge-mihomo|mihomo-party|nyanpasu|clash-sharp).*$`（排除控制服务管理管道如 `clash-verge-service`）。
   - 对候选管道按优先级排序（`production` 优先于 `sidecar`，避免连上未监听的旧配置管道），并发发送 `GET /version` 探活（超时 1500 ms）。
   - 收到 `200 OK` 且响应体包含 `version` 字段即锁定为主通信通道！
3. **阶段 3：读取客户端配置文件补充元信息（或作为 HTTP 回退）**
   - 对于 Clash Verge Rev 2.x，定位数据目录 `%APPDATA%\io.github.clash-verge-rev.clash-verge-rev\`：
     - 解析 `verge.yaml`：读取 `verge_mixed_port`（如 `7897`）、`enable_system_proxy`、`enable_tun_mode`、`enable_proxy_guard`、`enable_external_controller`、`clash_core`。
     - 解析 `clash-verge.yaml`：读取 `mixed-port`、`mode`、`find-process-mode`、`external-controller`、`secret`、`external-controller-pipe`。
     - 解析 `profiles.yaml`：读取 `current`（当前激活订阅 UID）及全局 `Merge` 文件名（默认 `profiles/Merge.yaml`）。
   - 若阶段 2 未发现可用 Named Pipe，则使用配置中的 `external-controller` + `secret` 通过 HTTP 探活 `GET /version`。
4. **阶段 4：手动连接兜底**
   - 若以上全部未发现，引导用户在设置页输入 HTTP API 地址（如 `http://127.0.0.1:9090`）+ Secret，或手动指定 Named Pipe 名称。

### 2.2 C# HTTP & WebSocket over Named Pipe 核心实现契约

> **关键坑点规避（已实测）**：Mihomo 的 HTTP 响应使用 `Transfer-Encoding: chunked`，严禁手写简单字符串拆包！在 `.NET 8` 中，直接通过 `SocketsHttpHandler.ConnectCallback` 与 `ClientWebSocketOptions` 注入 `NamedPipeClientStream`，即可复用完整的标准 HTTP/1.1 与 WebSocket 协议栈。

```csharp
// 核心传输工厂伪代码契约（位于 FlowLens.Infrastructure/Transport/NamedPipeHttpFactory.cs）
public static HttpClient CreatePipeHttpClient(string pipeName)
{
    var handler = new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = async (context, cancellationToken) =>
        {
            var pipeStream = new NamedPipeClientStream(
                serverName: ".",
                pipeName: pipeName, // 注意：去掉前缀 "\\.\pipe\"
                direction: PipeDirection.InOut,
                options: PipeOptions.Asynchronous);

            await pipeStream.ConnectAsync(timeout: 3000, cancellationToken).ConfigureAwait(false);
            return pipeStream;
        }
    };

    return new HttpClient(handler)
    {
        BaseAddress = new Uri("http://localhost"),
        Timeout = TimeSpan.FromSeconds(10)
    };
}
```

**WebSocket over Named Pipe 连接方案**：
- .NET 8 的 `ClientWebSocket` 不直接接受自定义 `Stream` 作为底层连接（.NET 9+ 提供了 `ConnectAsync(Uri, HttpMessageInvoker, CancellationToken)` 才原生支持！）。
- 因此在 `.NET 8` 下，针对 `WS /connections` 与 `WS /traffic` over Named Pipe，提供两种经验证的干净实现（二选一，推荐方案 A）：
  - **方案 A（推荐，完全原生零依赖）**：使用 `NamedPipeClientStream` 发送标准 RFC 6455 HTTP Upgrade 请求（`Upgrade: websocket` + `Sec-WebSocket-Key`），校验 `101 Switching Protocols` 后，调用 **`WebSocket.CreateFromStream(pipeStream, new WebSocketCreationOptions { IsServer = false, KeepAliveInterval = TimeSpan.FromSeconds(20) })`**！这是 .NET 8 官方内置的标准 API，可直接得到完整标准的 `System.Net.WebSockets.WebSocket` 实例，完美处理分帧、Ping/Pong 与 Close！
  - **方案 B（升级路线）**：若未来将目标框架升级至 `.NET 10`（与 `ClashSharp` 一致），可直接使用 `ClientWebSocket.ConnectAsync(uri, httpMessageInvoker, ct)`。

### 2.3 Mihomo RESTful API 交互契约总表

| 端点 | 方法 / 协议 | 用途 | 关键请求/响应字段 |
| :--- | :--- | :--- | :--- |
| `/version` | `GET` (HTTP) | 探活与内核版本检测 | `{"meta": true, "version": "v1.19.35"}` |
| `/configs` | `GET` (HTTP) | 获取当前运行模式、端口、TUN 状态、`find-process-mode` | `mode`, `mixed-port`, `tun.enable`, `find-process-mode` |
| `/configs` | `PATCH` (HTTP) | 轻量即时修改运行模式（不重载全部规则） | `{"mode": "rule"}` / `{"mode": "global"}` / `{"mode": "direct"}` |
| `/configs?force=true` | `PUT` (HTTP) | **热重载完整配置**（应用新规则后毫秒生效） | `{"path": "<临时编译配置绝对路径>"}` |
| `/proxies` | `GET` (HTTP) | 读取全部代理策略组与节点（供 UI 下拉选择） | 筛选 `type` 为 `Selector` / `URLTest` / `Fallback` / `LoadBalance` 的组 |
| `/proxies/{groupName}` | `PUT` (HTTP) | 切换指定策略组的当前选中节点 | `{"name": "<节点名>"}` |
| `/rules` | `GET` (HTTP) | 读取当前内核已加载的生效规则清单（用于验证注入是否成功） | `rules: [{type, payload, proxy, size}]` |
| `/connections` | `WS` (推荐) / `GET` | **每秒推送活跃连接全量快照**（流量统计核心数据源） | `downloadTotal`, `uploadTotal`, `memory`, `connections[]` |
| `/traffic` | `WS` | 每秒推送实时总上下行速率（仪表盘波形校验源） | `{"up": 12345, "down": 67890}` |
| `/connections/{id}` | `DELETE` (HTTP) | **精准断流止损**：修改某软件/域名规则后立即断开旧连接 | 返回 `204 No Content` |
| `/connections` | `DELETE` (HTTP) | 一键断开全部活跃连接 | 返回 `204 No Content` |

> **关键字段语义（经本机实测确认）**：
> 在 `/connections` 的每条记录中，`chains` 数组顺序为 **`[最终出口, ..., 顶层策略组]`**。
> - 若 `chains[0] == "DIRECT"` → 判定为 **直连（Direct）**
> - 若 `chains[0] == "REJECT"` 或 `"REJECT-DROP"` → 判定为 **阻断（Blocked）**
> - 否则 → 判定为 **代理（Proxy）**，其中 `chains[0]` 为实际出站节点，`chains[^1]` 为命中的顶层策略组。

---

## 3. 双保险进程识别、应用归组与高清图标抓取引擎

### 3.1 为什么需要“双保险进程识别”？
本机实测发现：当 Clash Verge Rev 处于默认设置（`enable_system_proxy: true`, `enable_tun_mode: false`, `find-process-mode: strict`）且规则表中尚无进程规则时，Mihomo 为节省开销会把 `metadata.process` 和 `metadata.processPath` 返回为 `""`。

为此设计 **两级级联解析器（`HybridProcessResolver`）**：

```mermaid
flowchart TD
    A["收到 Mihomo 连接记录 conn"] --> B{"conn.metadata.processPath<br/>或 process 非空?"}
    B -- 是 --> C["直接使用 Mihomo 进程信息"]
    B -- 否 --> D{"conn.metadata.type == 'Inner'?"}
    D -- 是 --> E["归类为 Clash 内核自身请求<br/>(如 DNS/健康检查)"]
    D -- 否 --> F{"sourceIP 是本机回环<br/>127.0.0.1 / ::1 ?"}
    F -- 否 --> G["归类为局域网/未知来源<br/>记录 sourceIP"]
    F -- 是 --> H["查内存短期缓存<br/>(sourcePort -> ProcessInfo, TTL 10s)"]
    H -- 命中 --> I["返回缓存的 PID / 进程名 / exe 路径"]
    H -- 未命中 --> J["调用 Win32 GetExtendedTcpTable<br/>匹配 LocalPort == sourcePort<br/>且 RemotePort == inboundPort"]
    J -- 命中 PID --> K["QueryFullProcessImageNameW<br/>获取完整路径 + 写入缓存"]
    J -- 未命中(连接已瞬时关闭) --> L["归类为 Unknown / Short-Lived"]
```

- **性能控制**：`GetExtendedTcpTable` 全表拉取在 Windows 上仅耗时约 `0.2–0.5 ms`；并且我们对每帧（每秒）**只拉取一次**系统 TCP 表构建 `Dictionary<int, int>(localPort -> pid)` 供该帧所有缺失进程的连接共享查询，CPU 占用近乎为零！
- **权限说明**：普通用户权限下 `OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION)` 即可读取绝大多数用户态软件的路径；极少数 SYSTEM 权限系统服务进程若返回 `ACCESS_DENIED`，降级记录为 `System Service (PID)` 而绝不崩溃。

### 3.2 多进程应用自动归组算法（App Grouping）
用户期望在界面里看到一个干净的 **`Steam`**，而不是分散的 `steam.exe`、`steamwebhelper.exe`、`steamservice.exe`。

`AppGroupingEngine` 按以下优先级将进程归属到同一个逻辑应用（`AppEntity`）：
1. **内置/社区归组规则表**（最高优先级）：明确将已知套壳/多进程软件归并，如：
   - `Steam` ← `steam.exe`, `steamwebhelper.exe`, `steamservice.exe`, `GameOverlayUI.exe`
   - `Google Chrome` ← `chrome.exe`（自动归组多标签渲染进程）
   - `Microsoft Edge` ← `msedge.exe`, `msedgewebview2.exe`（按父进程或独立目录区分）
   - `Discord` ← `Discord.exe`, `Update.exe`（位于 `%LOCALAPPDATA%\Discord\` 下）
2. **UWP / MSIX 包家族归组**：通过 `GetPackageFamilyName` 属于同一 `PackageFamilyName` 的进程自动归为一个应用。
3. **同安装目录 + 同数字签名/产品名归组**：读取 `.exe` 的 `FileVersionInfo.ProductName` 与父目录（排除 `C:\Windows\System32`、`Program Files` 根目录等公共目录），同一软件根目录下的辅助进程自动合并。
4. **用户手工覆盖**：用户可在 UI 上一键“拆分某个子进程单独控制”或“把两个进程合并为一个应用”，偏好持久化至 SQLite `app_processes` 表。

### 3.3 三源应用列表发现（不只是正在联网的软件）
为了满足“即使软件还没打开，也能提前选中它配置分流规则”，应用库合并以下 3 个数据源：
1. **实时/历史联网进程**（来自流量引擎）。
2. **已安装 Win32 应用**：扫描注册表 `HKLM/HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall`（含 `WOW6432Node`）提取 `DisplayName`、`DisplayIcon`、`InstallLocation`，辅以开始菜单 `.lnk` 快捷方式目标路径解析。
3. **已安装 UWP / Microsoft Store 应用**：通过 WinRT `Windows.Management.Deployment.PackageManager` 枚举当前用户包，读取 `AppxManifest.xml` 中的 `DisplayName`、可执行入口与 Logo 路径。

### 3.4 高清图标抓取与缓存管线（Icon Extractor）
- **Win32 `.exe` 提取**：
  1. 优先调用 `SHGetFileInfoW(..., SHGFI_SYSICONINDEX)` + `SHGetImageList(SHIL_EXTRALARGE)`（48×48）或 `SHIL_JUMBO`（256×256），解决传统 `ExtractAssociatedIcon` 只有 32×32 模糊图标的问题；
  2. 将 `HICON` 转换为 BGRA32 位透明 `PNG`（务必及时 `DestroyIcon` 防止 GDI 句柄泄漏！）。
- **UWP 应用提取**：直接定位包安装目录下匹配的高 DPI PNG（优先 `targetsize-48` / `scale-200` / `unplated` 图标）。
- **两级缓存**：
  - **磁盘缓存**：`%LOCALAPPDATA%\FlowLens\icon-cache\<SHA256(exePath|fileMtime)>.png`（统一缩放到 `64×64` PNG，单张仅 3~8 KB，1000 个软件不到 6 MB）。
  - **内存缓存**：LRU 字典仅缓存当前渲染需要的 `BitmapImage`（显式设置 `DecodePixelWidth = 32` 或 `48` 控制内存解码体积），默认缺失图标使用微软内置 `Fluent App Icon` 占位。

---

## 4. 安全规则编译、配置注入与毫秒热生效机制

### 4.1 统一规则数据模型（`RoutingRule`）
```csharp
public enum RuleScope { App, AppAndTarget, GlobalTarget }
public enum TargetMatchType { None, Domain, DomainSuffix, DomainKeyword, IpCidr, DstPort }
public enum RuleAction { Direct, Proxy, Reject }

public sealed record RoutingRule(
    string Id,
    string? AppGroupKey,           // 例如 "steam"
    IReadOnlyList<string> ProcessNames, // 例如 ["steam.exe", "steamwebhelper.exe"]
    RuleScope Scope,
    TargetMatchType MatchType,
    string? TargetValue,           // 例如 "steamcontent.com"
    RuleAction Action,
    string? PolicyGroup,           // Action == Proxy 时目标策略组，如 "主代理"
    int Priority,                  // 数值越小优先级越高
    bool Enabled,
    string Source                  // "user" | "preset:steam-split"
);
```

### 4.2 规则编译优先级与冲突防范（核心正确性保障）
Mihomo 规则按**从上到下首次命中即停止**的原则执行。因此 `RuleCompilerEngine` 生成 YAML 规则列表时，**必须强制遵循严格分层顺序**：

1. **第一层（最具体）：应用 + 目标域名/IP/端口复合规则**（`AppAndTarget`）
   - 示例：`- "AND,((PROCESS-NAME,steam.exe),(DOMAIN-SUFFIX,steamcontent.com)),DIRECT"`
   - *说明*：若该应用归组下有多个进程名（如 `steam.exe` 与 `steamwebhelper.exe`），使用 `OR` 嵌套或逐条展开：
     `- "AND,((OR,((PROCESS-NAME,steam.exe),(PROCESS-NAME,steamwebhelper.exe))),(DOMAIN-SUFFIX,steamcontent.com)),DIRECT"`
   - 这样即使“整软 Steam”设为了代理，下载域名依然优先命中本层的 `DIRECT`！
2. **第二层：全局目标域名/IP 规则**（`GlobalTarget`，如用户勾选“对所有软件生效”）
   - 示例：`- "DOMAIN-SUFFIX,steamcontent.com,DIRECT"`
3. **第三层：整软进程规则**（`App`）
   - 示例：`- "PROCESS-NAME,Thunder.exe,DIRECT"` 或 `- "PROCESS-NAME,steam.exe,主代理"`
4. **第四层：用户原本手写的规则 & 订阅原有规则**（保持原样位于托管区块之后，或允许用户在设置中选择“用户原规则优先 / FlowLens 规则优先”）。

> **策略组校验**：在编译时自动比对 Clash `/proxies` 当前存在的策略组列表。如果用户切换了机场订阅导致原策略组名（如旧名 `"香港节点"`）失效，自动降级映射为当前默认主策略组（或给出清晰 UI 警告），**绝不向内核写入不存在的策略组名导致 Mihomo 启动崩溃！**

### 4.3 `Merge.yaml` 零破坏托管区块注入规范

针对本机实测的 Clash Verge Rev 2.6.0 `profiles/Merge.yaml`（可能已含用户手写规则）：

```yaml
# Profile Enhancement Merge Template for Clash Verge
profile:
  store-selected: true

# FlowLens 自动确保进程匹配开启（若用户原配置未显式关闭）
find-process-mode: always

prepend-rules:
  # >>> FlowLens Managed Rules START (Do Not Edit Manually) >>>
  - "AND,((PROCESS-NAME,steam.exe),(DOMAIN-SUFFIX,steamcontent.com)),DIRECT"
  - "PROCESS-NAME,Thunder.exe,DIRECT"
  # <<< FlowLens Managed Rules END <<<
  # 以下为用户原有手写规则，FlowLens 100% 原样保留：
  - "DOMAIN-SUFFIX,googleapis.com,主代理"
  - "DOMAIN-SUFFIX,google.com,主代理"
```

**原子安全写入 5 步铁律**：
1. **快照备份**：每次写入前复制原 `Merge.yaml` 到 `%LOCALAPPDATA%\FlowLens\backups\verge\Merge_<yyyyMMdd_HHmmss>.yaml`（滚动保留最近 20 份，并记录 SHA-256 防止重复备份无变化文件）。
2. **UTF-8 无 BOM 编解码**：严格使用 `new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)`，防止中文策略组名乱码。
3. **区块精准替换**：定位 `START` / `END` 注释标记仅替换区间内容；首次写入时解析 `prepend-rules:` 节点并在其首部插入托管区块，**绝不破坏文件其他字段（如 `dns`、`sniffer`、`profile`）和用户的其他注释**。
4. **YAML 语法预校验**：写入临时文件 `Merge.yaml.tmp` 后，立即用 `YamlDotNet` 完整反序列化校验语法合法性。
5. **原子替换**：校验通过后调用 `File.Replace` 替换目标文件。

### 4.4 双写毫秒级热生效与回滚时序

因为 Clash Verge Rev 修改 `Merge.yaml` 后通常不会自动立即重新编译并重载运行中的内核，因此采用 **“持久化写入 `Merge.yaml` + 运行态热注入 `PUT /configs?force=true`”** 双写机制：

```mermaid
sequenceDiagram
    actor User as 用户
    participant UI as FlowLens UI
    participant Compiler as RuleCompiler
    participant Merger as Merge.yaml 写入器
    participant Core as Mihomo 内核 (Named Pipe)

    User->>UI: 点击 "Steam -> *.steamcontent.com 设为直连"
    UI->>Compiler: 编译托管规则列表 + 校验策略组存在性
    Compiler-->>UI: 生成合法 Mihomo 规则数组
    UI->>Merger: 1. 备份并原子更新 profiles/Merge.yaml (持久化)
    Merger-->>UI: 写入成功
    UI->>UI: 2. 读取当前 clash-verge.yaml 并在内存将托管规则注入 rules 顶部<br/>写出临时运行配置 %LOCALAPPDATA%\FlowLens\runtime\active-config.yaml
    UI->>Core: 3. PUT /configs?force=true {"path": "...active-config.yaml"}
    alt 内核校验并热重载成功 (204 No Content)
        Core-->>UI: 204 OK (毫秒生效)
        opt 用户勾选“立即断开旧连接”
            UI->>Core: 4. GET /connections 筛选命中 steam.exe + steamcontent.com 的旧连接
            UI->>Core: DELETE /connections/{id} 逐条断开触发重连
        end
        UI-->>User: Toast 提示“规则已生效，旧连接已重连”
    else 内核返回 400 错误 (规则/配置异常)
        Core-->>UI: 400 Bad Request + 错误原因
        UI->>Merger: 自动从刚才的备份恢复 Merge.yaml
        UI-->>User: 弹出详细错误提示，保持原网络不中断
    end
```

> **边界保护**：在写入 `active-config.yaml` 前，保持原 `clash-verge.yaml` 中的 `external-controller-pipe`、`mixed-port`、`tun`、`dns`、`proxies`、`proxy-groups` 100% 不变，仅更新 `find-process-mode`（如开启）和 `rules` 顶部托管规则区间！同时，监听 `clash-verge.yaml` 的 `FileSystemWatcher`：一旦用户在 Clash Verge 里切换了订阅并触发重新编译，由于我们的规则已经持久化在 `Merge.yaml`，Clash Verge 会自动把我们的规则编进新配置，无需人工干预！

---

## 5. 多客户端适配器架构（含 Clash# 合作预留）

为确保软件不止绑定 Clash Verge Rev，并为未来与 `ClashSharp` 等开源项目合作打好底层接口基础，定义统一抽象接口 `IClashClientAdapter`：

```csharp
public interface IClashClientAdapter
{
    string AdapterId { get; }          // 如 "clash-verge-rev", "clash-sharp", "generic-mihomo"
    string DisplayName { get; }        // 如 "Clash Verge Rev"
    ClientCapabilities Capabilities { get; } // 声明支持的能力位：Pipe/HTTP/Override/SysProxy/MCP

    Task<ClientDetectionResult?> DetectAsync(CancellationToken ct);
    Task<IMihomoClient> CreateClientAsync(ClientConnectionInfo info, CancellationToken ct);
    Task<RuleApplyResult> ApplyManagedRulesAsync(
        IReadOnlyList<string> compiledRules,
        bool ensureFindProcessAlways,
        CancellationToken ct);
    Task<bool> SetSystemProxyAsync(bool enabled, CancellationToken ct);
    Task<IReadOnlyList<ConfigBackupInfo>> ListBackupsAsync(CancellationToken ct);
    Task RestoreBackupAsync(string backupId, CancellationToken ct);
}
```

### 各适配器规划表

| 适配器 | 阶段 | 自动识别特征 | 通信方式 | 规则持久化方式 |
| :--- | :---: | :--- | :--- | :--- |
| **`ClashVergeRevAdapter`** | **v1.0** | 进程 `clash-verge` + `%APPDATA%\io.github.clash-verge-rev.clash-verge-rev\` | 优先 Named Pipe `verge-mihomo-*`，回退 HTTP | 托管注入 `profiles/Merge.yaml` + 热重载 |
| **`GenericMihomoAdapter`** | **v1.0** | 任意监听端口/Pipe 的 Mihomo 核心 | 用户配置或默认 `127.0.0.1:9090` + Secret | 支持仅热生效或指定用户 `config.yaml` 路径注入 |
| **`ClashSharpAdapter`** | **v1.1** | 进程 `ClashSharp` + 默认端口 `10000` / MCP `127.0.0.1:20000/mcp` | Mihomo API + 可选对接 Clash# 官方 MCP Server 读写状态 | 对接 Clash# 覆写/配置导入接口（后续与作者对齐官方推荐扩展接口） |
| **`MihomoPartyAdapter`** | **v1.1** | `%APPDATA%\mihomo-party\` / Sparkle | Named Pipe / HTTP | 注入全局覆写配置 + 热重载 |
| **`ClashNyanpasuAdapter`** | **v1.1** | `%APPDATA%\clash-nyanpasu\` | Named Pipe / HTTP | 注入全局 Merge + 热重载 |

---

## 6. 系统代理开关与防冲突策略

本机实测发现 Clash Verge Rev 提供了 `enable_proxy_guard`（代理守卫）配置项：
- 当用户通过 `FlowLens` 切换系统代理开关时：
  1. 首先检测 Clash Verge 的 `verge.yaml` 中 `enable_proxy_guard` 是否为 `true`；
  2. 通过 Win32 注册表 `HKCU\Software\Microsoft\Windows\CurrentVersion\Internet Settings` 更新 `ProxyEnable`、`ProxyServer`（`127.0.0.1:<mixed-port>`）和 `ProxyOverride`，并调用 `wininet.dll` 的 `InternetSetOption(INTERNET_OPTION_SETTINGS_CHANGED)` 与 `INTERNET_OPTION_REFRESH` 立即通知所有浏览器生效；
  3. 若 `enable_proxy_guard: true` 且用户在 `FlowLens` 中关闭系统代理，在 UI 上给出清晰提示（避免 30 秒后被 Clash Verge 代理守卫自动重新打开造成用户困惑），或同步调整对应配置。

---

## 7. v2.0 预留扩展点：独立透明分流引擎抽象

尽管 v1.0 专注免驱动的 Clash 协同路线，我们在 `FlowLens.Core` 中提前定义 `ITrafficRoutingEngine` 顶层抽象，区分两种引擎实现：
- `MihomoRuleRoutingEngine`（v1.0 默认实现，免驱动、支持策略组级分流）；
- `WinDivertTransparentEngine`（v2.0 可选插件实现：基于 WinDivert + DNS 关联表 + TLS ClientHello SNI / HTTP Host 嗅探，将指定进程流量透明转发至 Clash `mixed-port` 或放行直连，无需开启 Clash TUN 模式）。

由于 UI 和 SQLite 统计层全部面向统一抽象接口编程，未来引入 v2.0 透明引擎时，**UI 层和数据库层几乎无需大改**。
