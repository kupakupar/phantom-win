# PhantomWin Wave 2 独立只读复审与闭环记录

- **审阅引擎**：Claude Opus（严格只读模式 `--tools Read,Grep,Glob`）
- **审阅范围**：Wave 2 全部 7 批重构（Batch 9–15：`44f136d..f6e9106`）
- **总体结论**：无 P0 阻塞缺陷；共识别 **3 项 P1** 与 **9 项高价值 P2**，已在 Batch 16 全部修复并补齐确定性回归单测。

---

## P0（阻塞发布 / 安全漏洞）
- 无。

## P1 缺陷与闭环验证

1. **`UiaOperationRouter.cs` + `EscapeThreadInitializer.cs`：逃生路径异常/取消导致槽位双重释放**
   - **根因**：`InvokeAfterInitAsync` 外层 `await` 捕获异步异常后再次调用 `releaseSlot()`，叠加内部 `finally` / `onSkippedBeforeRun` 造成 `_escapeWindowOps[key]` 被减两次，破坏“单窗不分裂”保证。
   - **修复**：在 `UiaOperationRouter.InvokeForegroundForTargetAsync` 中使用 `Interlocked.Exchange(ref slotReleased, 1)` 保证 `ReleaseSlot` 严格幂等。
   - **回归测试**：新增 `UiaTests.UiaEngine_EscapeRouteException_DoesNotDoubleDecrementActiveEscapeOps`，验证并发双逃生请求中首个抛异常后 `ActiveEscapeOpsForTest` 仍精确保持为 `1` 直至第二个完成。

2. **`UiaEngine.IsFocusedElementPassword`：超时/异常/释放时 fail-open**
   - **根因**：引擎已释放、150ms 超时或读取 `CurrentIsPassword` 异常时返回 `false`，若主 UIA 线程被慢窗口阻塞可能绕过 A-4 密码框键盘阻断红线。
   - **修复**：改为严格 fail-closed（已释放、超时或读取异常均返回 `true`），新增 `UiaOperationRouter.InvokePasswordProbeAsync` 在主线程繁忙且逃生线程就绪时自动改走逃生线程，并补齐 `focused` COM 引用释放。
   - **回归测试**：在 `V4CuaEvolutionTests.V41_A3_A4_A10_DirectInputHardening_Invariants` 补齐已释放 `UiaEngine.IsFocusedElementPassword() == true` 断言。

3. **`scripts/lib/common.ps1`：`Invoke-PhantomWinWorkerProbe` 在 Windows PowerShell 5.1 超时无法终止子进程树**
   - **根因**：`$proc.Kill($true)` 为 .NET Core 3.0+ 重载，PS 5.1 下抛 `MethodException` 被吞。
   - **修复**：`catch` 回退 `taskkill.exe /PID $proc.Id /T /F` 与无参 `$proc.Kill()` 并等待退出，同步在 `Write-Utf8FileAtomic` 为 `Test-Path`/`Remove-Item` 补齐 `-LiteralPath`。

## 高价值 P2 闭环汇总

- **`ExecutableTrustValidator.cs` / `ActInputNormalizerAndRouter.cs` / `ManagedChromiumLauncher.cs`**：`GetDefaultManagedBrowserCandidatePaths()` 过滤空根目录与非完全限定路径，抽出统一的 `TryResolveDefaultManagedBrowserExecutablePath()` 供 Host 与 Chromium 启动器共同复用物理路径穿透 + 白名单校验。
- **`Win32ProcessBackend.cs`**：将 `ExtractUserDataDirectory` 移至 `ValidateAndPinBrowserExecutable` 之前并增加 null 元素防御，杜绝异常路径泄漏钉扎句柄。
- **`UiaOperationRouter.cs` / `EscapeThreadInitializer.cs`**：`ObjectDisposedException.ThrowIf(..., typeof(UiaEngine))` 修正异常 `ObjectName` 为真实类型名而非 `System.String`。
- **`PhantomWinJsonOptions.cs`**：调用 `MakeReadOnly(populateMissingResolver: true)` 锁定只读不可变单例，并在 `SsotDomainRulesTests` 断言 `IsReadOnly`。
- **`PhantomWinEnvironment.cs`**：补齐 `LedgerDirEnvVar` 被 `OperationLedger` 与 `AuditLogger` 共用的显式文档说明。
- **`DirectClipboardGuard.cs`**：还原原剪贴板文本失败时尽力清空剪贴板防止临时文本残留。
- **`scripts/release-sign.ps1`**：`icacls` 失败或非零退出码时输出 `Write-Warning` 而非静默吞掉。
- **`ArchitectureTests.cs`**：`StripSingleLineComments` 增补 `/* ... */` 块注释剥离；强化环境变量插值/跨行 AppData 拼接检测、属性初始化 `JsonSerializerOptions` 检测（放行标准派生复制构造）及限定名/多特性 `[DllImport]` / `[LibraryImport]` / `NativeLibrary.GetExport` 检测。
- **开源隐私卫生**：脱敏 `src/PhantomWin.Guard/capabilities.json` 与 `artifacts/probes/matrix-report.json` 中历史 M0 探测留存的本机绝对路径为相对路径。
