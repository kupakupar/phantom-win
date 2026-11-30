# PhantomWin 架构降熵治理进度日志

- **隔离 Worktree**：`<worktree>`
- **工作分支**：`refactor/arch-governance`
- **基线提交**：`5b65f24`（V4.1 + Part A 全量 11 项 P1 修复快照）

## 量化指标看板（随每批更新）

| 指标 | 基线 (`5b65f24`) | 当前 | 目标 |
| --- | --- | --- | --- |
| `PhantomWin.Worker/Program.cs` 行数 | 2,775 | 374 | ≤ 400 |
| `PhantomWinMcpTools.cs` 行数 | 5,432 | 480 | ≤ 1,000 |
| `BrowserHostService.cs` 单文件行数 | 4,623 | 630（5 文件最大 1,106） | 拆分后单文件 ≤ 1,500 |
| 阴影镜像 IPC DTO 数量（Host+Worker） | 14 | 0 | 0 |
| 浏览器名单重复定义处 | 5 | 1 | 1（`BrowserCatalog`） |
| Chromium 族重复判断处 | 3 | 1 | 1（`WindowFrameworkExtensions`） |
| Tier 魔法字符串散落处 | 72 | 0 | 0（统一 `ExecutionTiers`） |
| UIPI `Unknown` 重复实现处 | 4 | 1 | 1（`SecurityPrimitives`） |
| `ES_PASSWORD` 重复实现处 | 5 | 1 | 1（`SecurityPrimitives`） |
| 可执行架构防回归测试数 | 5 | 15 | ≥ 12 |

## 批次执行记录

### Batch 0 — 隔离 Worktree 与治理基线建立
- **提交**：`5b65f24`（代码基线）+ `4467975`（治理文档基线）
- **状态**：已完成，原工作区 `<repo-root>` 零改动。

### Batch 1 — 领域规则与安全原语 SSOT 归一（T1）
- **提交**：`083c841`
- **新增权威源**：`src/PhantomWin.Contracts/Identity/FrameworkClassification.cs`、`src/PhantomWin.Core/Identity/SecurityPrimitives.cs`
- **闭环清理**：迁移并删除 `HardDenyList.UnmanagedBrowserExeNames`、`WindowIdentityResolver.StandaloneBrowserExeNames`、`PhantomWinMcpTools.AllowedManagedBrowserExeNames`、多处 `ES_PASSWORD`/`UIPI`/UWP `ContentHwnd` 与 67 处 Tier 魔法字面量；顺带修复 `Win32MessageAllowlist` 与 `CoordinateClickDispatcher` 对 `IntegrityLevel.Unknown` 未 fail-closed 的一致性缺陷。
- **验证**：Release 编译 0 警告 0 错误；`Unit (216/216)`、`Win32Msg (47/47)`、`Capture (30/30)`、`Chromium (37/37)` 共 330/330 全通过。

### Batch 2 — 消除阴影镜像 IPC DTO（T2）
- **提交**：`b450b35`
- **权威收敛**：扩展 `CaptureFramePayload` 并将 `RunOcrPayload`、`OcrLinePayload`、`OcrBoundTargetPayload`、`RunOcrResult`、`ObserveSomPayload`、`ObserveSomResult` 全部迁入 `PhantomWin.Contracts/Ipc/IpcProtocol.cs` 与 `PhantomWinJsonContext`。
- **闭环清理**：删除 7 组共 14 个 `Host*`/`Worker*` 阴影记录及 `HostM2JsonContext`/`WorkerLocalJsonContext`，并在 `ContractsTests` 补齐全部 7 组往返序列化测试。
- **验证**：Release 编译 0 警告 0 错误；`Unit (216/216)`、`E2E V4+M2 (7/7)` 全通过。

### Batch 3 — 拆解 `PhantomWin.Worker/Program.cs` 为高内聚深模块（T3）
- **提交**：`89557a6`
- **结构拆解**：拆出 `WorkerBgraDeltaCache.cs`（110 行，新增 64 MiB 字节预算上限）、`WorkerIpcDispatcher.cs`（295 行）、`VisionObservationService.cs`（1,065 行）、`ActionExecutionRouter.cs`（931 行），`Program.cs` 从 2,775 行收敛至 **374 行**（-86.5%）。
- **闭环清理**：全部 4 处单测调用直接迁至 `VisionObservationService`，零薄转发残留，并在 `V4CuaEvolutionTests` 补齐字节预算淘汰单测。
- **验证**：Release 编译 0 警告 0 错误；`Unit (217/217)`、`E2E V4+V3+M2 (9/9)` 全通过。

### Batch 4 — 拆解 `PhantomWinMcpTools` 9,173 行上帝类（T4）
- **提交**：`590914d`
- **结构拆解**：抽出 4 个独立高内聚领域类（`McpToolDtos.cs`、`GuardEventClassifier.cs`、`ActInputNormalizerAndRouter.cs`、`ShortcutAndLaunchTargetResolver.cs`）与 9 个按 MCP 能力域划分的局部文件，`PhantomWinMcpTools.cs` 从 5,432 行降至 **480 行**（-91.2%），`Flow.cs` 从 2,777 行降至 1,346 行，`LaunchApp.cs` 从 964 行降至 331 行，全部文件均 ≤ 1,350 行。
- **闭环清理**：原本割裂在 `PhantomWinMcpTools.cs` 与 `Flow.cs` 两处的 Guard 分类与过滤逻辑彻底收归 `GuardEventClassifier`；`V2GuardAndCacheTests` 与 `V4CuaEvolutionTests` 直接迁至新权威类型，零薄转发残留。
- **验证**：Release 编译 0 警告 0 错误；`Unit (217/217)`、`E2E 全部非桌面用例 (36/36)` 全通过。

### Batch 5 — 统一 `Win32Msg` 双坐标派发器前置校验并修复 P2-12（T5）
- **提交**：`4c06b47`
- **权威收敛**：抽离 `BackgroundCoordinateTargetValidator.cs` 统一帧元数据、边界、实时身份、PID/根窗、UIPI fail-closed、`ES_PASSWORD`、启用态、帧新鲜度、客户区矩形与 `CursorSafetyProbe` 校验；`CoordinateClickDispatcher` 与 `ExtendedBackgroundInputDispatcher` 删除约 300 行完全重复代码。
- **安全加固（P2-12）**：`ExtendedBackgroundInputDispatcher.ExecuteMouseSequence` 对拖拽序列使用 `try/finally` 兜底，按键按下后若中途移动超时必尽力补发 `WM_LBUTTONUP` 防止目标窗口按键卡死，并补齐确定性单测。
- **验证**：Release 编译 0 警告 0 错误；`Win32Msg (47/47)`、`Unit (218/218)` 全通过。

### Batch 6 — 拆解 `BrowserHostService.cs`（4,623 行）为 5 个职责模块（T6）
- **提交**：`c2ac4cd`
- **结构拆解**：在 `src/PhantomWin.Worker/Browser/` 下拆出 `BrowserDomScripts.cs`（996 行，私密封装 `SharedDomHelpersJs`）、`BrowserHostService.cs`（630 行）、`BrowserHostService.Preflight.cs`（966 行）、`BrowserHostService.Execute.cs`（1,106 行）、`BrowserHostService.CdpHelpers.cs`（1,001 行），彻底删除旧单体 `BrowserHostService.cs`。
- **验证**：Release 编译 0 警告 0 错误；`Unit (218/218)`、`Chromium (37/37)`、`E2E M3 (4/4)` 全通过。

### Batch 7 — 可执行架构防回归门禁与 V4/All Gate（T7）
- **提交**：`2befc23`
- **防回归守卫**：`ArchitectureTests.cs` 从 5 项扩充至 **13 项**（无环 DAG、零阴影 IPC DTO、BrowserCatalog / Chromium 族 / ExecutionTiers / SecurityPrimitives SSOT、入口与遗留文件棘轮行数天花板、9 项公共 MCP 工具契约校验）。
- **门禁脚本**：`scripts/gate.ps1` 新增 `-Milestone V4` 与 `-Milestone All`。
- **验证**：`scripts/gate.ps1 -Milestone V4` 全链通过（Release 0 警告，`Unit 226/226`、`Win32Msg 47/47`、`Chromium 33/33`、`E2E V4 2/2`）。

### Batch 8 — Claude Opus 5.5 独立只读终审、全部 5 项 P1 闭环与 `-Milestone All` 终验（T8）
- **独立审阅**：`claude-opus-5-5` 严格只读审查全量 7 批改动（报告归档至 `docs/architecture/CLAUDE_OPUS_REVIEW.md`），结论无 P0，提出 5 项高价值 P1。
- **P1 全量闭环**：
  1. `ActionExecutionRouter.ShouldFallbackFromTier2ToDirect`：已派发或命中守卫拦截/后置失败/窗口挂起超时一律禁回退 Tier4。
  2. `ExtendedBackgroundInputDispatcher` + `CoordinateClickDispatcher`：全动作（Click/RightClick/MiddleClick/DoubleClick/Drag）统一按下/超时补发配对 UP，`ERR_TARGET_HUNG` 严格记为 `Dispatched=true`；`ClickAtFramePointExtended` 复用 `ExecuteMouseSequence` 删除 60+ 行重复逻辑。
  3. `GuardEventClassifier`：删除 3 个零调用且与 `ClassifyGuardEvents` 语义冲突的旧方法。
  4. `ArchitectureTests`：升级至 **15 项**（生产程序集反射断言仅存 2 套 `JsonSerializerContext`、`BrowserCatalog` 与 `ExecutableTrustValidator` 精确集合相等、9 项公开 MCP 工具属性与参数有序快照、宽化 Chromium/`ES_PASSWORD`/UIPI 检测），`scripts/gate.ps1` 增加快速架构门禁前置步与 `Test-Path` 守卫。
  5. `ShortcutAndLaunchTargetResolver`：补齐 `.msi/.msp/.appref-ms/.application/.settingcontent-ms/.library-ms/.jar/.py/.pyw` 文件关联拦截，删除 `ResolvedLaunchTarget.UseShellExecute` 死字段。
- **全量终验**：`scripts/gate.ps1 -Milestone All` 全绿通过（Release 0 警告 0 错误，`ArchitectureTests 15/15`、`Unit 234/234`、`Win32Msg 47/47`、`Capture 30/30`、`Chromium 33/33`、`E2E 36/36`，合计 **380/380** 全通过）。
