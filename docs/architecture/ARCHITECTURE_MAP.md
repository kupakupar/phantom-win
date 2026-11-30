# PhantomWin 架构地图与状态所有权（基线 `5b65f24`）

## 1. 分层模块依赖拓扑（严格有向无环图 DAG）

```mermaid
flowchart TD
    Contracts["PhantomWin.Contracts (net10.0, 零外部依赖)"]
    Core["PhantomWin.Core (Win32 身份/几何/信任/安全原语)"]
    Policy["PhantomWin.Policy (策略/硬黑名单/一次性确认令牌)"]
    Guard["PhantomWin.Guard (焦点守卫/熔断器/准入表/学习库)"]
    Uia["PhantomWin.Uia (MTA COM UIA 引擎)"]
    Capture["PhantomWin.Capture (WGC/缩放/SoM 渲染/新鲜度)"]
    Ocr["PhantomWin.Ocr (WinRT OCR 与 UIA 交叉绑定)"]
    Win32Msg["PhantomWin.Adapters.Win32Msg (纯后台 Win32 消息投递)"]
    Chromium["PhantomWin.Adapters.Chromium (托管浏览器启动/CDP/站点白名单)"]
    Host["PhantomWin.Host (MCP Stdio 宿主进程)"]
    Worker["PhantomWin.Worker (隔离执行 Worker / BrowserHost 进程)"]

    Core --> Contracts
    Policy --> Core
    Guard --> Core
    Uia --> Core
    Capture --> Core
    Ocr --> Core
    Win32Msg --> Core
    Chromium --> Core

    Host --> Policy
    Host --> Guard
    Host --> Core
    Host -. "长度前缀 JSON IPC (stdout/stdin)" .-> Worker

    Worker --> Uia
    Worker --> Capture
    Worker --> Ocr
    Worker --> Win32Msg
    Worker --> Chromium
```

### 硬边界约束
- `Contracts` 必须纯 `net10.0`，零工程依赖与零外部 NuGet 依赖。
- `Host` 严禁直接引用 `Uia`、`Capture`、`Ocr`、`Adapters.*`、`Worker`（确保所有高风险 COM/GPU/桌面操作隔离在可重启的 `Worker` 进程中）。
- `Worker` 严禁引用 `Policy`、`Guard`、`Host`、`ModelContextProtocol`（安全裁决与审计账本完全收口在 `Host`）。

---

## 2. 状态所有权地图（Single Owner per State）

| 状态 | 唯一权威所有者 | 进程 | 生命周期与同步策略 |
| --- | --- | --- | --- |
| 窗口不透明引用 `windowRef` ↔ `WindowIdentity` | `WindowRegistry` | Host | 进程级单例，锁保护，按 HWND + Generation 检测复用 |
| 策略配置与热重载 | `PolicyEngine` | Host | 文件指纹热加载，只读快照语义 |
| 一次性高危确认令牌 | `ConfirmTokenStore` | Host | 15s TTL，单次消费 |
| 能力准入与学习黑名单 | `AdmissionTable` + `LearnedStore` | Host | 静态矩阵 + 持久化学习黑名单 |
| 两级熔断器与前景入侵监听 | `CircuitBreaker` + `GuardMonitor` | Host | WinEvent 钩子线程 + 滑动事件窗 |
| 操作账本与幂等键 | `OperationLedger` | Host | 持久化账本 + 内存去重 |
| UIA 快照引用缓存 (`sN:eM`) | `ObservedSnapshotCache` | Host | 绑定 Generation + WorkerEpoch |
| 抓屏帧/SoM/OCR 坐标缓存 (`fE-N`) | `ObservedFrameCache` | Host | 30s TTL，单调 GeometryVersion 水位 |
| 托管浏览器会话映射 | `ManagedBrowserRegistry` + `ManagedBrowserSupervisor` | Host | 控制独立 BrowserHost 进程 |
| Worker 进程与 Epoch 管理 | `WorkerSupervisor` | Host | 崩溃重启递增 Epoch |
| 原始 BGRA 帧差分缓存 | `WorkerBgraDeltaCache` | Worker | 内存环形/字节上限缓存 |
| UIA 活跃树缓存与逃生线程 | `UiaEngine` + `SnapshotStore` | Worker | 专用 MTA 线程 |
| WGC 抓屏会话池 | `WgcSessionPool` + `FramePoolOwner` | Worker | 按窗口/世代复用 D3D11 会话 |
| CDP 浏览器连接与预检绑定 | `BrowserHostService` | Worker (BrowserHost) | 按 SessionId 隔离管理 |

---

## 3. 基线架构熵与规范偏离清单（`5b65f24`）

### A. SSOT 违背与重复规则
1. **浏览器进程清单 5 处分散**：`HardDenyList.UnmanagedBrowserExeNames`、`WindowIdentityResolver.StandaloneBrowserExeNames`、`PhantomWinMcpTools.AllowedManagedBrowserExeNames`、`ExecutableTrustValidator`、`ManagedChromiumLauncher`。
2. **Chromium 族框架判定 3 处重复**：`StalenessDetector.IsUnmanagedChromiumFamily`、`WmGetObjectProbe.AssessFrameTrust`、`DirectInputFallback.TryPasteUnicodeWithBackupRestore`（曾直接引发新增 `Cef` 时的漏改 Bug P2-1）。
3. **执行通道 Tier 魔法字符串 72 处散落**：`"Tier1"`/`"Tier1-UIA"`/`"Tier2-Win32Msg"`/`"Tier3-ChromiumCDP"`/`"Tier4-DirectFallback"` 分散在 Host 与 Worker 多处。
4. **UIPI 完整性 fail-closed 判定 4 处重复**：`HardDenyList`、`DirectInputFallback`、`ExtendedBackgroundInputDispatcher`、`Win32MessageAllowlist`（曾引发 P2-2 漂移）。
5. **`ES_PASSWORD`（`0x0020`）密码控件样式判定 5 处重复**：`WindowIdentityResolver`、`DirectInputFallback`、`ExtendedBackgroundInputDispatcher`、`CoordinateClickDispatcher`、`TextMessageSender`。
6. **UWP `ContentHwnd` 有效可见态与防截屏解析 3 处复制粘贴**：`Worker/Program.cs`（`ExecuteRunOcrAsync` 与 `ExecuteObserveSomAsync`）及 `Host/PhantomWinMcpTools.cs`。

### B. 阴影镜像 IPC 契约
- `HostCaptureFrameRequest` / `HostRunOcrRequest` / `HostObserveSomRequest` / `HostObserveSomResponse` / `HostOcrLineDto` / `HostOcrBoundTargetDto` / `HostRunOcrResponse`（位于 `PhantomWinMcpTools.cs` 尾部）与 `WorkerCaptureFrameRequest` 等 7 个类型（位于 `Worker/Program.cs`）完全镜像重复，绕开 `PhantomWin.Contracts.Ipc`。

### C. 上帝类 / 上帝文件与平行实现
- `PhantomWinMcpTools` 单个分部类 **9,173 行**（`PhantomWinMcpTools.cs` 5,432 + `Flow.cs` 2,777 + `LaunchApp.cs` 964），承载 10+ 不同职责。
- `BrowserHostService.cs` **4,623 行**（内嵌 ~700 行 JS 模板 + 生命周期 + CDP 动作 + 辅助探测混在一处）。
- `PhantomWin.Worker\Program.cs` **2,775 行**（IPC 入口、动作路由、视觉/OCR/SoM 编排、BGRA 差分缓存全塞在 `Program` 静态类）。
- `CoordinateClickDispatcher.cs`（707 行）与 `ExtendedBackgroundInputDispatcher.cs`（513 行）重复约 200 行前置窗口/权限/坐标/光标安全校验。

### D. 自动化防回归约束缺口
- `ArchitectureTests.cs` 尚无循环依赖拓扑校验、无阴影 IPC DTO 检测、无 SSOT 规则防扩散检测、无已治理核心文件体量上限防退化门禁。

---

## 4. 治理后收敛架构（Batch 1–8 终态）

### 新增权威 SSOT 与深模块清单
- **Contracts SSOT**：`src/PhantomWin.Contracts/Identity/FrameworkClassification.cs`（`WindowFrameworkExtensions`、`BrowserCatalog`、`ExecutionTiers`）、`src/PhantomWin.Contracts/Ipc/IpcProtocol.cs`（统一全部 7 组视觉/OCR/SoM IPC 契约，唯一 `PhantomWinJsonContext`）。
- **Core 安全原语 SSOT**：`src/PhantomWin.Core/Identity/SecurityPrimitives.cs`（UIPI fail-closed、`ES_PASSWORD`、UWP `ContentHwnd` 有效显示与防截屏态）。
- **Worker 清晰模块边界**：`Program.cs`（374 行纯入口）、`WorkerIpcDispatcher.cs`（295 行）、`WorkerBgraDeltaCache.cs`（110 行，64 MiB 字节预算）、`VisionObservationService.cs`（1,065 行）、`ActionExecutionRouter.cs`（958 行，含 P1-1 防重复派发守卫）、`Browser/` 下 5 个模块（`BrowserDomScripts.cs` + `BrowserHostService.{cs,Preflight.cs,Execute.cs,CdpHelpers.cs}`，最大 1,106 行）。
- **Host MCP 清晰模块边界**：独立领域类 `McpToolDtos.cs`、`GuardEventClassifier.cs`（已清零死代码冲突分支）、`ActInputNormalizerAndRouter.cs`、`ShortcutAndLaunchTargetResolver.cs`（含 P1-5 高危扩展名补齐）；`PhantomWinMcpTools` 按 9 大能力域收敛为 9 个局部文件（核心门面 480 行，全部 ≤ 1,350 行）。
- **Win32Msg 统一前置安全与按键释放**：`BackgroundCoordinateTargetValidator.cs` 统一双坐标派发器 14 步前置校验；`ExtendedBackgroundInputDispatcher.ExecuteMouseSequence` 统一按下-抬起补偿作用域与超时 `Dispatched=true` 语义（覆盖 `Click / RightClick / MiddleClick / DoubleClick / Drag` 与 `ClickAtFramePointExtended`）。
- **机器可执行门禁**：`tests/PhantomWin.Tests.Unit/ArchitectureTests.cs`（15 项防回归检查）+ `scripts/gate.ps1 -Milestone V4 / All`。
