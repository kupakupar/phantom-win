# 架构降熵重构审查报告（refactor/arch-governance）

**审查方式**：全程只读，只用了 Read、Grep、Glob。没有跑 `git diff`，也没有构建或运行测试。所以凡是要和重构前基线逐字段对比的结论（IPC 默认值、错误码是否等价），我只能根据当前代码的内部一致性来判断，下文会单独标出。

---

## 一、总体评价

**有条件可合并。** 结构上的降熵基本做到了：IPC 只剩一个 JsonSerializerContext，阴影 DTO 已清干净，SSOT 原语的语义正确，Worker 和 Browser 拆分后没有丢掉 M3 安全不变量，9 个工具名都在。

但有两处是"写操作的正确性"问题，涉及重复执行和按键卡死（P1-1、P1-2）。其中 P1-2 正是 P2-12 这次承诺要修的东西，现在只覆盖了 Drag。建议这两条修完再合并。其余 P1 可以在这一轮治理里一起收尾。

## 二、P0（阻塞级）

**无。** 以"本次重构引入的回归"为口径，没有找到能确证的 P0。P1-1 和 P1-2 如果确认是既有问题，就不算重构回归；但影响很大，建议当作合并前的必修项。

---

## 三、P1（本次治理应闭环）

### P1-1：Tier2 失败后回退 Tier4 时，已派发的动作可能被重复执行，守卫拦截也可能被升级成前台输入
- **位置**：`src/PhantomWin.Worker/ActionExecutionRouter.cs:90-104`
- **问题**：回退条件只看 `Status != Ok` 和一个排除名单，没有看 `result.Dispatched`。下面三种情况都会在 Tier2 已经派发之后，再用 `DirectInputFallback` 投一次：
  - **后置条件未满足**：Tier2 点击已经成功投递，但 `ExpectCondition` 在 100ms 内没出现。返回的是 `UnknownOutcome + ERR_POSTCONDITION_FAILED + dispatched=true`（`:315`、`:480-488`、`:870-878`）。这个错误码不在排除名单里，于是前台再点一次。如果按钮是"提交"或"删除"，就会执行两遍。
  - **守卫拦截**：`ERR_GUARD_BLOCKED` 也不在排除名单里。光标探针已经判定异常并要求中止，结果反而升级成 SendInput 前台投递，和守卫的本意相反。
  - **超时**：`ERR_TARGET_HUNG` 同样会触发回退（原因见 P1-2）。
- **修复建议**：回退前加 `!result.Dispatched` 前置条件，并把 `ERR_GUARD_BLOCKED`、`ERR_POSTCONDITION_FAILED`、`ERR_TARGET_HUNG` 加进排除名单。补一个单测：Tier2 返回 dispatched=true 时，不得调用 DirectInputFallback。

### P1-2：P2-12 的"中途失败补发按键抬起"只覆盖了 Drag，另外超时被误报为"未派发"
- **单击、右键、中键**：`ExtendedBackgroundInputDispatcher.cs:343-354` 的 `ExecutePressAndRelease` 里，DOWN 成功、UP 失败时没有补偿。DOWN 超时的时候，UP 一次都不会发。
- **双击**：`ExtendedBackgroundInputDispatcher.cs:220-234`。`WM_LBUTTONDBLCLK` 成功而 UP 失败，或者 DBLCLK 超时，都没有补发抬起。
- **Drag 本身**：`ExtendedBackgroundInputDispatcher.cs:274-278`。DOWN 超时直接 `return false`，没进 try/finally。
- **另外两个点击序列完全没有补偿**：`CoordinateClickDispatcher.cs:257-282`（严格 Tier2 点击）和 `CoordinateClickDispatcher.cs:370-412`（`ClickAtFramePointExtended`）。
- **超时的语义**：SendMessageTimeout 超时后，消息并不会被取消，目标线程恢复后照样会处理。这里的推断依据是 Win32 的通常行为，没有在本机实测。
  - 所以 DOWN 超时之后，如果不补发 UP，目标窗口会停在按下或捕获状态。
  - 而 `TrySend` 只在成功时才置 `anyDispatched`（`:118-135`），`ClickAtFramePointExtended:361` 甚至写死了 `Dispatched:false`。
  - 结果超时被当成"未派发"：Host 在 `PhantomWinMcpTools.ActFinalize.cs:50-54` 释放幂等键，调用方可能重试；Worker 又可能触发 P1-1 的回退。
- **测试**：现有单测只有 `V4CuaEvolutionTests.cs:440` 这一个 Drag 用例。
- **修复建议**：
  - 抽一个统一的"按下作用域"：只要 DOWN 发出去了，不管成功还是 `ERR_TARGET_HUNG`，都在 finally 里补发配对的 UP。三个派发器共用它。
  - `ERR_TARGET_HUNG` 一律视为 `Dispatched=true`，结果为 `UnknownOutcome`。
  - 补单测：单击、右键、中键、双击在 DOWN 或 UP 失败时，最后一条消息必须是配对的 UP。

### P1-3：GuardEventClassifier 里留着一套没人调用、口径不同的判定
- **位置**：`src/PhantomWin.Host/Tools/GuardEventClassifier.cs:178-262`，即 `FilterViolations`、`FilterSuspects`、`IsViolatedIntrusionEvent`。
- **问题**：
  - src 和 tests 里都没有调用方，属于死代码。
  - `IsViolatedIntrusionEvent` 把所有 Focus/Foreground 事件都判成入侵，不区分"目标应用自己弹出的窗口"。这和 `ClassifyGuardEvents` 的判定口径冲突。
  - 这个类自称"单一权威"，内部却有两套口径。以后谁误用了旧 API，就会把应用正常的弹窗当成入侵并触发熔断。
- **修复建议**：删掉这三个方法。如果确实还需要，就改成在 `ClassifyGuardEvents` 结果的基础上做投影。

### P1-4：架构门禁有明显盲区，防回归的约束力不够
文件为 `tests/PhantomWin.Tests.Unit/ArchitectureTests.cs`：
- **工具签名**（`:418-443`）：只断言了 9 个工具名，没有锁参数名、类型、默认值、顺序，也没有锁 `ReadOnly`/`Destructive`/`Idempotent` 标记。任务要求"签名不变"，这条测试其实防不住。建议对每个工具的参数列表做快照（approval）测试。
- **浏览器清单**（`:271-277`）：要求同一个文件里同时出现 `new(StringComparer.OrdinalIgnoreCase)`、`"msedge.exe"`、`"vivaldi.exe"` 才算违规。换成集合表达式、`new HashSet<string>(...)` 写法，或者少写一个 vivaldi，都能绕过。另外它整份豁免了 `ExecutableTrustValidator.cs`，却没有校验那份字典的键和 `ManagedChromiumBrowserExeNames` 一致。建议改成反射断言两个集合相等，再加一条：禁止在 Contracts 之外出现 `"*.exe"` 浏览器字面量。
- **Chromium 框架判定**（`:286-288`）：正则只匹配 `Chromium or Electron` 这一种顺序。`Electron or Chromium`、`== WindowFramework.Chromium || ...`、`is WindowFramework.WebView2 or ...` 都漏检。
- **SecurityPrimitives**（`:352-355`）：
  - ES_PASSWORD 只匹配 `EsPassword = 0x0020` 这种写法，漏掉 `0x20`、`0x00000020`、`ES_PASSWORD`、内联的 `(style & 0x20)`。
  - UIPI 那条只认 `targetIntegrity` 这一个变量名。
- **阴影 DTO**（`:225-243`）：只是 16 个历史类型名的黑名单，拦不住新出现的阴影。建议用反射断言：所有程序集里 `JsonSerializerContext` 的子类只有 `PhantomWinJsonContext` 和 `PolicyJsonContext`。

### P1-5：launch_app 可以通过文件关联绕过脚本宿主拦截
- **位置**：`src/PhantomWin.Host/Tools/ShortcutAndLaunchTargetResolver.cs:432-453`，以及 `src/PhantomWin.Host/Tools/PhantomWinMcpTools.LaunchApp.cs:146`。
- **问题**：
  - `msiexec.exe` 在宿主拦截名单里，但扩展名名单没有 `.msi`/`.msp`。
  - 同样缺的还有 `.appref-ms`、`.application`、`.settingcontent-ms`、`.library-ms`、`.jar`、`.py`/`.pyw`。
  - 启动时一律 `UseShellExecute = true`，所以直接传一个 `.msi`，就会经文件关联由 msiexec 执行。permissive 模式下可以直接打通。
  - 另外 `ResolvedLaunchTarget.UseShellExecute` 这个字段已经被忽略，成了死字段。
- **说明**：这条我没法确认是不是本轮引入的，可能是既有问题。
- **修复建议**：补齐扩展名名单（最好改成白名单思路）。另外删掉死字段，或者真正把它用起来。

---

## 四、P2（后续迭代）

### SSOT 相关
- **chromium.exe 只出现在受管清单里**：`FrameworkClassification.cs:40-60` 的独立浏览器清单没有它，未托管的 chromium.exe 只能靠 `HardDenyList.cs:151` 的 `framework == Chromium` 兜底。另外 `IsManagedChromiumBrowserExe` 不接受省略 `.exe` 的写法，`IsStandaloneBrowserExe` 却接受，两边不一致。
- **浏览器默认路径表有两份**：`ActInputNormalizerAndRouter.cs:243-259` 和 `ManagedChromiumLauncher.cs:347-352` 各维护一份，内容也不一样（后者只有 Edge 和 Chrome）。建议并进 `BrowserCatalog`。
- **密码样式位缺少类名限定**：`DirectInputFallback.cs:948` 对任意焦点窗口直接判 `HasPasswordWindowStyle`，没有限定是 EDIT 类。
  - 0x20 在别的控件上有其他含义：BUTTON 的 `BS_LEFTTEXT`，ListBox/ComboBox 的 `OWNERDRAWVARIABLE`。
  - 后果是误拦（fail-closed，不会放过真密码框），而且和 `SsotDomainRulesTests.cs:81`（`BUTTON 0x20 → false`）的口径矛盾。
- **WebView2 帧可信度有两种说法**：`WmGetObjectProbe.AssessFrameTrust` 会把非托管 WebView2 当作可信（`:231-242`），`StalenessDetector.cs:277` 却强制标为 `UntrustedOccluded`。
  - 前者在 src 里没有调用方，注释（`:228-229`）还写着"WebView2"。
  - 两者里如果有一个是有意设计，至少要统一文档；否则建议删掉前者。
- **注释过时**：`HardDenyList.cs:213` 写的是"High/System/Protected 且当前低于 High"，实际代码是通用的大小比较加上 Unknown 时 fail-closed。

### Win32Msg 与 Worker
- **前置校验仍有多份拷贝**：只有扩展路径用了 `BackgroundCoordinateTargetValidator`。严格点击路径 `CoordinateClickDispatcher.cs:41-54,130-203` 还是内联的一份；`ActionExecutionRouter.cs:383-412、568-597、655-684` 里，帧新鲜度和越界校验各重复了三遍。建议抽一个 `TryValidateFramePointBounds`。
- **错误码等价性无法确认**：没有基线 diff，只能确认两条路径当前的校验顺序是：元数据 → 帧越界 → 身份、PID、根窗口 → UIPI → 密码 → 启用态 → 新鲜度 → 扩展边界 → 客户区 → 探针，错误码在两条路径之间是自洽的。
- **textMode 合法值不一致**：Host 的 `ActInputNormalizerAndRouter.cs:168-172` 接受 `replace_all`/`paste`/`replace_all_paste`，Worker 的 `ActionExecutionRouter.cs:904-930` 只认 `em_replacesel` 和 `wm_char`。建议把枚举挪进 Contracts。
- **小问题**：
  - `Program.cs:166` 的 `writeLock` 在串行循环里是多余的，也没有 Dispose。
  - `ActionExecutionRouter.cs:204` 的变量叫 `firstErr`，取的却是 `LastOrDefault`，名字和行为不符。

### Host 门面
- **只是切成了 partial 文件，类并没有变小**：`PhantomWinMcpTools` 所有 partial 合计约 7.7k 行，`Act.cs` 1333 行、`Flow.cs` 1346 行，已经逼近 1450 的上限。门禁按文件统计，按类型看就漏掉了。
  - `ActFinalize.cs:45-46,103-104` 靠 `Action<bool> setCommittedOrReleasedKey` 这类回调在拆开的方法之间共享可变状态，说明只是浅拆。
  - 建议引入一个 `ActExecutionContext` 对象来承载这些状态，并加一条按类型合计行数的门禁。

### Browser
- **选择器构建器的安全性取决于调用方**：`BrowserDomScripts.cs:713-716、963` 接收的是已经序列化好的 `selectorLiteral`，安全全靠调用方记得先序列化。建议改成构建器接收原始字符串，在内部做 `JsonSerializer.Serialize`。
- **只读求值接口过宽**：`BrowserHostService.CdpHelpers.cs:710` 的 `EvaluateReadOnlySystemStateAsync` 能接收任意表达式，建议收窄成固定的常量表达式。

### 门禁脚本
- `scripts/gate.ps1:132-175`：V4 和 All 两个分支没有 M1–M3 那种 `Test-Path` 守卫，缺少测试工程时报错不清楚。可以考虑先单独跑 `FullyQualifiedName~ArchitectureTests`，失败得更快。
- **IPC**：建议加一个 golden JSON 往返测试，把默认值和可空性锁住。由于没有做基线对比，我没法断言这些和原协议逐字段一致。

---

## 五、确认达标的部分

1. **IPC 统一了**：整个 src 只剩 `PhantomWinJsonContext` 和策略文件用的 `PolicyJsonContext` 两个 JsonSerializerContext。Host 和 Worker 里没有任何 `*Payload/*Result/*Request/*Response` 阴影 record。Host 和 Worker 共用同一组类型，两者之间的线上格式天然一致。
2. **SecurityPrimitives 语义正确**：
   - UIPI 判定在目标或自身为 Unknown 时一律拦截，`SsotDomainRulesTests` 有覆盖。
   - UWP 的显示状态优先级正确：宿主窗口是 Minimized 或 Cloaked 时以宿主为准；内容窗口是 Cloaked 时只覆盖 Visible 和 Occluded。
   - 防截屏标记对宿主和内容窗口取"或"。
3. **WebView2 的分类在实际调用处是对的**：`IsUnmanagedChromiumShell` 里 `is A or B or C` 是作为模式整体绑定的，优先级没问题。剪贴板回退（`DirectInputFallback.cs:1106`）和帧降级（`StalenessDetector`）都包含了 WebView2，并且有测试锁定。
4. **WorkerBgraDeltaCache 正确**：字节统计都在锁内；单帧超出预算直接跳过；同一 hash 重复写入时先扣减旧值；条数和字节双上限一起淘汰。`SomOverlayRenderer` 先拷贝再绘制，所以缓存里的帧不会被标注污染。
5. **单帧大小有防护**：`WorkerIpcDispatcher.CreateBoundedSuccessResponse` 在单帧超限时会降级成错误响应，不会把超大帧写到管道里。
6. **Browser 的 M3 不变量都在**：
   - 所有页面内求值都先经过 `CreateAuthorizedIsolatedWorldAsync` 校验文档、加载器和白名单。
   - DOM 字面量统一用 `JsonSerializer.Serialize` 转义。
   - SetText 的文本通过 `callFunctionOn` 的参数传入，不拼进脚本。
   - 密码框、禁用态、身份键在 pre、post_focus、post 三个阶段各校验一次。
7. **门禁有一定约束力**：9 个工具名完整；遗留大文件的行数上限只比现状多 20–30 行，几乎不留增长空间，并且能检测豁免名单里已经不存在的文件；依赖方向规则和无环检查是真正在跑的。
