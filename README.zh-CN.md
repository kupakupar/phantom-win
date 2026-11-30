<p align="center">
  <img src="plugin/assets/logo.svg" width="96" height="96" alt="PhantomWin Logo" />
</p>

<h1 align="center">PhantomWin</h1>

<p align="center">
  <strong>后台零侵入优先、低延迟 CUA 增强的 Windows 桌面自动化 MCP 服务器与 Antigravity 插件（.NET 10）</strong>
</p>

<p align="center">
  <a href="README.md">English</a> ·
  <a href="docs/architecture/ARCHITECTURE_MAP.md">架构地图</a> ·
  <a href="SECURITY.md">安全模型</a> ·
  <a href="CONTRIBUTING.md">参与贡献</a> ·
  <a href="LICENSE">MIT 协议</a>
</p>

---

## 为什么做 PhantomWin？

传统桌面自动化工具每次点击或输入都会抢占前台焦点、移动用户的物理鼠标，甚至覆盖系统剪贴板。**PhantomWin** 采用“后台零侵入优先 + 进程隔离 + 强安全守卫”的架构：

- **四层分级执行通道**：优先使用纯后台零焦点通道（Tier 1 UIA 语义调用、Tier 2 安全 Win32 消息投递、Tier 3 匿名管道受控 Chromium CDP）；仅在策略显式允许或面对自绘/游戏/快捷键场景时，按需降级至毫秒级焦点租约直投（Tier 4），执行后自动归还前台窗口与光标坐标。
- **Host / Worker 进程隔离**：MCP 宿主进程（`PhantomWin.Host`）独占策略裁决、一次性高危确认令牌、两级熔断器与前景入侵守卫；所有高风险 COM UIA、WGC 抓屏、WinRT OCR 与受控浏览器连接运行在可独立重启的隔离工作进程（`PhantomWin.Worker`）中。
- **低延迟多步 CUA 编排（`run_flow` + SoM + OCR）**：支持 Set-of-Mark（`mode="som"`）带编号视觉框图、并行 WGC + UIA / OCR + UIA 管线、帧号自动衔接、`optional` 瞬态弹窗容错、以及连续直达动作单次焦点租约微批处理，把多页面交互压缩到 1–2 次工具调用。
- **Fail-Closed 安全硬边界**：无条件拦截 UIPI 提权或未知完整性进程、`ES_PASSWORD` / UIA 密码框、跨会话/安全桌面、高危脚本宿主及文件关联（`.bat`/`.ps1`/`.msi`/`.jar`/`.py` 等）与非白名单浏览器站点。

---

## 四层执行架构

| 通道层级 | 实现方式 | 对前台与物理鼠标影响 | 适用场景 |
| --- | --- | --- | --- |
| **Tier 1** | `Tier1-UIA`（专用 MTA COM UIA Pattern） | 零侵入 | WPF、WinForms、WinUI 3、UWP 及标准原生控件 |
| **Tier 2** | `Tier2-Win32Msg`（超时受控 Win32 消息 + 光标探针 + 断链自动补发抬起） | 零侵入 | 原生 Win32（`EDIT`/`BUTTON`）及后台坐标点击/滚轮/拖拽 |
| **Tier 3** | `Tier3-ChromiumCDP`（`--remote-debugging-pipe` + 实时站点白名单） | 启动后零侵入 | Edge / Chrome / Chromium / Brave / Vivaldi / Opera / Arc 受控浏览器 |
| **Tier 4** | `Tier4-DirectFallback`（毫秒级焦点租约 + 零剪贴板 Unicode 投递） | 极短瞬时租约并自动还原 | 自绘 Canvas、DirectX、嵌入式 CEF/Electron、全局快捷键（`PressKey`） |

---

## 9 项公开 MCP 工具

| 工具名 | 类型 | 核心能力 |
| --- | --- | --- |
| `list_windows` | 只读 | 列出当前交互会话中已授权窗口摘要，支持 `includeProfile` 一次性内联框架与权限能力 |
| `inspect_window_profile` | 只读 | 查看目标窗口 DPI、UI 框架（`Wpf`/`WinUi3`/`Uwp`/`Electron`/`Cef`/`WebView2`/`Win32Raw` 等）、可见态与准入动作 |
| `observe` | 只读 | 支持 `tree`（UIA 树）、`image`（WGC 看图）、`som`（带编号 Set-of-Mark）、`ocr`（WinRT OCR + UIA 交叉绑定）、`hybrid`（融合模式） |
| `act` | 写操作 | 执行语义动作（`Invoke`/`SetText`/`Toggle`/`Select`/`Scroll`）或坐标动作（`Click`/`DoubleClick`/`RightClick`/`MiddleClick`/`Hover`/`ScrollWheel`/`Drag`/`PressKey`），可选 `verifyVisualDelta` 与 `returnAfterImage` |
| `run_flow` | 写操作 | 单次调用按序编排 `launch_app` / `find_and_act` / `ocr_click` / `act` / `wait` / `wait_ms` / `observe` / `switch_window`，自动衔接帧号并合并焦点租约 |
| `launch_app` | 写操作 | 拉起桌面应用（别名、`.exe`、`.lnk`、`.url`）并等待返回 `windowRef`，自动阻断高危脚本与解释器 |
| `launch_managed` | 写操作 | 拉起、查询或关闭带站点白名单的受控 Chromium 实例（默认匿名双工管道） |
| `wait_for` | 只读 | 轮询等待 `ElementExists`、`ElementGone`、`PropertyEquals`、`TextContains` 或 `WindowClosed` |
| `operation_status` | 只读 | 查询操作账本状态、确认结果与延迟守卫入侵事件 |

---

## 环境要求与快速上手

- **系统**：Windows 10 / Windows 11（x64，Build 19041+，已在 Windows 11 26100 完整验证）
- **开发工具**：[.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)（版本锁定于 `global.json`）

```powershell
git clone https://github.com/kupakupar/phantom-win.git
cd phantom-win

# 1. 运行零警告 Release 编译 + 15 项架构防回归测试 + V4 核心门禁
.\scripts\gate.ps1 -Milestone V4

# 2. 运行全部非交互桌面测试套件（Unit + Win32Msg + Capture + Chromium + 全量 E2E）
.\scripts\gate.ps1 -Milestone All

# 3. 打包并一键安装为本机 Antigravity 插件
.\scripts\publish-plugin.ps1 -Install
```

若在其他 MCP 客户端（支持 Stdio 协议）中使用，将 `mcpServers` 指向打包后的 `dist\plugin\phantom-win\bin\PhantomWin.Host.exe` 即可。

---

## 安全与架构防回归门禁

- **不可信数据隔离**：所有从第三方窗口读到的标题、控件名称、OCR 文本均严格视为不可信数据。
- **15 项机器可执行架构门禁（`ArchitectureTests`）**：每次运行门禁都会在 200ms 内自动校验工程无环 DAG、Host/Worker 依赖隔离、全仓唯一 IPC `JsonSerializerContext`、`BrowserCatalog`/`ExecutionTiers`/`SecurityPrimitives` 单一权威源、单文件行数天花板，以及 9 项公开 MCP 工具的名称、属性与有序参数快照。
- **危险 API 编译期封禁**：借助 `BannedSymbols.txt` 与 `BannedApiAnalyzers`，在后台零侵入模块编译期拦截误用前景抢占或剪贴板破坏 API。

更多安全细节请参阅 [SECURITY.md](SECURITY.md)，完整架构与决策记录请参阅 [docs/architecture/ARCHITECTURE_MAP.md](docs/architecture/ARCHITECTURE_MAP.md) 与 [docs/architecture/ADR.md](docs/architecture/ADR.md)。

---

## 开源协议

本项目基于 [MIT License](LICENSE) 开源。
