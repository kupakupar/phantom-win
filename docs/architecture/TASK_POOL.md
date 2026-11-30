# PhantomWin 架构降熵优化任务池

状态标记：`[ ] 待执行` | `[/] 进行中` | `[x] 已闭环` | `[?] 待确认（产品/破坏性决策）`

## 高价值可执行治理批次

- [x] **T1（Batch 1）：领域规则与安全原语 SSOT 归一**
  - 建 `PhantomWin.Contracts/Identity/FrameworkClassification.cs`（`WindowFrameworkExtensions`、`BrowserCatalog`、`ExecutionTiers`）
  - 建 `PhantomWin.Core/Identity/SecurityPrimitives.cs`（UIPI fail-closed、`ES_PASSWORD`、UWP 有效窗口视觉与防截屏态）
  - 迁移全部 5 处浏览器清单、3 处 Chromium 族判定、4 处 UIPI 判定（并补齐 `Win32MessageAllowlist`/`CoordinateClickDispatcher` 的 Unknown fail-closed 缺口）、5 处 `ES_PASSWORD` 判定、72 处 Tier 魔法字符串与 6 处 UWP 安全态解析，删除全部重复定义，补齐 `SsotDomainRulesTests`
- [x] **T2（Batch 2）：消除 Host / Worker 阴影镜像 IPC 契约**
  - 将 7 组视觉/OCR/SoM IPC 契约收入 `PhantomWin.Contracts/Ipc/IpcProtocol.cs` 与 `PhantomWinJsonContext`（复用并扩展 `CaptureFramePayload`）
  - 迁移 Host、Worker 与单测全部调用方，彻底删除 14 个重复 `Host*`/`Worker*` 阴影 DTO 与两套重复 `JsonSerializerContext`（`HostM2JsonContext`、`WorkerLocalJsonContext`）
- [x] **T3（Batch 3）：拆解 `PhantomWin.Worker/Program.cs`（2,775 行）为高内聚深模块**
  - 拆出 `WorkerBgraDeltaCache.cs`（新增 64 MiB 字节预算上限与单帧防超限保护）、`WorkerIpcDispatcher.cs`、`VisionObservationService.cs`、`ActionExecutionRouter.cs`
  - `Program.cs` 收敛至 374 行纯入口与帧循环，直连迁移全部单测调用方且零薄转发包装，补齐 `WorkerBgraDeltaCache` 单测
- [x] **T4（Batch 4）：拆解 `PhantomWinMcpTools` 上帝类（9,173 行）**
  - 抽出 `McpToolDtos.cs`（136 行）、`GuardEventClassifier.cs`（283 行）、`ActInputNormalizerAndRouter.cs`（528 行）、`ShortcutAndLaunchTargetResolver.cs`（635 行）四个独立领域模块
  - 按 MCP 能力域收敛局部文件（`PhantomWinMcpTools.cs` 480 行、`Observe` 1,081 行、`Act` 1,333 行、`ActFinalize` 498 行、`ManagedBrowser` 1,106 行、`WaitFor` 259 行、`LaunchApp` 331 行、`Flow` 1,346 行、`Flow.Steps` 1,257 行），全部文件 ≤ 1,350 行且 9 项 MCP 契约 100% 保持不变
- [x] **T5（Batch 5）：合并 `Win32Msg` 双坐标派发器公共前置安全校验**
  - 抽出 `BackgroundCoordinateTargetValidator.cs` 统一 `CoordinateClickDispatcher` 与 `ExtendedBackgroundInputDispatcher` 全部 14 步前置安全与几何校验
  - 删除约 300 行重复校验逻辑，补齐 `ExtendedBackgroundInputDispatcher` 拖拽中途失败自动补发 `WM_LBUTTONUP` 防卡键保护（P2-12）与单测
- [x] **T6（Batch 6）：拆解 `BrowserHostService.cs`（4,623 行）**
  - 抽出 `Browser/BrowserDomScripts.cs`（996 行）独立封装全部 Shadow DOM 探针与原子执行脚本模板（`SharedDomHelpersJs` 严格私有封装）
  - 拆清 `Browser/BrowserHostService.cs`（630 行）、`BrowserHostService.Preflight.cs`（966 行）、`BrowserHostService.Execute.cs`（1,106 行）、`BrowserHostService.CdpHelpers.cs`（1,001 行）并删除旧单体文件，保持 M3 100% 行为等价
- [x] **T7（Batch 7）：建立机器可执行的防回归架构门禁**
  - `ArchitectureTests.cs` 扩充至 13 项可执行防回归检查：严格无环 DAG 拓扑排序、零阴影 IPC DTO/Context、BrowserCatalog/Chromium 族/ExecutionTiers/SecurityPrimitives 四项 SSOT 守卫、核心入口与遗留豁免棘轮行数上限、9 项公共 MCP 工具契约反射校验
  - 扩展 `scripts/gate.ps1` 支持 `-Milestone V4` 与 `-Milestone All`，并实测 `gate.ps1 -Milestone V4` 一次性全绿通过
- [x] **T8（Batch 8）：独立终审（Claude Opus `claude-opus-5-5`）+ 缺陷闭环 + 终验**
  - 完成 `claude-opus-5-5` 严格只读独立终审（落盘 `docs/architecture/CLAUDE_OPUS_REVIEW.md`），零 P0 阻塞项
  - 闭环全部 5 项 P1 问题（P1-1 Tier2 已派发/守卫/超时禁回退 Tier4、P1-2 全鼠标动作按下/超时补偿释放与 `Dispatched=true`、P1-3 删除 `GuardEventClassifier` 冲突死代码、P1-4 强化 `ArchitectureTests` 至 15 项含 9 工具参数快照与反射唯一上下文校验、P1-5 补齐 `launch_app` `.msi/.msp/.jar/.py/.appref-ms` 等扩展名拦截并删除死字段 `UseShellExecute`）及多项 P2 小修
  - 通过 `scripts/gate.ps1 -Milestone All` 全量终验（380/380 全绿，0 警告 0 错误）

## 待确认项（需产品/重大架构决策，不阻塞自主治理）

- [?] **D-1：`refactor/arch-governance` 合并回 `main` 与本地插件重装时机**
  - 当前全部重构在隔离 worktree `<worktree>` 分支进行，原 `<repo-root>` 工作区保持原样未动，待用户审阅 `git log 5b65f24..HEAD` 后决定是否合并及发布覆盖本机插件。
- [?] **D-2：`DirectInputFallback.cs` 29 个 `[DllImport]` 是否独立拆工程接入 CsWin32**
  - 详见 ADR-008：当前为维持 `NativeMethodsAllowlistTests` 全局硬禁守卫未改动；若希望全仓库零手工 `[DllImport]`，需决策是否拆出受限 `PhantomWin.DirectInput` 工程并加显式白名单。
- [?] **D-3：V4.2 `playbook` 过程记忆引擎上线（带 `in`/`ifWindow` 作用域与显式保存）**
  - 属于新增产品功能与持久化格式决策，按 Claude 终审建议在本次降熵治理闭环后单独实施。
- [?] **D-4：`GuardMonitor.cs`（2,422 行）与 `Win32ProcessBackend.cs`（1,646 行）深度拆解优先级**
  - 二者属 M1/M3 强稳定性核心底层模块，若当前 8 批收敛后预算充裕或后续进入 M4 迭代可列为第二阶段拆分目标。
- [?] **D-5：`PhantomWin.Tests.Ocr` 既有跨块切词偶发抖动用例**
  - `RecognizeDetailedAsync_OversizedImageTiling_MergesCrossTileTextAndDeduplicatesOverlaps` 在 Windows 11 26100 WinRT OCR 引擎上存在偶发 `"跨块文文本"` 重叠字去重边界抖动，需单独评估是否调整去重容差（属 OCR 算法行为变更）。
