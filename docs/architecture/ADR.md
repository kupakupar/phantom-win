# PhantomWin 架构决策记录（ADR）

## ADR-001：在 `Contracts` 与 `Core` 收口全系统安全与分类 SSOT
- **背景**：浏览器进程表、Chromium 族判定、执行通道名称、UIPI fail-closed 与 `ES_PASSWORD` 校验散落在 3–7 个工程，已多次在迭代中引发漏改漂移（如新增 `Cef` 漏改 `WmGetObjectProbe`、UIPI `Unknown` 在两处放行）。
- **决策**：
  - 在 `PhantomWin.Contracts\Identity\FrameworkClassification.cs` 确立纯数据/枚举级 SSOT：`WindowFrameworkExtensions`（`IsChromiumFamily`、`IsUnmanagedChromiumFamily`）、`BrowserCatalog`（`UnmanagedBrowserExeNames`、`ManagedChromiumBrowserExeNames`、`IsUnmanagedBrowserExe`、`IsManagedChromiumBrowserExe`）与 `ExecutionTiers` 常量。
  - 在 `PhantomWin.Core\Identity\SecurityPrimitives.cs` 确立 Win32 安全原语 SSOT：`IsIntegrityElevatedOrUnknown`、`IsPasswordWindowStyle`、`ResolveEffectiveWindowSecurityState`。
- **Deletion Test**：删除这层抽象会让相同安全规则重新复制 4–5 份并再次出现安全漂移；保留它可让每个安全概念只有唯一真理源。
- **兼容性**：保持所有对外 MCP JSON、错误码（27 项）与公共 API 行为 100% 不变。

## ADR-002：消除 Host / Worker 阴影镜像 IPC DTO，归一到 `PhantomWin.Contracts.Ipc`
- **背景**：Host 与 Worker 各自维护 7 个字段完全一致的 `Host*` / `Worker*` 视觉与 OCR IPC record，改一个字段需要人工同步两边并靠 JSON 名字碰运气。
- **决策**：将 `CaptureFrameRequestPayload`、`RunOcrRequestPayload`、`RunOcrResponsePayload`、`OcrLinePayload`、`OcrBoundTargetPayload`、`ObserveSomRequestPayload`、`ObserveSomResponsePayload` 正式收入 `PhantomWin.Contracts\Ipc\IpcProtocol.cs` 并注册到 `PhantomWinJsonContext`，彻底删除 Host 和 Worker 两侧全部 14 个阴影 DTO。
- **Deletion Test**：此举直接净删除重复契约层，消除跨进程字段漂移隐患，且 JSON 线缆格式 100% 兼容。

## ADR-003：拆解 `PhantomWin.Worker\Program.cs` 为高内聚深模块
- **背景**：`Program.cs`（2,775 行）把进程启动、IPC 循环、动作执行路由、视觉/OCR/SoM 编排和 BGRA 缓存全塞进一个静态类，极难并行修改与独立单测。
- **决策**：拆分为 4 个边界清晰的模块：`Program.cs`（~250 行纯入口与 IPC 分发）、`ActionExecutionRouter.cs`（UIA/Win32Msg/DirectFallback 路由与批处理）、`VisionObservationService.cs`（抓帧/SoM/OCR 编排与交互过滤）、`WorkerBgraDeltaCache.cs`（同时增加字节预算上限防 4K 帧 OOM）。
- **Deletion Test**：每个模块封装独立子域复杂性并暴露 2–4 个清晰入口方法，无无意义的薄转发层。

## ADR-004：按职责拆解 `PhantomWinMcpTools` 上帝类（保持 9 个 MCP 工具对外契约 100% 不变）
- **背景**：`PhantomWinMcpTools` 累计 9,173 行，单个类混杂 MCP 参数适配、DTO 定义、Guard 事件分类、落点标签反查、COM 快捷方式解析、托管浏览器生命周期与多步流水线编排。
- **决策**：
  - 将无状态/单一职责子域抽出为独立深模块：`McpToolDtos.cs`、`ActRoutingAndLabelResolver.cs`、`GuardEventClassifier.cs`、`ShortcutAndLaunchTargetResolver.cs`。
  - 将 `PhantomWinMcpTools` 分部文件按 MCP 工具能力域拆清：`PhantomWinMcpTools.cs`（构造、共享基础设施、`list_windows`/`inspect_window_profile`/`operation_status`）、`PhantomWinMcpTools.Observe.cs`、`PhantomWinMcpTools.Act.cs`、`PhantomWinMcpTools.ManagedBrowser.cs`、`PhantomWinMcpTools.WaitFor.cs`、`PhantomWinMcpTools.LaunchApp.cs`、`PhantomWinMcpTools.Flow.cs`。
- **兼容性**：`[McpServerTool]` 工具名、参数名、描述、返回 JSON 结构与所有 E2E 契约 100% 保持原样。

## ADR-005：合并 `Win32Msg` 双坐标派发器的公共前置校验为 `BackgroundCoordinateTargetValidator`
- **背景**：`CoordinateClickDispatcher` 与 `ExtendedBackgroundInputDispatcher` 重复 ~200 行完全相同的窗口归属、UIPI、密码框、禁用态、帧新鲜度、客户区边界与光标安全校验。
- **决策**：抽出 `BackgroundCoordinateTargetValidator` 统一产出 `ValidatedCoordinateDispatchContext`，两端只保留各自专有的消息序列投递，并顺手补齐扩展派发器按下失败时补发抬起消息（P2-12）。

## ADR-006：拆解 `BrowserHostService.cs` 的内嵌 JS 脚本与生命周期/动作职责
- **背景**：`BrowserHostService.cs`（4,623 行）中 ~700 行 Shadow DOM / `<slot>` JS 脚本模板与 C# 进程管理、CDP 动作逻辑耦合在同一文件，审查与修改定位困难。
- **决策**：将全部 JS 脚本常量与构造函数抽出为独立的 `BrowserDomScripts.cs`，将 `BrowserHostService` 按生命周期（`Lifecycle`）、动作执行（`Actions`）与 CDP 辅助（`CdpHelpers`）清晰分文件，保持 M3 全部经过 11 轮终审的 Shadow DOM 安全不变量逐行等价。

## ADR-007：将架构规范转化为可执行的自动化门禁（`ArchitectureTests.cs` + `gate.ps1`）
- **背景**：仅靠人工 Review 无法防止未来多个 Agent 并行开发重新引入重复规则、阴影 DTO 或巨型文件退化。
- **决策**：在 `PhantomWin.Tests.Unit\ArchitectureTests.cs` 增加机器可执行的静态架构测试（无循环工程依赖、无阴影 IPC DTO、SSOT 浏览器列表/Chromium 族/Tier 常量/ES_PASSWORD 防扩散、已治理核心文件行数上限防退化），并在 `scripts/gate.ps1` 增加 `-Milestone V4` 与 `-Milestone All`。

## ADR-008（待产品/架构确认）：`DirectInputFallback.cs` 的 29 个手工 `[DllImport]` 隔离策略
- **背景**：`DirectInputFallback.cs` 使用 `[DllImport]` 而非 CsWin32 `NativeMethods.txt`，原因在于 `NativeMethodsAllowlistTests.cs` 在全库 `NativeMethods.txt` 上硬禁 `SendInput`/`SetForegroundWindow`/`OpenClipboard`。
- **决策（暂保持不变并记录待确认）**：不破坏现有 `NativeMethodsAllowlistTests` 强安全守卫；如需统一改为 CsWin32，需明确是否单独拆出 `PhantomWin.DirectInput` 受限程序集并在 `NativeMethodsAllowlistTests` 中仅对该程序集授予显式声明豁免。
