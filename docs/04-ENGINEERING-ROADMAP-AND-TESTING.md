# 04 - 工程结构、安全红线、测试验收与开源合作路线图

> 本文档定义 `FlowLens` 的完整代码目录结构、NuGet 依赖清单、错误处理与隐私安全红线、分阶段开发排期、QA 验收清单，以及面向 GitHub 发布与 `ClashSharp` 等开源项目的合作衔接规划。

---

## 1. Visual Studio / .NET Solution 工程结构

严格按整洁架构（Clean Architecture）组织，**将领域核心独立成无 UI 依赖的类库**，方便未来独立发包或与同技术栈 WinUI 3 项目（如 `ClashSharp`）直接共享模块：

```text
FlowLens/
├── .github/
│   ├── workflows/
│   │   ├── ci-build-test.yml           # PR/Push 自动编译与单元测试
│   │   └── release-package.yml         # 打 Tag 自动构建便携包 + MSIX 并发布 GitHub Release
│   └── ISSUE_TEMPLATE/
│       ├── bug_report.yml
│       └── preset_submission.yml       # 社区贡献软件分流预设模板（如某游戏/下载器）
├── docs/                               # 本套详细开发文档
│   ├── README.md
│   ├── 01-PRODUCT-AND-UI-SPEC.md
│   ├── 02-ARCHITECTURE-AND-ENGINE-SPEC.md
│   ├── 03-DATA-STORAGE-AND-STATS-SPEC.md
│   └── 04-ENGINEERING-ROADMAP-AND-TESTING.md
├── presets/                            # 内置精选分流预设规则（JSON，含多语言描述）
│   ├── steam-split.json
│   ├── cn-downloaders.json
│   ├── game-launchers-dl.json
│   ├── ms-store-update.json
│   └── app-grouping-rules.json         # 内置多进程归组映射表
├── src/
│   ├── FlowLens.Core/                  # [纯 .NET 8 类库，零 UI / 零 Win32 依赖]
│   │   ├── Models/                     # AppEntity, ConnectionRecord, RoutingRule, TrafficBucket
│   │   ├── Interfaces/                 # IMihomoClient, IClashClientAdapter, IProcessResolver, ITrafficRepository
│   │   ├── Services/
│   │   │   ├── TrafficAggregationEngine.cs   # 增量状态机、代理/直连判定、批量落盘调度
│   │   │   ├── RuleCompilerEngine.cs         # 规则排序、冲突检测、策略组校验、Mihomo 语法编译
│   │   │   ├── AppGroupingEngine.cs          # 多进程归组与根域名提取器
│   │   │   └── PresetManagerService.cs       # 预设包加载、变量替换({DEFAULT_PROXY})与启用管理
│   │   └── Diagnostics/
│   │       └── ErrorCodes.cs                 # 统一错误码定义 (FL-xxxx)
│   │
│   ├── FlowLens.Infrastructure/        # [系统集成、IPC 通信、SQLite、Win32]
│   │   ├── Transport/
│   │   │   ├── NamedPipeHttpFactory.cs       # SocketsHttpHandler + NamedPipeClientStream
│   │   │   ├── NamedPipeWebSocketClient.cs   # RFC 6455 Upgrade + WebSocket.CreateFromStream
│   │   │   └── MihomoApiClient.cs            # 完整 REST/WS 封装 + SourceGen JSON 上下文
│   │   ├── Adapters/
│   │   │   ├── ClashDiscoveryService.cs      # 自动发现协调器
│   │   │   ├── ClashVergeRevAdapter.cs       # Clash Verge Rev 2.x (含 2.6.0) 深度适配器
│   │   │   ├── GenericMihomoAdapter.cs       # 通用 Mihomo HTTP/Pipe 兜底适配器
│   │   │   ├── ClashSharpAdapter.cs          # [v1.1 预留] Clash# 原生/MCP 适配器
│   │   │   └── YamlSafeMerger.cs             # UTF-8 无 BOM 托管区块注入、语法校验与原子回滚
│   │   ├── Windows/
│   │   │   ├── TcpTableProcessResolver.cs    # iphlpapi GetExtendedTcpTable 端口反查 PID/路径
│   │   │   ├── InstalledAppsScanner.cs       # Win32 注册表 + 开始菜单 + UWP PackageManager
│   │   │   ├── ShellIconExtractor.cs         # SHIL_EXTRALARGE/JUMBO 高清图标提取与 PNG 磁盘缓存
│   │   │   ├── SystemProxyController.cs      # WinINET 注册表与 InternetSetOption 刷新
│   │   │   └── StartupManager.cs             # 开机自启动管理
│   │   ├── Persistence/
│   │   │   ├── SqliteConnectionFactory.cs    # WAL + Pragma + 自动迁移
│   │   │   ├── Migrations/V001_InitialSchema.sql
│   │   │   ├── TrafficRepository.cs          # 批量 UPSERT + 聚合查询 + 自动归档卷起
│   │   │   └── RuleRepository.cs
│   │   └── Security/
│   │       ├── SecretProtector.cs            # Windows DPAPI 加密本地凭证
│   │       └── LogSanitizer.cs               # 日志自动脱敏拦截器
│   │
│   └── FlowLens.App/                   # [WinUI 3 现代原生桌面端]
│       ├── App.xaml / App.xaml.cs            # DI 容器、单实例互斥锁、全局异常捕获
│       ├── MainWindow.xaml                   # Mica 材质、自定义标题栏、NavigationView 壳层
│       ├── Views/
│       │   ├── DashboardPage.xaml
│       │   ├── AppsAndRulesPage.xaml
│       │   ├── AnalyticsPage.xaml
│       │   ├── PresetsAndRulesPage.xaml
│       │   ├── LiveConnectionsPage.xaml
│       │   └── SettingsPage.xaml
│       ├── Controls/
│       │   ├── TrafficSparklineChart.xaml    # 轻量自绘实时双轨波形图
│       │   ├── StackedTrafficBarChart.xaml   # 轻量堆叠流量柱状图
│       │   └── SubRequestDrawer.xaml         # 应用内子请求钻取控制抽屉
│       ├── ViewModels/                       # 对应各页面 ObservableObject ViewModels
│       ├── Services/
│       │   ├── TrayIconService.cs            # H.NotifyIcon 托盘管理与窗口内存释放
│       │   └── LocalizationService.cs        # .resw 多语言热切换服务
│       └── Strings/
│           ├── zh-CN/Resources.resw
│           ├── zh-TW/Resources.resw
│           └── en-US/Resources.resw
│
├── tests/
│   ├── FlowLens.Core.Tests/            # 流量增量算法、规则编译与冲突检测全覆盖单测
│   └── FlowLens.Infrastructure.Tests/  # Merge.yaml 注入/回滚、SQLite 聚合与归档集成测试
├── FlowLens.sln
├── LICENSE                             # 推荐 MIT（或 AGPL-3.0）
└── README.md                           # 中英双语精美介绍、截图/GIF、安装与贡献指南
```

---

## 2. 开发环境与核心 NuGet 依赖清单

### 2.1 目标框架与工具链
- **当前本机环境**：Windows 11 Build `26300` + `.NET 8.0.428 SDK` + `Git 2.56.1`。
- **目标框架**：
  - `FlowLens.Core`：`net8.0`（纯跨框架类库，随时可无缝升 `net10.0`）
  - `FlowLens.Infrastructure`：`net8.0-windows10.0.22621.0`
  - `FlowLens.App`：`net8.0-windows10.0.22621.0`（`SupportedOSPlatformVersion = 10.0.19041.0`，同时兼容 Win10 2004+ 与 Win11 全系列）
- **发布形态**：支持 **非打包绿色便携版（Unpackaged, Framework-Dependent 仅 ~15–25 MB）** 与 **自包含安装版 / MSIX** 双发布包，满足 GitHub 用户不同偏好。

### 2.2 精确 NuGet 包选型

| 包名 | 所在项目 | 作用说明 |
| :--- | :--- | :--- |
| `Microsoft.WindowsAppSDK` (`1.6.*`) | `FlowLens.App` | WinUI 3 官方核心框架与 Fluent 2 控件 |
| `Microsoft.Windows.SDK.BuildTools` | `FlowLens.App` | WinRT / WinUI XAML 编译工具链 |
| `CommunityToolkit.Mvvm` | `Core`, `App` | 零反射 SourceGen MVVM (`[ObservableProperty]`, `[RelayCommand]`) |
| `CommunityToolkit.WinUI.Controls.SettingsControls` | `FlowLens.App` | 微软官方风格 `SettingsCard` / `SettingsExpander` 控件 |
| `CommunityToolkit.WinUI.Controls.Segmented` | `FlowLens.App` | 微软新款分段控制器（用于 规则/全局/直连 与 时间范围切换） |
| `H.NotifyIcon.WinUI` | `FlowLens.App` | WinUI 3 稳定系统托盘图标与原生上下文菜单 |
| `Microsoft.Extensions.DependencyInjection` & `Hosting` | `App`, `Infra` | 依赖注入容器与后台托管服务生命周期管理 |
| `Microsoft.Data.Sqlite` + `Dapper` | `Infrastructure` | 极致轻量的原生 SQLite 驱动与零重型 ORM 映射 |
| `YamlDotNet` | `Infrastructure` | 规范的 YAML 解析、校验与序列化 |
| `Serilog` + `Serilog.Sinks.File` | `App`, `Infra` | 结构化滚动日志（内置脱敏过滤器，单文件上限 5MB 保留 3 份） |
| `xunit` + `FluentAssertions` + `NSubstitute` | `Tests` | 单元测试、可读性断言与接口 Mock |

> **刻意不引入的重型依赖**：不引入 Entity Framework Core（内存与启动开销偏高）、不引入 WebView2 图表库、不引入无必要的第三方大型 UI 皮肤包——一切向微软原生、极速启动与极低内存看齐。

---

## 3. 错误处理、容错与安全隐私红线

### 3.1 必须严格遵守的 5 条安全与隐私红线
1. **100% 本地离线运行**：软件除用户主动点击“检查更新”（调用 GitHub Releases API，且默认可关闭）外，**绝不向外网上传任何进程列表、域名统计、配置或节点信息**。
2. **绝不触碰或存储节点敏感凭证**：不读取、不记录、不展示用户订阅链接（URL）、节点服务器 IP/密码；即使手动配置了 HTTP API Secret，落盘前也必须通过 Windows **DPAPI (`ProtectedData.Protect`, `DataProtectionScope.CurrentUser`)** 加密。
3. **日志强制脱敏（`LogSanitizer`）**：写入日志前自动正则擦除 `Authorization: Bearer ...`、`secret:`、`http(s)://...token=...` 及订阅 URL。
4. **绝不静默破坏用户原配置**：对任何 Clash 配置文件的写入必须遵循 **“先备份 → 托管区块注入 → 语法校验 → 原子替换 → 内核重载失败自动回滚”** 五步闭环。
5. **最小权限原则**：v1.0 全程以**普通用户权限**运行，不索要 UAC 管理员弹窗（访问用户级 Named Pipe、读取普通进程路径、写 `%APPDATA%` 均无需管理员权限）。

### 3.2 统一错误码与自愈策略表

| 错误码 | 场景 | 自动处理 / 用户提示策略 |
| :--- | :--- | :--- |
| `FL-1001` | 未检测到任何运行中的 Clash 客户端 | 顶部胶囊变灰提示“未检测到 Clash”，后台每 5 秒低开销静默重探；提供“手动连接”入口 |
| `FL-1002` | Named Pipe 权限不足或连接中断 | 自动尝试降级到 HTTP API；WebSocket 断连采用指数退避重连（`1s → 2s → 5s → 10s`，休眠唤醒 `PowerModeChanged` 立即触发重连） |
| `FL-2001` | `Merge.yaml` 存在用户手动改坏的语法错误 | 拒绝写入并保持原文件不动，弹窗明确指出报错行号，提供“打开原文件排查”按钮 |
| `FL-2002` | `PUT /configs?force=true` 被 Mihomo 内核拒绝（400） | **自动从本次备份恢复 `Merge.yaml`**，弹窗展示内核返回的精确原因，确保当前不断网 |
| `FL-2003` | 规则引用的 Clash 策略组在当前订阅中不存在 | 规则页高亮橙色警告，提供一键重新映射至当前主策略组 |
| `FL-3001` | 系统代理开启但 Clash 未开启 TUN 模式 | 正常工作（可统计与分流走系统代理的软件），仅在仪表盘展示可关闭的温和提示条说明 TUN 作用 |
| `FL-4001` | 代理守卫冲突（Clash Verge 开启 `enable_proxy_guard`） | 在 `FlowLens` 尝试关闭系统代理时弹窗提醒用户 Clash Verge 代理守卫正处于开启状态 |
| `FL-5001` | SQLite 写入锁定或损坏 | 自动重试 3 次（间隔 200ms）；极端损坏时备份旧库为 `.corrupt` 并重建新库保障应用可启动 |

---

## 4. 分阶段研发排期与交付里程碑（预计 7–9 周达成 v1.0 开源发布）

> 面向零基础产品主导 + AI 协同开发节奏设计：每一阶段都产出**立即可在本机真实运行的成果**，杜绝“闷头写两个月跑不起来”。

### Phase 0：脚手架与基础设施（第 1 周）
- **任务**：初始化 Git 仓库、创建 `FlowLens.sln` 与 3 个项目 + 2 个测试项目、配置 GitHub Actions CI、搭建 DI 容器、Serilog 脱敏日志与 SQLite 建表迁移。
- **验收标准**：`dotnet build` 与 `dotnet test` 在本机与 GitHub Actions 全绿通过；空白 WinUI 3 Mica 窗口带中文标题栏可正常启动。

### Phase 1：Clash Verge 2.6 通信与流量采集闭环（第 2–3 周）
- **任务**：
  - 实现 `ClashVergeRevAdapter` 动态 Named Pipe 探测 + `NamedPipeHttpFactory` + `NamedPipeWebSocketClient`；
  - 实现 `TcpTableProcessResolver`（`GetExtendedTcpTable` 双保险进程反查）+ `TrafficAggregationEngine` 增量状态机 + SQLite 批量落盘；
  - 实现系统代理开关与 `Rule/Global/Direct` 模式切换。
- **验收标准**：本机无需改动 Clash Verge 2.6.0 任何设置，启动即可秒连 Mihomo v1.19.35，持续跑 1 小时校验 SQLite 统计数值与 Mihomo `downloadTotal/uploadTotal` 误差 < 2%，且单测覆盖率核心算法 ≥ 90%。

### Phase 2：WinUI 3 现代界面 + 应用图标 + 流量看板（第 4–5 周）
- **任务**：
  - 完成 `ShellIconExtractor` 高清图标提取与磁盘缓存 + `InstalledAppsScanner` + `AppGroupingEngine`；
  - 实现 **仪表盘页**（实时双轨曲线图 + Top 5 卡片）、**流量统计中心页**（多时间范围 + 按应用/域名/节点排行 + CSV/JSON 导出）、**实时连接监视页**。
- **验收标准**：所有软件显示清晰无锯齿图标，Steam/Chrome 等多进程软件自动归组；切深浅色主题与 Mica 材质完全正常；最小化隐藏后内存稳定回落。

### Phase 3：可视化分流引擎、应用内子请求控制与预设中心（第 6–7 周）
- **任务**：
  - 实现 `RuleCompilerEngine`（优先级分层 + 策略组校验 + 冲突检测）；
  - 实现 `YamlSafeMerger`（UTF-8 无 BOM 托管区块注入 + 自动滚动备份 + 一键回滚）+ `PUT /configs?force=true` 热重载 + `DELETE /connections/{id}` 精准止损；
  - 完成 **应用与分流页（含子请求钻取抽屉）** 与 **规则与预设中心页**（首批 5 套社区预设 JSON）。
- **验收标准**：真机实测 **Steam 商店走代理 + 游戏下载走直连** 全流程一键点击 3 秒内生效；故意制造非法规则验证自动回滚不断网；用户原 `Merge.yaml` 里的自定义规则 100% 完好无损。

### Phase 4：多语言、低占用精调、全面 QA 与 GitHub v1.0 正式发布（第 8–9 周）
- **任务**：
  - 完善 `zh-CN` / `zh-TW` / `en-US` 三语 `.resw` 与热切换；
  - 完成系统托盘右键菜单、开机自启、关闭释放内存优化与 24 小时稳定性/内存泄漏压测；
  - 配置 GitHub Release 自动打包工作流、撰写高质量中英双语 `README.md`（配动图演示与架构图）、打 `v1.0.0` Tag 公开发布！

### Phase 5（v1.1+）：生态扩展与推进 `ClashSharp` 等项目合作
- **任务**：
  1. 收集首批 GitHub 用户反馈，修复边缘 Bug，发布 `v1.1.0`；
  2. 新增 `ClashSharpAdapter`（支持原生识别 `ClashSharp` 端口/API 与官方 MCP 协议）、`MihomoPartyAdapter`、`ClashNyanpasuAdapter`；
  3. 落地后台异常偷跑流量 Windows Toast 预警（带通知内一键切直连按钮）。

---

## 5. 测试策略与 v1.0 发布前验收清单（QA Checklist）

### 5.1 自动化单元测试必测用例
- **流量引擎**：
  - 存量长连接多帧累计字节正确计算差值（绝不翻倍）；
  - Clash 内核重启导致全局计数归零时不产生负数；
  - `chains` 为 `["DIRECT", "国内直连"]` 正确归为 Direct，`["NodeA", "GroupA"]` 正确归为 Proxy；
  - 跨整点（如 `23:59:59 → 00:00:01`）正确切分小时桶与天桶。
- **规则编译器**：
  - `AppAndTarget` 永远排在 `App` 之前；
  - 同一应用下的重复域名规则自动去重；
  - 目标策略组不存在时拦截并给出准确错误码。
- **YAML 安全合并器**：
  - 保留用户原 `Merge.yaml` 注释、中文策略组名（UTF-8 无 BOM）、其他配置段（`dns`/`profile`）100% 不丢失；
  - 连续写入 10 次托管区块不产生重复标记或多余空行；
  - 备份与一键回滚后文件字节级完全一致（SHA-256 相等）。

### 5.2 真机端到端验收场景（发布前必过）
- [ ] **零配置启动**：本机 Clash Verge Rev 2.6.0（`enable_external_controller: false`）下双击启动 `FlowLens`，3 秒内自动显示绿点已连接。
- [ ] **Steam 混合分流实测**：打开 Steam 商店浏览（确认走代理），启动大型游戏下载（看到 `*.steamcontent.com` 流量飙升 → 点击“该域名直连 + 立即断开旧连接” → 3 秒内确认下载切换为 `DIRECT` 且带宽跑满，商店仍正常打开）。
- [ ] **订阅切换持久化**：在 Clash Verge 中切换/更新订阅配置后，`FlowLens` 托管规则依然自动保留并生效。
- [ ] **异常断网保护**：手动重启 Clash Verge、电脑休眠唤醒 3 次，确认 `FlowLens` 均能自动重连且不崩、不漏记异常负流量。
- [ ] **资源占用验收**：托盘后台静默运行 12 小时后，工作集内存稳定在目标预算内（无线性增长内存泄漏），CPU 均值 < 0.5%。
- [ ] **多语言与主题验收**：热切换 简中/繁中/英文 及 深色/浅色模式，所有页面无截断、无乱码、无白屏闪烁。

---

## 6. 面向未来与 `ClashSharp` 等开源项目合作的衔接策略

为了让你的项目在发展一段时间后，能够极其顺畅地与 `Water-Run/ClashSharp` 或其他优质开源项目建立合作，研发过程中始终贯彻以下 4 条“合作友好”原则：

1. **核心模块可插拔（`FlowLens.Core` 零耦合）**：
   - 将流量增量统计引擎、规则编译器、多进程归组器全部沉淀在纯 C# 类库 `FlowLens.Core` 中；未来合作时，对方可以直接以 NuGet 包或 Git Submodule 方式引用，无需重写。
2. **率先原生适配对方客户端**：
   - 在 v1.1 主动发布 `ClashSharpAdapter`（对接 Clash# 的 Mihomo 接口与 MCP Server `http://127.0.0.1:20000/mcp`），并在 README 中列出“已验证支持 Clash Verge Rev / Clash#”。
3. **建立高质量社区资产**：
   - 将 `presets/` 下的软件分流预设库（Steam / Epic / 战网 / 下载器 / AI 工具等）与 `app-grouping-rules.json` 做成开放、标准化、持续维护的 JSON 数据资产——这是所有代理客户端作者都非常稀缺且乐于复用的宝贵资产。
4. **最佳合作切入时机与方式**：
   - 当 `FlowLens` 拥有 **v1.0+ 完整可用版本、清晰 Demo 动图、干净的文档结构及首批真实用户反馈** 后，以“生态工具作者”身份在对方仓库发起友好交流，提供 3 个由浅入深的合作选项供对方选择：
     - **轻量合作**：互相在 README 推荐，打通一键发现与配置互操作；
     - **中度合作**：共享 `presets/` 规则库与 `FlowLens.Core` 统计/分流核心组件；
     - **深度合作**：共同规划原生集成方案（如作为官方高级分流与流量审计模块合入或并轨发展）。
