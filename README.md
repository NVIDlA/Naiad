<p align="center">
  <img src="assets/naiad-icon.svg" width="96" height="96" alt="水泽 Naiad Logo" />
</p>

<h1 align="center">水泽 · 应用分流与流量统计</h1>
<p align="center"><strong>Naiad · Per-App Routing &amp; Traffic Stats</strong></p>

<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-Apache_2.0-blue.svg" alt="License" /></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2011%20%2F%20WinUI%203-0078D4" alt="Platform" />
  <img src="https://img.shields.io/badge/.NET-8.0-512BD4" alt=".NET 8" />
</p>

---

**水泽（Naiad）** 是一款面向 Windows 11 的现代化原生 **应用分流与流量统计伴侣工具**，当前 v1.x 深度对接 Clash / Mihomo 生态（免驱动、零配置直连），v2.0 规划可选的**免 TUN WinDivert 透明拦截引擎**。

## 核心特性

- **零配置自动对接 Clash Verge Rev 2.x**：原生通过 Windows Named Pipe 免密钥直连 Mihomo 内核（无需手动开启 HTTP External Controller），同时支持手动 HTTP API 兜底。
- **应用级 + 应用内子请求精细分流**：
  - 自动抓取已安装 Win32 / Microsoft Store 应用与高清图标，自动归组多进程软件（如 Steam、Chrome、Edge 等）；
  - 既可整软设为 `直连 / 代理(指定策略组) / 阻断`，也可钻取软件内部具体请求的域名（例如 **Steam 商店走代理、游戏下载 `*.steamcontent.com` 走直连**）；
  - 安全托管区块注入 `Merge.yaml`（100% 保留原有自定义规则 + 每次修改自动留档快照支持筛选与一键无损恢复 + 内存 payload 毫秒热重载失败自动回滚 + 可选立即断开旧连接止损）。
- **精确代理 vs 直连流量透视**：
  - 双保险进程识别（Mihomo 进程字段 + Win32 `GetExtendedTcpTable` 本地端口反查）；
  - 实时 60 秒代理/直连双轨速率曲线 + SQLite 长期按小时/按天统计（按应用、按域名、按策略组排行 + CSV 导出）。
- **微软新款原生 UI & 多分辨率响应式自适应**：
  - 纯原生 WinUI 3 + Windows 11 Mica 材质，自动跟随深浅色；
  - 跨屏 DPI/分辨率感知的动态最小窗口限制 + 半屏单栏/宽屏双栏无缝切换；
  - 简体中文 / 繁體中文 / English 三语热切换；关闭窗口自动隐藏至系统托盘并释放 UI 内存。

## 路线图

- **v1.0**：Clash Verge Rev 2.x 零配置 Named Pipe 对接、可视化应用与子请求分流、精确流量统计、场景预设与备份回滚。
- **v1.1**：扩展 `ClashSharp`（含 MCP 联动）、`Mihomo Party`、`Clash Nyanpasu` 专属适配器，支持异常偷跑流量 Toast 提醒。
- **v2.0（规划）**：引入可选的**免 TUN WinDivert 透明拦截引擎**（含 DNS 关联与 TLS SNI / HTTP Host 嗅探），在不开启 Clash TUN 模式或配合其他 SOCKS5/HTTP 代理客户端时也能实现全软件级透明分流。

## 快速构建与运行

需要 Windows 10 (19041+) / Windows 11 及 `.NET 8 SDK`：

```powershell
dotnet restore Tideway.sln
dotnet test tests/Tideway.Core.Tests/Tideway.Core.Tests.csproj
dotnet build src/Tideway.App/Tideway.App.csproj -c Release -p:Platform=x64
```

详细开发与架构规范见 [`docs/`](docs/README.md)。

## 开源协议

本项目基于 [Apache License 2.0](LICENSE) 开源。
