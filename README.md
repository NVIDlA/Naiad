<p align="center">
  <img src="assets/naiad-icon.svg" width="88" height="88" alt="水泽 Naiad Logo" />
</p>

<h1 align="center">水泽 · Naiad</h1>
<p align="center"><strong>面向 Windows 11 的原生 WinUI 3 应用分流与流量统计伴侣</strong></p>

<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-Apache_2.0-blue.svg" alt="License" /></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2011%20%2F%20WinUI%203-0078D4" alt="Platform" />
  <img src="https://img.shields.io/badge/.NET-8.0-512BD4" alt=".NET 8" />
  <img src="https://img.shields.io/badge/Client-Clash%20Verge%20Rev%202.x%20Only-orange" alt="Clash Verge Rev 2.x Only" />
</p>

> [!IMPORTANT]
> **兼容性提醒：当前版本（`v0.1.0`）目前仅正式支持 `Clash Verge Rev 2.x`（Mihomo 内核）。**  
> 本项目的零配置 Named Pipe 自动发现与 `Merge.yaml` 安全规则托管均围绕 Clash Verge Rev 2.x 实机适配。其他代理客户端（`ClashSharp`、`Mihomo Party`、`Clash Nyanpasu` 等）暂未完整适配，将在后续版本逐步扩展。

---

## 核心功能一览

- **零配置直连**：自动发现并免密钥连接 `Clash Verge Rev 2.x` 内核，无需手动开启 HTTP 外部控制。
- **应用级 & 子域名精细分流**：一键设置单个软件 `直连 / 指定策略组代理 / 阻断`，并可钻取软件内部域名单独分流（例如 Steam 商店走代理、游戏下载走直连）。
- **代理 vs 直连流量统计**：精准统计每个软件与域名的实时网速和历史流量（SQLite 持久化 + CSV 导出），一眼定位偷跑流量的应用。
- **安全配置托管**：仅修改 `Merge.yaml` 内独立托管区块，100% 保留原有规则；写入前自动快照留档，热重载失败自动回滚。
- **原生 WinUI 3 体验**：Windows 11 Mica 材质、响应式双栏/单栏布局、简/繁/英三语切换、最小化到系统托盘释放内存。

<details>
<summary><strong>点击展开：功能详细介绍与页面说明</strong></summary>

### 6 大功能页面
1. **概览仪表盘**：实时连接状态、系统代理与 `规则 / 全局 / 直连` 快捷切换、60 秒代理/直连双轨实时波形图、今日耗流 Top 8 应用排行。
2. **应用与分流**：自动扫描本机已安装 Win32 / Microsoft Store 应用与高清图标，自动归组多进程软件（如 Steam、Chrome、Edge 等）；点击软件可钻取实时/历史域名生成 `AND` 复合规则，并支持立即断开旧连接按新规则重连。
3. **流量统计中心**：支持 `今日 / 昨日 / 近 7 天 / 近 30 天` 与 `按应用 / 按域名 / 按策略组` 多维堆叠趋势图、明细排行及 CSV 导出。
4. **预设与规则中心**：内置 4 套开箱即用预设（Steam 商店/下载分离、国内网盘与下载器直连、主流游戏平台下载直连、Windows 更新直连），支持预览注入 YAML 与手动热重载。
5. **实时连接监视器**：原地无闪烁差量刷新，支持按进程/域名/规则/节点检索、单条切直连与断开连接。
6. **设置与系统托盘**：历史 `Merge.yaml` 快照筛选与一键无损恢复、深浅色与三语热切换、开机静默自启；纯 Win32 轻量托盘支持悬停看网速与右键切换模式。

### 底层技术保障
- **双保险进程识别**：结合 Mihomo 进程字段与 Win32 `GetExtendedTcpTable` 本地端口反查，即使 Clash 默认 `find-process-mode: strict` 也能完整识别应用与图标。
- **免管理员内存热重载**：通过 Mihomo 内存 `payload` 毫秒级热重载配置，规避服务模式路径校验限制。
- **本地离线持久化**：所有流量统计与配置备份仅保存在本机 SQLite（WAL 模式）与本地目录，不上传任何配置或节点信息。

更多架构、协议与数据库设计细节请参阅 [`docs/`](docs/README.md)。

</details>

---

## 快速开始

### 1. 直接使用（推荐）
- **运行前提**：Windows 10 (19041+) / Windows 11 (x64)，正在运行 **`Clash Verge Rev 2.x`**。
- **免装环境**：Release 提供的两个完整包均已内置 `.NET 8 Runtime` 与 `Windows App SDK`，**无需额外安装任何运行库**。
- 前往 [Releases](../../releases) 按需下载：
  - **`Naiad-v*-win-x64-Setup.exe`**（推荐）：标准安装版，双击向导安装，自动创建快捷方式并支持系统卸载。
  - **`Naiad-v*-win-x64-Portable.zip`**：绿色便携版，解压后双击 `Naiad.exe` 即用。

### 2. 从源码构建
需要 `.NET 8 SDK`（无需安装 Visual Studio）：

```powershell
dotnet restore Tideway.sln
dotnet test tests/Tideway.Core.Tests/Tideway.Core.Tests.csproj
dotnet build src/Tideway.App/Tideway.App.csproj -c Release -p:Platform=x64
```

---

## 路线图

- **v0.1 ~ v1.0（当前）**：专注 `Clash Verge Rev 2.x` 深度适配、可视化精细分流、流量统计与安全回滚。
- **v1.1（规划）**：新增 `ClashSharp`、`Mihomo Party`、`Clash Nyanpasu` 客户端适配与偷跑流量 Toast 提醒。
- **v2.0（规划）**：引入可选的免 TUN **WinDivert 透明拦截引擎**，支持脱离 Clash TUN 或配合其他代理客户端实现全软件级分流。

---

## 开源协议

本项目基于 [Apache License 2.0](LICENSE) 开源。
