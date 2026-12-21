# 水泽 (Naiad) 详细开发文档总览

> **正式项目名称**：中文 **水泽 · 应用分流与流量统计** ｜ 英文 **Naiad · Per-App Routing & Traffic Stats**  
> **定稿图标**：精修 1C「双境切面水滴（Crisp Dual-Cut Drop）」纯矢量 SVG（[`assets/naiad-icon.svg`](../assets/naiad-icon.svg)）  
> **开源协议**：**Apache License 2.0**  
> **演进路线**：v1.x 专注免驱动 Clash/Mihomo 生态深度协同；**v2.0 视需求引入可选的免 TUN WinDivert 透明拦截引擎**  
> **文档版本**：v1.1.0（品牌与架构定稿版）  
> **编写日期**：2026-12-22

---

## 1. 文档导航

本开发文档按工程领域拆分为 4 份独立规范，建议按顺序阅读；后续编码阶段可直接作为每一模块的实施蓝图与验收基准：

| 序号 | 文档 | 覆盖内容 | 适用读者 |
| :---: | :--- | :--- | :--- |
| 01 | [产品需求与 WinUI 3 界面交互规范](./01-PRODUCT-AND-UI-SPEC.md) | 产品闭环、MoSCoW 需求边界、6 大核心页面线框与交互细节、系统托盘规范、Fluent Design 2 视觉体系、多语言（i18n）与预设模板规范 | 产品规划 / UI 评审 / 验收 |
| 02 | [系统架构、Clash 接口与引擎规范](./02-ARCHITECTURE-AND-ENGINE-SPEC.md) | 总体分层架构、Clash Verge Rev 2.6.0 实机协议、Named Pipe HTTP/WS 通信实现、进程双保险反查、高清图标提取管线、`Merge.yaml` 安全覆写与热生效机制、多客户端适配器（含 Clash#） | 架构设计 / 后端与核心开发 |
| 03 | [流量统计核心算法与数据库规范](./03-DATA-STORAGE-AND-STATS-SPEC.md) | 累计转增量状态机（防重算/防漏算）、代理/直连判定规则、SQLite 完整 DDL 与索引、数据归档清理策略、低内存/低 CPU 性能预算与优化手段 | 核心算法 / 数据库 / 性能调优 |
| 04 | [工程结构、安全红线、测试与合作路线图](./04-ENGINEERING-ROADMAP-AND-TESTING.md) | Solution 目录结构、NuGet 依赖清单、容错与安全隐私红线、错误码表、分阶段开发排期、QA 验收清单、GitHub 开源发布及与 Clash# 等生态项目合作路径 | 项目管理 / QA / 开源运营 |

---

## 2. 本机实机环境与 Clash Verge Rev 2.6.0 验证基线

本套开发文档并非纸上谈兵，以下关键设计均已在本机开发环境中完成**实机只读验证**（敏感路径与配置内容已脱敏）：

| 验证项 | 实机观测结果 | 对架构设计的直接影响 |
| :--- | :--- | :--- |
| **操作系统** | Windows 11 家庭版 `10.0.26300` (Build 26300) | 100% 原生支持 WinUI 3、Mica / Mica Alt 材质与现代系统通知 |
| **本机 .NET 环境** | 已安装 `.NET 8.0.428 SDK`，同时存在 `.NET 8.0.34` 与 `.NET 10.0.16` Desktop Runtime | 工程首期以 `net8.0-windows10.0.22621.0` 为目标框架即可零障碍编译；代码保持 .NET 10 前向兼容，便于未来与 `ClashSharp` (.NET 10) 对齐 |
| **Clash 客户端版本** | `Clash Verge Rev 2.6.0` + `clash-verge-service` + `verge-mihomo` (内核 `Mihomo v1.19.35`) | 首个深度适配对象确定为 **Clash Verge Rev 2.6.x**，兼顾通用 Mihomo API |
| **实机 IPC 通道** | `enable_external_controller: false`（HTTP 接口默认关闭）；实际活跃命名管道为 `\\.\pipe\verge-mihomo-production-<64位哈希>`，与 `clash-verge.yaml` 中的 `sidecar-release-<哈希>` 存在差异 | **严禁硬编码管道名或依赖 HTTP 9090 端口**！必须动态枚举 `\\.\pipe\` 匹配 `verge-mihomo-*` 并通过 `GET /version` 探活，做到零配置、免密钥秒连 |
| **进程字段行为** | 默认配置 `enable_system_proxy: true`、`enable_tun_mode: false`、`find-process-mode: strict`；无进程规则时 `/connections` 返回的 `process` / `processPath` 为空字符串，但提供 `sourceIP=127.0.0.1`、`sourcePort`、`inboundPort=7897` | 必须设计**双保险进程识别机制**：优先读取 Mihomo 字段，若为空则立即通过 Win32 `GetExtendedTcpTable` 反查本地端口对应的 PID 与 exe 路径，确保零改动即可精准统计各软件流量 |
| **出站链顺序** | 实测 `chains` 为 `["<出口节点>", "<子组>", "<顶层组>"]` 或 `["DIRECT", "<直连组>"]` | 明确出站类型判定以 `chains[0]` 为准（`DIRECT` / `REJECT` / 代理节点），避免统计反转 Bug |
| **覆写与编码** | 全局扩展覆写位于 `%APPDATA%\io.github.clash-verge-rev.clash-verge-rev\profiles\Merge.yaml`（UTF-8 无 BOM），支持 `prepend-rules` 且可能包含用户手写规则 | 覆写写入必须强制 UTF-8 无 BOM、采用**托管区块标记注入**并保留用户原有规则，写入前自动备份，且通过 `PUT /configs?force=true` 实现热生效 |

---

## 3. 核心技术选型总览

| 层级 | 选型方案 | 选型理由 |
| :--- | :--- | :--- |
| **开发语言** | C# 12 (.NET 8，预留 .NET 10 升级路径) | 与 Windows API 互操作极佳、开发效率高、与 `ClashSharp` 技术栈同源便于未来生态合作 |
| **桌面 UI 框架** | **WinUI 3** (Windows App SDK 1.6+) | 微软新款软件（Win11 设置、PowerToys、新记事本）同源原生框架，原生 Mica/Fluent 2 质感 |
| **架构模式** | MVVM (`CommunityToolkit.Mvvm`) + Clean Architecture 分层 | 核心业务逻辑（`FlowLens.Core`）与 UI 彻底解耦，可独立测试与跨项目复用 |
| **本地通信** | `SocketsHttpHandler` + `NamedPipeClientStream` / `ClientWebSocket` | 原生支持 HTTP/WebSocket-over-NamedPipe，自动处理 chunked 编码与断线重连 |
| **本地数据库** | **SQLite** (`Microsoft.Data.Sqlite` + `Dapper`) | 单文件零服务依赖、WAL 模式并发好、聚合查询毫秒级、极低内存占用 |
| **配置解析** | `YamlDotNet` + 受控区块注入器 | 精准解析与校验 Mihomo YAML，同时以最小侵入原则保护用户原注释与手写规则 |
| **系统托盘** | `H.NotifyIcon.WinUI` | 成熟支持 WinUI 3 托盘图标、原生菜单、关闭窗口隐藏至托盘并释放重资源 |
| **开源协议** | 推荐 **MIT**（备选 **AGPL-3.0**） | MIT 对生态合作最友好，可单向兼容合入 AGPL-3.0 项目（如 `ClashSharp`）；若需防闭源商用则选 AGPL-3.0 |

---

## 4. 核心产品价值闭环

```mermaid
flowchart LR
    A["1. 零配置自动发现<br/>Named Pipe 秒连 Clash Verge 2.6"] --> B["2. 实时透视统计<br/>按软件(带图标)+域名<br/>区分 代理 vs 直连 流量"]
    B --> C["3. 发现偷跑/异常<br/>如 Steam 下载走代理<br/>消耗大量代理流量"]
    C --> D["4. 一键可视化分流<br/>整软直连 或 单域名直连<br/>AND(进程+域名)规则"]
    D --> E["5. 安全写入+热生效<br/>保留用户原配置并备份<br/>可选立即断开旧连接"]
    E --> B
```
