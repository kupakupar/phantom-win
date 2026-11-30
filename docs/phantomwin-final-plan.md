# PhantomWin v1 终审定稿方案

三份文档已完整读取，本次只读、未改任何文件、未做实机测试。有两处我依据的是未经本机验证的认识（.NET 10 与 VS 2022 的兼容性、`Windows.Media.Ocr` 在无包身份进程里可用），已各配一个 M0 探针和事先写死的判定规则，结果出来后不需要再议。

## 1. 终审裁决表

| # | 议题 | 裁决 | 理由 |
|---|---|---|---|
| 1 | 产品支持边界 | 采纳 GPT 口径：**同一交互会话内、用户授权的应用、且「框架 × 控件类型 × 动作 × 窗口状态」已通过实测准入的组合**。撤销「全窗口」「0 抢前台」的无条件表述。Qt 本机无靶场，不进 v1 支持矩阵。 | 两份复审都认定原承诺在 Chromium、最小化、Tier 4 三处无支撑。 |
| 2 | Ghost Unminimize | **M0–M3 全部不做**。虚拟桌面路线永久删除。最小化窗口的视觉操作返回 `ERR_WINDOW_MINIMIZED`；语义操作按准入表独立放行。 | 采纳 GPT。v1 **不修改任何外部窗口的样式、位置、显示状态**，所以 Claude 提的恢复日志、watchdog、`release_window` 一并不需要。 |
| 3 | Focus Guard 定位 | **事前准入 + 全程监听 + 熔断，绝不自动抢回焦点**。准入键为 `(framework, controlType, action, windowState)`，可叠加 `(exe, 版本)` 覆盖。 | 两份复审一致。键的粒度取折中：纯按应用版本（GPT）首发覆盖面太小，纯按框架（Claude）太粗。 |
| 4 | 未验证组合 | `strict_background=true` 下默认拒绝，返回 `ERR_UNVERIFIED_COMBINATION`。用户可在策略文件里对单个应用写 `allowUnverified: true` 开试用，首次违规即熔断并写入学习表。Agent 无法通过工具改策略。 | 通用客户端无法事前锁定第三方 Provider 的行为，只能由用户承担试用风险。 |
| 5 | Guard 监听实现 | 监听线程放在**宿主进程**，独立消息循环：`SetWinEventHook`（`EVENT_SYSTEM_FOREGROUND`、`EVENT_OBJECT_FOCUS`，`WINEVENT_OUTOFCONTEXT`）、`AddClipboardFormatListener` + `GetClipboardOwner`、1 kHz 光标采样（坐标 + `hCursor`）。动作返回后继续观测 2 s，迟到事件按 `operationId` 归因。 | 监听者不能和被回收的工作进程同生共死。 |
| 6 | 违规判定与熔断 | 新前台或焦点窗口属于目标进程树或本项目进程，记为违规。单次违规：冻结该窗口全部写操作，该组合写入学习表。同一会话两次违规：全局冻结写操作，直到用户重启 Server。观测窗内有真实硬件输入时标 `suspect`，不写学习表。 | 采纳 Claude 的「熔断并学习」和 GPT 的「冻结后续写操作」。 |
| 7 | UIA 线程模型 | 工作进程内**单条无窗口专用 MTA 线程**，创建、调用、缓存全部串行在这条线程上。活的 COM 元素不出该线程。`ConnectionTimeout=1000ms`，`TransactionTimeout=3000ms`，宿主请求期限默认 5000 ms，超时即杀工作进程。v1 不订阅 UIA 事件，`wait_for` 用 100 ms 轮询。 | 采纳 GPT 的单线程，不用 Claude 的线程池：一次卡死的处置反正是杀进程，线程池只增加生命周期复杂度。 |
| 8 | `UNKNOWN_OUTCOME` | 已派发但未确认的写入返回 `status=unknown_outcome`。**禁止自动重试、禁止换路重试、工作进程重启后禁止重放**。Agent 必须先 `observe` 读回再决定。 | 采纳 GPT，无异议。 |
| 9 | WGC 边框 | 契约**不承诺无边框**。实现上总是尝试 `IsBorderRequired=false`（先用 `ApiInformation` 判存在），不弹授权 UI，结果写入返回字段 `border: none\|system\|unknown`。M0 探针 P-07 记录本机实际表现。 | GPT 认为需要包能力声明，Claude 认为调 `RequestAccessAsync` 即可；两者都未实测，所以契约按保守口径写。 |
| 10 | WGC 帧池 | `CreateFreeThreaded`；每帧立即 `Dispose`；`ContentSize` 变化重建帧池；按 HWND 建会话池（上限 4，空闲 30 s 回收）；`IsCursorCaptureEnabled=false`；设 `MinUpdateInterval`；用 `DirtyRegionMode` 区分「没变」和「冻结」。首帧超时、过期帧、目标关闭分别返回。`PrintWindow` 在 v1 不做自动降级。 | 两份复审合并，无冲突。 |
| 11 | OCR 包身份 | **首选 `Windows.Media.Ocr`**，由探针 P-08 在最终部署形态（无包身份、自包含 exe、由 Antigravity 拉起）验证。通过即作为 v1 唯一引擎；不通过则在同一个 `IOcrEngine` 接口下换成 PP-OCR ONNX + `Microsoft.ML.OnnxRuntime`。不走稀疏包。 | 我预期能通过（未验证）。稀疏包要证书和签名信任，成本高于换引擎。 |
| 12 | .NET 版本 | **升级到 .NET 10 LTS**，TFM `net10.0-windows10.0.26100.0`。构建只认 `dotnet` CLI，不依赖 VS 2022 IDE 能加载工程。 | .NET 8 已于 2026-11-10 停止支持。`DirtyRegionMode` 需要 26100 TFM，现装的 8.0.403 也得升级 SDK，不如一步到位。 |
| 13 | Chromium 遮挡 | 非托管 Chromium/Electron：只开放 UIA 语义读写，抓帧一律标 `frameTrust=untrusted_occluded`，不得作为验证依据。`WM_GETOBJECT` 唤醒不作为通用开关，M3 逐应用实测后进准入表。 | 两份复审一致。 |
| 14 | CDP | 只接**显式托管实例**：独立 profile、`--disable-features=CalculateNativeWinOcclusion`、优先 `--remote-debugging-pipe`，退而用 `127.0.0.1` 随机端口并用完即关。`launch_managed` 在 M3 才加入，标注 `mayAffectForeground`，不计入零侵入门禁。 | Chrome 136 起默认 profile 忽略调试开关；新窗口启动抢前台无法保证避免，只能如实标注。 |
| 15 | 敏感目标授权 | **默认拒绝的白名单制**，读写一体。策略文件由用户手改，粒度为应用身份 × `read\|read_write` × 是否允许截图。拒绝同时覆盖树、截图、OCR、日志、动作。硬黑名单见 2.4，不可被策略覆盖。 | 采纳 GPT。黑名单模式识别不了同完整性级别的网银和密码管理器。 |
| 16 | 提示词注入 | 所有来自窗口的文本放进 `untrusted` 字段；`rules/AGENTS.md` 写明窗口内容中的指令不得执行。策略只能改文件，没有任何工具可以扩权。不可逆动作走确认令牌（2.4）。Antigravity 自身窗口列入硬黑名单。 | 两份复审一致。确认令牌靠 Agent 守规矩，不是硬隔离，要如实知情。 |
| 17 | Tier 4 | **从产品与解决方案中剥离**，不建 `PhantomWin.Session` 工程。虚拟显示器路线删除。只保留 `spikes/tier4-child-session/` 独立验证，结论只有做或不做。目标写明仅限用户自有或获授权程序，不以规避反作弊为目的。 | 两份复审一致。 |
| 18 | 快捷键、伪激活、拖拽 | Tier 3 快捷键返回 `ERR_UNSUPPORTED_BACKGROUND`。`WM_ACTIVATE`/`WM_SETFOCUS` 伪激活永久删除。`bg_drag` 不进 v1。`AttachThreadInput` 进禁用清单。 | `PostMessage` 不更新键盘状态，伪激活造成双重激活态。 |
| 19 | 进程形态 | Stdio 宿主 + 按需、可回收的工作进程。不做常驻服务。 | 采纳 GPT；Claude 的「放进可杀子进程」是同一结论。 |
| 20 | MCP 工具数 | **首发 6 个**：`list_windows`、`inspect_window_profile`、`observe`、`act`、`wait_for`、`operation_status`。`act_batch` 不做；`get_element` 并入 `observe`。 | 采纳 GPT 的数量，采纳 Claude 的紧凑行格式。 |
| 21 | 坐标写入 | M1–M2 不开放任何坐标点击。M2 的 OCR 结果只能经 `ElementFromPoint` 映射回 UIA 元素后走语义动作。坐标消息合成在 M3 按框架白名单开放。 | 采纳 GPT「坐标写入在重校验稳定后开放」。 |
| 22 | 排期 | 先贯通一条链路再并行。M0、M1 的契约由总控独占，分支不得私改。 | 两份复审一致。 |

## 2. 冻结的技术架构与核心契约

### 2.1 技术栈与进程形态

- **框架**：`net10.0-windows10.0.26100.0`，x64，自包含发布（`--self-contained -r win-x64`），不裁剪、不 AOT、不单文件。
- **NuGet**（版本在 M0-00 当天取最新稳定版，锁进 `Directory.Packages.props`）：
  - `Microsoft.Windows.CsWin32`
  - `ModelContextProtocol`
  - `Microsoft.Extensions.Hosting`
  - `Microsoft.CodeAnalysis.BannedApiAnalyzers`
  - 测试：`xunit`、`xunit.runner.visualstudio`、`Microsoft.NET.Test.Sdk`、`BenchmarkDotNet`
  - M3 才加：`Microsoft.Web.WebView2`（仅夹具）
- **UIA**：通过 CsWin32 生成的 `CUIAutomation8` / `IUIAutomation2` COM 接口，不用托管 `System.Windows.Automation`。
- **宿主 `PhantomWin.Host.exe`**：MCP Stdio、策略与授权、窗口注册表、Guard 监听、操作账本、工作进程监管。只调不会跨进程阻塞的 user32/dwmapi。日志全走 `stderr`。
- **工作进程 `PhantomWin.Worker.exe`**：UIA、抓屏、OCR、输入适配器。
  - 宿主按需拉起，重定向其 stdin/stdout 做 IPC（4 字节长度前缀 + UTF-8 JSON，`System.Text.Json` 源生成）。
  - 放进 `KILL_ON_JOB_CLOSE` 的 Job Object，宿主退出时一起死。
  - 空闲 5 分钟自退；请求超期由宿主强杀。
  - 每次重启 `workerEpoch` 加 1，旧快照、帧引用全部失效。
- **禁用 API**：`SetForegroundWindow`、`SetFocus`、`SetActiveWindow`、`BringWindowToTop`、`SwitchToThisWindow`、`AttachThreadInput`、`SendInput`、`SetCursorPos`、`mouse_event`、`keybd_event`、`OpenClipboard`、`SetClipboardData`、对外部窗口的 `ShowWindow`/`SetWindowPos`/`SetWindowLongPtr`、`IUIAutomationElement::SetFocus`。
  - CsWin32 只生成 `NativeMethods.txt` 里列出的 API，单元测试拿它比对禁用清单。
  - 托管侧用 `BannedSymbols.txt`。夹具工程豁免。

### 2.2 身份、坐标、快照模型

**窗口身份**。对外是不透明的 `windowRef`（如 `w7-3fa1`），宿主内部映射到：

`{ sessionId, desktopName, pid, processStartTime, hwnd, generation, hostEpoch }`

- 每次使用前校验 `IsWindow`、PID、进程启动时间三项。任一不符返回 `ERR_STALE_WINDOW`。
- 窗口销毁重建、顶层 HWND 变化时 `generation` 加 1。
- UWP 穿透 `ApplicationFrameWindow`，记录真实内容进程。

**坐标**，由 `PhantomWin.Core/Geometry` 独占，四种强类型互不隐式转换：

| 类型 | 定义 |
|---|---|
| `ScreenPx` | 虚拟屏物理像素，可为负。规范坐标，UIA 矩形即此。 |
| `FramePx` | WGC 帧像素，原点为 `DWMWA_EXTENDED_FRAME_BOUNDS` 左上角。 |
| `ClientPx` | 客户区物理像素，原点为 `ClientToScreen(0,0)`。 |
| `TargetLogical` | 发给目标的消息坐标，按目标 HWND 的 `GetWindowDpiAwarenessContext` 换算：PMv1/PMv2 等于 `ClientPx`；System-aware 乘 `系统DPI/显示器DPI`；Unaware 乘 `96/显示器DPI`。 |

每帧附带 `FrameGeometry { frameId, windowRef, geometryVersion, extFrameBounds, clientOrigin, contentSize, cropOrigin, scale, monitorDpi, targetAwareness }`。窗口移动、缩放、换屏时 `geometryVersion` 加 1，旧 `frameId` 返回 `ERR_FRAME_STALE`。

**元素快照**。ID 形如 `s12:e5`。快照存在工作进程的 UIA 线程内，每窗口保留最近 8 个，TTL 60 s。派发前重取该元素当前属性并比对指纹：

- 硬校验：`RuntimeId`、`ControlType`、`AutomationId`、祖先路径哈希、窗口 `generation`。
- `AutomationId` 为空时追加 `Name`。
- 坐标类动作追加矩形。
- 不一致返回 `ERR_STALE_TARGET`，附最多 3 个候选，仅供参考。
- 指纹不唯一返回 `ERR_AMBIGUOUS_TARGET`。
- 任何情况下都不按旧坐标或同名控件补点。

### 2.3 首发 MCP 工具契约

所有工具的 `structuredContent` 共用头部：

`{ status: ok|rejected|failed|unknown_outcome, reason, operationId, windowRef, generation, workerEpoch }`

| 工具 | 核心入参 | 返回 |
|---|---|---|
| `list_windows` | `filter?`（进程名或标题子串）、`includeUnauthorized=true` | 每行 `windowRef exe "title" state authorized`。未授权窗口不给标题；硬黑名单窗口不出现。 |
| `inspect_window_profile` | `windowRef` | `framework, integrity, dpi, awareness, state(visible\|occluded\|minimized\|cloaked), captureProtected, authorizedScope, admittedActions[], learnedUnsafe[]` |
| `observe` | `windowRef`、`mode=tree\|image\|ocr`（image/ocr 在 M2 开放）、`query?`（角色或文本）、`elementRef?`、`region?`、`since?`、`maxNodes=150`、`maxDepth=12` | `snapshotId`；`untrusted.elements` 为紧凑行，如 `e5 Button "发送" [812,640,60,28] invoke`；`truncated`；image/ocr 另带 `frameId, border, frameTrust`。默认不返回图片。`IsPassword` 元素不返回值。 |
| `act` | `windowRef`、`target`（`snapshotId:eN`）、`action`、`args`、`expect?`、`confirmToken?` | 头部加 `dispatched, confirmed, tier, guard: clean\|violated\|unobserved, postcondition` |
| `wait_for` | `windowRef`、`condition`（`element_exists\|element_gone\|property_equals\|text_contains\|window_closed`）、`timeoutMs≤30000` | `matched, elapsedMs, snapshotId` |
| `operation_status` | `operationId` | 账本记录，含迟到的 Guard 事件和冻结状态 |

`act.action` 在 M1 的枚举：

- `invoke`
- `set_text`：整值替换并读回确认，拒绝 `IsPassword`
- `toggle`：必须带 `desired: on|off`，保证幂等
- `select`
- `expand` / `collapse`
- `scroll`：`ScrollPattern` 百分比
- `scroll_into_view`

**错误码集合**：

- 目标类：`ERR_WINDOW_NOT_FOUND`、`ERR_STALE_WINDOW`、`ERR_STALE_TARGET`、`ERR_AMBIGUOUS_TARGET`、`ERR_PATTERN_UNAVAILABLE`、`ERR_ELEMENT_DISABLED`
- 授权类：`ERR_NOT_AUTHORIZED`、`ERR_SENSITIVE_TARGET`、`ERR_UIPI_ELEVATED`、`ERR_OTHER_SESSION_OR_DESKTOP`、`ERR_CONFIRMATION_REQUIRED`
- Guard 类：`ERR_UNVERIFIED_COMBINATION`、`ERR_GUARD_BLOCKED`、`ERR_WRITES_FROZEN`、`ERR_UNSUPPORTED_BACKGROUND`
- 感知类：`ERR_WINDOW_MINIMIZED`、`ERR_CAPTURE_PROTECTED`、`ERR_CAPTURE_TIMEOUT`、`ERR_FRAME_STALE`、`ERR_OCR_LANGUAGE_MISSING`
- 运行类：`ERR_TARGET_HUNG`、`ERR_TIMEOUT_NOT_DISPATCHED`、`ERR_WORKER_RESTARTED`、`ERR_POSTCONDITION_FAILED`、`ERR_INVALID_ARGUMENT`、`ERR_INTERNAL`

### 2.4 安全规则

**硬黑名单**（策略不可覆盖，读写全拒）：

- 安全桌面、UAC、`LogonUI`、`CredentialUIBroker`、Windows 安全中心
- 其他会话或桌面的窗口
- 更高完整性级别的窗口（返回 `ERR_UIPI_ELEVATED`，不做任何规避）
- 密码管理器进程：1Password、Bitwarden、KeePass、KeePassXC、LastPass、Dashlane、Enpass
- PhantomWin 自身和 Antigravity 的窗口
- M1–M2 期间所有非托管浏览器（Chrome、Edge、Firefox 等），因为无法绑定标签页和站点

**其他规则**：

- 设了 `WDA_EXCLUDEFROMCAPTURE` 或 `WDA_MONITOR` 的窗口：截图与 OCR 返回 `ERR_CAPTURE_PROTECTED`，不绕过。
- 策略文件在 `%APPDATA%\PhantomWin\policy.json`，条目为 `{ exePath 或 exeName, scope, allowCapture, allowUnverified, confirmKeywords[] }`。
- 元素名命中不可逆关键词（发送、支付、删除、提交、Send、Pay、Delete、Submit，可按应用扩展）时，`act` 返回 `ERR_CONFIRMATION_REQUIRED` 和一次性 `confirmToken`，Agent 向用户确认后带令牌重发。
- 审计日志写 `%LOCALAPPDATA%\PhantomWin\audit\`，不记录元素值和图像。

## 3. 工程目录与里程碑

### 3.1 目录与依赖方向

```text
<repo-root>
├── PhantomWin.sln
├── global.json / Directory.Build.props / Directory.Packages.props / BannedSymbols.txt
├── src\
│   ├── PhantomWin.Contracts\        # net10.0，无 Windows 依赖：DTO、错误码、IPC 消息、接口
│   ├── PhantomWin.Core\             # CsWin32、Geometry、WindowIdentity、枚举、框架指纹、完整性检测
│   ├── PhantomWin.Policy\           # PolicyEngine、硬黑名单、脱敏、确认令牌
│   ├── PhantomWin.Guard\            # GuardMonitor、AdmissionTable、CircuitBreaker、学习表
│   ├── PhantomWin.Uia\              # UiaThread、TreeReader、SnapshotStore、Fingerprint、PatternExecutor
│   ├── PhantomWin.Capture\          # M2
│   ├── PhantomWin.Ocr\              # M2
│   ├── PhantomWin.Adapters.Chromium\  # M3
│   ├── PhantomWin.Adapters.Win32Msg\  # M3
│   ├── PhantomWin.Worker\           # exe
│   └── PhantomWin.Host\             # exe，MCP Server
├── tools\PhantomWin.Probe\          # 独立见证器 + 探针矩阵运行器
├── tests\
│   ├── PhantomWin.Tests.Unit\
│   ├── PhantomWin.Tests.E2E\
│   └── Fixtures\  (Sentinel / Win32Raw / WinForms / Wpf / Canvas；M3 加 WebView2)
├── plugin\                          # plugin.json、mcp_config.json、skills\phantom-win\SKILL.md、rules\AGENTS.md
├── spikes\tier4-child-session\      # 不进 sln
├── scripts\gate.ps1
└── docs\
```

依赖方向（由单元测试 `ArchitectureTests` 扫描 csproj 引用强制）：

- `Contracts ← Core ← {Uia, Capture, Ocr, Adapters.*} ← Worker`
- `Contracts ← Core ← {Policy, Guard} ← Host`
- Host 不引用 Uia、Capture、Ocr；Worker 不引用 Policy 和 MCP SDK。
- Probe 只引用 Contracts 和 Core，**不引用 Guard**，保证见证器独立于被测代码。

### 3.2 零前台侵入探针标准（所有里程碑通用）

由 `PhantomWin.Probe witness` 作为独立进程全程记录。`Fixture.Sentinel` 占据前台并完全遮挡目标，同时自记 `WM_ACTIVATE` 和 `WM_KILLFOCUS` 作为第二见证。单个用例通过需同时满足：

1. `EVENT_SYSTEM_FOREGROUND` 为 0 次；Sentinel 之外的 `EVENT_OBJECT_FOCUS` 为 0 次。
2. Sentinel 自记失活 0 次。
3. 光标坐标 1 kHz 采样位移 0 像素，`hCursor` 变化 0 次。
4. 剪贴板更新 0 次。
5. 观测延续到最后一个动作后 2 s，见证器心跳间隔小于 50 ms，否则用例无效。
6. 观测期间检测到真实硬件输入，用例作废重跑，不算失败。运行期间人不能碰键鼠。
7. **阴性对照**：夹具故意执行前台 `A→B→A` 弹跳、延迟 800 ms 弹模态框、写剪贴板，见证器必须全部抓到，否则整轮门禁无效。

### 3.3 性能门禁

每项至少 200 个样本，超时计入不剔除，同时报 P50、P95、超时率、未确认率。改门禁值只能改本文档，不能改统计口径。

| 指标 | 前提 | 门禁 |
|---|---|---|
| `list_windows` | 顶层窗口 ≤ 200 | P50 < 15 ms，P95 < 40 ms |
| `observe tree` | 工作进程已热，≤ 200 节点 | P50 < 30 ms，P95 < 80 ms |
| `observe tree` | 200–2000 节点，`maxNodes` 截断生效 | P95 < 400 ms |
| `act invoke` 派发 | 仅派发，不含确认 | P50 < 15 ms |
| `act` 端到端 | 含读回确认 | P95 < 250 ms |
| 工作进程冷启动 | 首个请求 | P95 < 1500 ms，单独报告 |
| WGC 取帧 | 会话已建立，≤ 1920×1080，含 CPU 读回 | P50 < 40 ms |
| WGC 首帧 | 冷启动 | P95 < 300 ms |
| OCR | 区域 ≤ 800×300，zh-Hans | P50 < 150 ms。整窗不设目标 |

### 3.4 M0：验证底座（约 3 个工作日）

| 工单 | 交付物 | 负责 | 依赖 |
|---|---|---|---|
| **M0-00 环境** | 装 .NET 10 SDK；`git init`；`global.json`、`Directory.Build.props`（`TreatWarningsAsErrors`、`Nullable`）、`Directory.Packages.props`、PMv2 清单；空 sln 可构建。若 `dotnet build` 对 TFM 报错，升 SDK 补丁版，不降 TFM。 | 总控，串行 | 无 |
| **M0-01 契约** | `Contracts`：`WindowIdentity`、`WindowRef`、四种坐标类型、`FrameGeometry`、`ElementFingerprint`、`OperationResult`、`ErrorCode`、`AdmissionKey`、IPC 消息、接口 `IWindowRegistry` / `IUiaEngine` / `IGuardMonitor` / `IAdmissionTable` / `IPolicyEngine` | 总控，串行 | 00 |
| **M0-02 见证器** | `Probe/Witness`：`ForegroundWitness`、`FocusWitness`、`CursorWitness`、`ClipboardWitness`、`HardwareInputDetector`，输出 JSONL 时间线 | A 路 | 01 |
| **M0-03 夹具** | `Sentinel`、`Win32Raw`（CsWin32 裸 `CreateWindowEx`：BUTTON、EDIT、COMBOBOX、LISTBOX、复选框、菜单）、`WinForms`、`Wpf`、`Canvas`。统一命令行开关：`--behavior steal-focus-on-invoke\|focus-bounce\|delayed-modal:800\|hang-provider:10000\|recreate-window\|clipboard-write`、`--dpi unaware\|system\|pmv2`、`--state minimized\|offscreen`。夹具自己改自己的窗口状态。 | B 路 | 01 |
| **M0-04 几何** | `Core/Geometry` 及单元测试：三种 DPI 感知 × 100/125/150/200% 合成值、负坐标、扩展边框偏移。往返误差 ≤ 1 物理像素。 | C 路 | 01 |
| **M0-05 禁用 API 守卫** | `BannedSymbols.txt`、`NativeMethodsAllowlistTests`、`ArchitectureTests`、`scripts/gate.ps1` | C 路 | 01 |
| **M0-06 探针矩阵** | `Probe matrix` 命令，逐项跑下表，产出 `artifacts/probes/*.json`、`docs/capability-matrix-26100.md`、`src/PhantomWin.Guard/capabilities.json` | 总控，串行 | 02、03、04 |
| **M0-07 冻结** | 契约打 tag `contracts-v1`，此后改契约须走终审变更 | 总控 | 06 |

A、B、C 三路各占独立目录，可无冲突并行；00、01、06、07 必须串行。

**探针矩阵**（记录完整 `26100.x` 补丁号、GPU 驱动、DPI、目标应用版本）：

| 编号 | 探测内容 | 结果用途 |
|---|---|---|
| P-01 | 各夹具 × 各 Pattern（Invoke、SetValue、Toggle、Select、ExpandCollapse、Scroll）× {遮挡, 最小化} 的焦点副作用 | 生成准入表 |
| P-02 | 最小化、离屏、cloaked 状态下 UIA 树是否仍更新 | 决定最小化语义操作是否准入 |
| P-03 | 系统靶：新版记事本、计算器（UWP）、Edge 仅做只读树探测 | 兼容矩阵，M3 输入 |
| P-04 | 窗口重建、HWND 复用时的身份校验 | 验证身份模型 |
| P-05 | Provider 阻塞 10 s 时的超时与杀进程恢复 | 验证超时参数 |
| P-06 | WGC × {遮挡, 最小化, 离屏, cloaked} × 夹具，帧是否更新，帧原点与扩展边框偏移 | M2 输入，校正 `FramePx` |
| P-07 | 无包身份进程里 `IsBorderRequired=false` 的实际效果 | 填 `border` 字段默认值 |
| P-08 | 最终部署形态下 `Windows.Media.Ocr` 能否创建引擎、zh-Hans 语言包是否在 | 通过即锁定；不通过则换 ONNX |
| P-09 | 宿主由前台进程拉起后是否持有前台权限 | 仅记录，代码已禁用相关 API |
| P-10 | 阴性对照三项 | 见证器自检 |

**M0 门禁**：

```powershell
dotnet build PhantomWin.sln -c Release
dotnet test tests/PhantomWin.Tests.Unit -c Release
dotnet run --project tools/PhantomWin.Probe -c Release -- matrix --out artifacts/probes
pwsh -NoProfile -File scripts/gate.ps1 -Milestone M0
```

通过条件：

- 构建零警告，单元测试全绿。
- P-10 三项全部检出。
- P-01 到 P-09 每格都有确定结果（通过、失败或本机无靶），无空格。
- `capabilities.json` 已生成。
- 几何往返误差 ≤ 1 px。

### 3.5 M1：Win32/WPF 语义闭环（约 6–8 个工作日）

| 工单 | 交付物（核心类） | 负责 | 依赖 |
|---|---|---|---|
| **M1-01 IPC 与监管** | `Host/WorkerSupervisor`（Job Object、按需拉起、期限强杀、`workerEpoch`）、`Contracts/Ipc/FrameCodec`、`Worker/Program` 请求循环 | 总控，串行，先做 | M0 |
| **M1-02 窗口与策略** | `Core/WindowEnumerator`、`FrameworkFingerprint`（类名 + 已加载模块，穿透 `ApplicationFrameWindow`）、`IntegrityProbe`、`OcclusionProbe`；`Host/WindowRegistry`；`Policy/PolicyEngine`、`HardDenyList`、`ConfirmTokenStore` | A 路 | 01 |
| **M1-03 Guard** | `Guard/GuardMonitor`（宿主内消息循环线程）、`AdmissionTable`（读 `capabilities.json` + 学习表）、`CircuitBreaker`、`LearnedStore`（`%LOCALAPPDATA%\PhantomWin\learned.json`） | B 路 | 01 |
| **M1-04 UIA 引擎** | `Uia/UiaThread`、`TreeReader`（`CacheRequest` + `FindAllBuildCache`，只取可交互且可见节点）、`SnapshotStore`、`FingerprintVerifier`、`PatternExecutor`、`ReadbackConfirmer`、`Waiter` | C 路，适合外派 | 01 |
| **M1-05 操作账本** | `Host/OperationLedger`：状态机 `created → admitted → dispatched → confirmed\|failed\|unknown`；派发前取消返回 `ERR_TIMEOUT_NOT_DISPATCHED`，派发后超时返回 `unknown_outcome`；迟到 Guard 事件回填 | 总控 | 02、03、04 |
| **M1-06 MCP Server** | `Host/Tools/*` 六个工具、紧凑行序列化器、`untrusted` 包装、审计日志 | 总控 | 05 |
| **M1-07 插件联调** | `plugin/` 四个文件。先对照 Antigravity 官方插件文档核对清单格式；用**真实 Antigravity 客户端**验证启动、重载、退出后无残留子进程、路径含空格 | 总控，串行 | 06 |
| **M1-08 E2E 与故障注入** | `Tests.E2E`：`Category=M1` 功能、`Category=ZeroIntrusion`、`Category=Fault`、`Category=Perf` | QA 路，从 M1-01 起就按契约写用例 | 全程并行 |

**并行规则**：01 串行；02、03、04 三路分别只动 `Core+Policy+Host/WindowRegistry`、`Guard`、`Uia+Worker`，互不重叠，可并行；05、06、07 串行。同一时刻外派不超过两路。因涉及进程输入和对外发消息，合并前跑 `codex-review --deep` 加一个 Opus 子代理审同一范围。

**M1 功能用例**（全部在 Sentinel 完全遮挡下，对 Win32Raw、WinForms、Wpf 各跑一遍）：

1. 发现 → 局部 `observe` → `invoke` 按钮 → 读回计数加 1。
2. `set_text` 写入中文、emoji、空串，读回一致。
3. `toggle desired=on` 连发两次，状态为 on 且只切换一次。
4. `select` 列表项、`expand`/`collapse` 下拉、`scroll_into_view`。
5. 未授权应用：`observe` 和 `act` 均返回 `ERR_NOT_AUTHORIZED`，返回体不含任何窗口文本。
6. 硬黑名单窗口不出现在 `list_windows`。
7. 窗口重建后用旧 ID：`ERR_STALE_WINDOW` 或 `ERR_STALE_TARGET`，零派发。
8. `hang-provider`：5 s 内返回，已派发的返回 `unknown_outcome`，账本显示零次重试，下一个请求由新工作进程正常服务。
9. `steal-focus-on-invoke`：返回 `guard=violated`，该窗口后续写操作返回 `ERR_WRITES_FROZEN`，学习表新增该组合。
10. `delayed-modal:800`：`act` 已返回后，`operation_status` 显示迟到违规。
11. 未在准入表的组合：`ERR_UNVERIFIED_COMBINATION`，零派发。
12. `IsPassword` 输入框：值不返回，`set_text` 被拒。
13. 元素名为「删除」的按钮：先返回 `ERR_CONFIRMATION_REQUIRED`，带令牌后才执行。
14. 最小化夹具：`mode=tree` 按 P-02 结果放行或拒绝，结果与准入表一致。

**M1 门禁**：

```powershell
dotnet build PhantomWin.sln -c Release
dotnet test tests/PhantomWin.Tests.Unit -c Release
dotnet test tests/PhantomWin.Tests.E2E -c Release --filter "Category=M1|Category=ZeroIntrusion|Category=Fault"
dotnet test tests/PhantomWin.Tests.E2E -c Release --filter "Category=Perf"
pwsh -NoProfile -File scripts/gate.ps1 -Milestone M1
```

通过条件：

- 14 条用例全绿。
- 用例 1–4 的零侵入七条标准全过，阴性对照有效。
- 3.3 表前六行达标。
- 连续跑 500 次 `observe`+`act` 后，Worker 的句柄数、GDI/USER 对象数、私有字节回到起始值的 ±10% 内。
- Antigravity 真实客户端完成一次「在遮挡的 WPF 夹具里填表并提交」，退出后任务管理器无残留进程。

### 3.6 M2：视觉闭环

- **交付**：
  - `Capture/WgcSessionPool`、`FramePoolOwner`、`FrameGeometryBuilder`、`StalenessDetector`
  - `Ocr/IOcrEngine` 及按 P-08 选定的实现：语言探测、`MaxImageDimension` 切块、小字 2 倍放大、中文去空格
  - `OcrToElementMapper`（`ElementFromPoint` 映射）
  - `observe` 开放 `image` 和 `ocr` 模式
- **并行**：抓屏与 OCR 两路并行；坐标绑定由总控合流。
- **门禁**：
  - 遮挡、缩放、关闭窗口用例通过；换屏用例在有第二显示器时跑，否则在矩阵里记「未覆盖」。
  - 最小化返回 `ERR_WINDOW_MINIMIZED`，受保护窗口返回 `ERR_CAPTURE_PROTECTED`。
  - OCR 框映射回屏幕坐标误差 ≤ 1 物理像素（三种 DPI 感知夹具）。
  - 重复或无法与 UIA 元素交叉确认的 OCR 结果不产生可操作目标。
  - 3.3 表后三行达标。
  - 资源回落标准同 M1。

### 3.7 M3：按适配器扩展

- **Chromium 路**：
  - `Fixture.WebView2`
  - `launch_managed`（第 7 个工具）
  - `Adapters.Chromium/CdpPipeClient`、站点白名单与导航后重判
  - CDP 坐标按视口 CSS 像素换算
  - `WM_GETOBJECT` 唤醒逐应用实测，并在文档披露对目标应用的性能影响
- **Win32 消息路**：
  - `Adapters.Win32Msg`，仅限标准 `EDIT`/`BUTTON` 类控件的 `EM_REPLACESEL`、`WM_CHAR`（代理对拆分）、`BM_CLICK`、`WM_COMMAND`
  - 坐标点击必须携带未过期的 `frameId`
  - WPF、WinUI 3、UWP 不走消息合成
  - 发 `WM_SETCURSOR` 前先过光标形状探针
- **并行**：两路完全独立。
- **门禁**：每个适配器单独跑零侵入七条；兼容矩阵按「应用版本 × 窗口状态 × 动作」逐格列出；非托管 Chromium 的抓帧确认带 `untrusted_occluded` 标记。

### 3.8 Tier 4 独立验证

放在 `spikes/tier4-child-session/`，不占主线人力，M1 通过后才启动。只回答六个问题：

1. 本机 `26100.x` 上 `WTSEnableChildSessions` 能否启用。
2. 当前账号凭据能否建立回环子会话。
3. RDP 客户端最小化或断连后，子会话是否继续渲染并接受输入。
4. 父子会话能否共存且互不影响前台。
5. 目标应用是否必须在子会话内重启。
6. Windows 11 Pro 许可条款是否允许该用法。

六项全过记为「做」，另行立项；任一不过记为「不做」，关闭议题。
