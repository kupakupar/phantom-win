using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Geometry;
using PhantomWin.Core.Identity;
using PhantomWin.Guard;
using PhantomWin.Host.Audit;
using PhantomWin.Host.Ledger;
using PhantomWin.Host.Registry;
using PhantomWin.Host.Supervision;
using PhantomWin.Policy;

namespace PhantomWin.Host.Tools;

public sealed partial class PhantomWinMcpTools
{
    [McpServerTool(Name = "launch_managed", Destructive = true, UseStructuredContent = true)]
    [Description("显式拉起、查询或关闭独立受管 Chromium 浏览器会话（仅 ReadWrite 策略授权下允许；要求非空站点白名单；启动阶段不计入 ZeroIntrusion 门禁）。")]
    public async Task<CallToolResult> LaunchManagedAsync(
        [Description("执行模式：launch（拉起新托管浏览器）、list（查询活跃会话）或 close（关闭指定 sessionId 会话）。")] string mode = "launch",
        [Description("初始打开 URL（可选，必须在站点白名单允许范围内）。")] string? initialUrl = null,
        [Description("站点 Origin 白名单数组（例如 [\"http://127.0.0.1:8080\"]；launch 时与 allowedHostPatterns 至少一项非空）。")] string[]? allowedOrigins = null,
        [Description("站点主机名通配规则数组（例如 [\"localhost\", \"*.example.internal\"]）。")] string[]? allowedHostPatterns = null,
        [Description("是否将导航严格锁定至 initialUrl 同源（默认 false）。")] bool requireSameOriginAsInitial = false,
        [Description("可选显式 Chromium/Edge 可执行文件路径（留空则自动探测 msedge.exe / chrome.exe）。")] string? executablePath = null,
        [Description("优先使用匿名双工管道 --remote-debugging-pipe 建连 CDP（默认 true）。")] bool preferPipe = true,
        [Description("管道超时后是否允许回退至随机回环端口 127.0.0.1（默认 false）。")] bool fallbackToLoopbackPort = false,
        [Description("是否以 headless 模式启动（默认 false）。")] bool headless = false,
        [Description("启动或关闭超时毫秒数（默认 15000）。")] int timeoutMs = ManagedBrowserSupervisor.DefaultRequestTimeoutMs,
        [Description("待关闭的托管会话 ID（mode=\"close\" 时必填）。")] string? sessionId = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        string opId = NextOperationId("mb");
        string normalizedMode = string.IsNullOrWhiteSpace(mode)
            ? "launch"
            : mode.Trim().ToLowerInvariant();

        if (normalizedMode is not ("launch" or "close" or "list"))
        {
            sw.Stop();
            return BuildLaunchManagedFailure(
                opId,
                normalizedMode,
                OperationStatus.Rejected,
                ErrorCode.ERR_INVALID_ARGUMENT,
                dispatched: false,
                sw.Elapsed.TotalMilliseconds,
                $"不支持的 launch_managed 模式 '{mode}'，合法值为 launch、list、close。");
        }

        if (normalizedMode == "list")
        {
            IReadOnlyList<ManagedBrowserRecord> active = _managedBrowserRegistry.ListActive();
            ManagedBrowserSessionSummary[] summaries = active.Select(r => new ManagedBrowserSessionSummary(
                SessionId: r.SessionId,
                WindowRef: r.AssociatedWindowRef?.Value,
                ExeName: r.ExeName,
                TransportMode: r.TransportMode,
                LoopbackPort: null,
                AllowedOrigins: r.AllowedOrigins,
                AllowedHostPatterns: r.AllowedHostPatterns,
                InitialUrl: r.InitialUrl)).ToArray();

            sw.Stop();
            _auditLogger.Log("launch_managed", opId, null, "list", null, null, false,
                nameof(OperationStatus.Ok), nameof(ErrorCode.None), sw.Elapsed.TotalMilliseconds,
                detail: $"count={summaries.Length}");

            return CompactFormatter.ToToolResult(new LaunchManagedToolResponse(
                Status: OperationStatus.Ok,
                Reason: ErrorCode.None,
                OperationId: opId,
                Mode: "list",
                Dispatched: true,
                MayAffectForeground: false,
                CountsAgainstZeroIntrusion: false,
                SessionId: null,
                WindowRef: null,
                ExeName: null,
                TransportMode: null,
                LoopbackPort: null,
                Sessions: summaries,
                Detail: $"当前共有 {summaries.Length} 个活跃托管浏览器会话。"));
        }

        int effectiveTimeoutMs = Math.Clamp(timeoutMs > 0 ? timeoutMs : ManagedBrowserSupervisor.DefaultRequestTimeoutMs, 1000, 60_000);

        if (normalizedMode == "close")
        {
            if (string.IsNullOrWhiteSpace(sessionId))
            {
                sw.Stop();
                return BuildLaunchManagedFailure(opId, "close", OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT,
                    dispatched: false, sw.Elapsed.TotalMilliseconds, "close 模式必须提供有效的 sessionId。");
            }

            string targetSessionId = sessionId.Trim();
            if (targetSessionId.StartsWith("op:", StringComparison.OrdinalIgnoreCase))
            {
                sw.Stop();
                return BuildLaunchManagedFailure(opId, "close", OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT,
                    dispatched: false, sw.Elapsed.TotalMilliseconds,
                    "close 模式的 sessionId 不能使用保留前缀 'op:'。",
                    targetSessionId);
            }

            bool closeGateAcquired = false;
            try
            {
                try
                {
                    closeGateAcquired = await _actExecutionGate.WaitAsync(effectiveTimeoutMs, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    closeGateAcquired = false;
                }

                if (!closeGateAcquired)
                {
                    sw.Stop();
                    return BuildLaunchManagedFailure(opId, "close", OperationStatus.Rejected, ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED,
                        dispatched: false, sw.Elapsed.TotalMilliseconds, $"等待全局串行门超时 ({effectiveTimeoutMs}ms)，关闭动作未派发。", targetSessionId);
                }

                _managedBrowserRegistry.TryGet(targetSessionId, out ManagedBrowserRecord? existingRecord);

                string closeJson = FrameCodec.SerializePayload(new CloseManagedPayload(targetSessionId), PhantomWinJsonContext.Default.CloseManagedPayload);
                WorkerCallResult closeCall = await _browserSupervisor.SendRequestAsync(
                    IpcMethod.CloseManaged,
                    opId,
                    closeJson,
                    effectiveTimeoutMs,
                    ct).ConfigureAwait(false);

                sw.Stop();
                if (!closeCall.Response.Success)
                {
                    ErrorCode closeErr = closeCall.Response.Error != ErrorCode.None
                        ? closeCall.Response.Error
                        : ErrorCode.ERR_INTERNAL;
                    if (closeErr == ErrorCode.ERR_WINDOW_NOT_FOUND)
                    {
                        _managedBrowserRegistry.Unregister(targetSessionId);
                        if (existingRecord?.AssociatedWindowRef is { } staleRef)
                        {
                            _snapshotCache.Invalidate(staleRef);
                            _frameCache.Invalidate(staleRef);
                        }
                    }

                    OperationStatus closeFailStatus = closeErr is ErrorCode.ERR_WINDOW_NOT_FOUND or ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED
                        ? OperationStatus.Rejected
                        : closeCall.Response.Dispatched
                            ? OperationStatus.UnknownOutcome
                            : OperationStatus.Failed;

                    return BuildLaunchManagedFailure(
                        opId,
                        "close",
                        closeFailStatus,
                        closeErr,
                        closeCall.Response.Dispatched,
                        sw.Elapsed.TotalMilliseconds,
                        closeCall.Response.ErrorMessage ?? $"关闭托管浏览器会话 '{targetSessionId}' 失败。",
                        targetSessionId);
                }

                _managedBrowserRegistry.Unregister(targetSessionId);
                if (existingRecord?.AssociatedWindowRef is { } oldRef)
                {
                    _snapshotCache.Invalidate(oldRef);
                    _frameCache.Invalidate(oldRef);
                }
                _registry.RefreshWindows();

                CloseManagedResult closed = FrameCodec.DeserializePayload(
                    closeCall.Response.PayloadJson,
                    PhantomWinJsonContext.Default.CloseManagedResult);

                _auditLogger.Log("launch_managed", opId, existingRecord?.AssociatedWindowRef?.Value, "close", null,
                    SanitizeNonPasswordAuditParam(targetSessionId), false,
                    nameof(OperationStatus.Ok), nameof(ErrorCode.None), sw.Elapsed.TotalMilliseconds,
                    detail: $"sessionId={targetSessionId}");

                return CompactFormatter.ToToolResult(new LaunchManagedToolResponse(
                    Status: OperationStatus.Ok,
                    Reason: ErrorCode.None,
                    OperationId: opId,
                    Mode: "close",
                    Dispatched: true,
                    MayAffectForeground: false,
                    CountsAgainstZeroIntrusion: false,
                    SessionId: closed.SessionId,
                    WindowRef: existingRecord?.AssociatedWindowRef?.Value,
                    ExeName: existingRecord?.ExeName,
                    TransportMode: existingRecord?.TransportMode,
                    LoopbackPort: null,
                    Sessions: null,
                    Detail: closed.Detail ?? $"托管浏览器会话 '{closed.SessionId}' 已关闭。"));
            }
            finally
            {
                if (closeGateAcquired)
                {
                    _actExecutionGate.Release();
                }
            }
        }

        // mode == "launch"
        if (_circuitBreaker.IsGlobalFrozen)
        {
            sw.Stop();
            return BuildLaunchManagedFailure(opId, "launch", OperationStatus.Rejected, ErrorCode.ERR_WRITES_FROZEN,
                dispatched: false, sw.Elapsed.TotalMilliseconds, "写操作已被全局熔断器冻结（ERR_WRITES_FROZEN），禁止启动托管浏览器。");
        }

        string[] cleanOrigins = allowedOrigins?
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .ToArray() ?? [];
        string[] cleanHostPatterns = allowedHostPatterns?
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .ToArray() ?? [];

        if (cleanOrigins.Length == 0 && cleanHostPatterns.Length == 0)
        {
            sw.Stop();
            return BuildLaunchManagedFailure(opId, "launch", OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED,
                dispatched: false, sw.Elapsed.TotalMilliseconds, "启动托管浏览器必须提供非空站点白名单（allowedOrigins 或 allowedHostPatterns）。");
        }

        if (!string.IsNullOrWhiteSpace(initialUrl) &&
            !Uri.TryCreate(initialUrl.Trim(), UriKind.Absolute, out _))
        {
            sw.Stop();
            return BuildLaunchManagedFailure(opId, "launch", OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT,
                dispatched: false, sw.Elapsed.TotalMilliseconds, $"initialUrl 格式无效：'{initialUrl}'。");
        }

        if (!ActInputNormalizerAndRouter.TryResolveManagedBrowserExecutable(executablePath, out string resolvedExePath, out ErrorCode exeErr, out string exeDetail))
        {
            sw.Stop();
            return BuildLaunchManagedFailure(opId, "launch", OperationStatus.Rejected, exeErr,
                dispatched: false, sw.Elapsed.TotalMilliseconds, exeDetail);
        }

        string exeName = Path.GetFileName(resolvedExePath);
        AuthorizationScope exeScope = _policy.GetScopeWithMatchDetails(
            resolvedExePath,
            exeName,
            out _,
            out _,
            out _,
            out bool matchedExplicitPathRule);
        if (exeScope != AuthorizationScope.ReadWrite)
        {
            sw.Stop();
            return BuildLaunchManagedFailure(opId, "launch", OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED,
                dispatched: false, sw.Elapsed.TotalMilliseconds,
                $"Default-Deny 策略拒绝启动托管浏览器 '{exeName}'：策略作用域为 {exeScope}（必须显式授权为 ReadWrite）。");
        }

        ExecutableTrustDecision trustDecision = ExecutableTrustValidator.ValidateManagedBrowserExecutable(
            resolvedExePath,
            requireStandardInstallLocation: !matchedExplicitPathRule);
        if (!trustDecision.IsTrusted)
        {
            sw.Stop();
            return BuildLaunchManagedFailure(opId, "launch", OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED,
                dispatched: false, sw.Elapsed.TotalMilliseconds,
                $"托管浏览器可执行文件信任校验失败：{trustDecision.Reason}");
        }

        string trustedExePath = trustDecision.NormalizedPath;
        bool launchGateAcquired = false;
        try
        {
            try
            {
                launchGateAcquired = await _actExecutionGate.WaitAsync(effectiveTimeoutMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                launchGateAcquired = false;
            }

            if (!launchGateAcquired)
            {
                sw.Stop();
                return BuildLaunchManagedFailure(opId, "launch", OperationStatus.Rejected, ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED,
                    dispatched: false, sw.Elapsed.TotalMilliseconds, $"等待全局写操作串行门超时 ({effectiveTimeoutMs}ms)，启动动作未派发。");
            }

            // 在全局串行门内部再次核验全局熔断状态，防止等待门锁期间已触发冻结。
            if (_circuitBreaker.IsGlobalFrozen)
            {
                sw.Stop();
                return BuildLaunchManagedFailure(opId, "launch", OperationStatus.Rejected, ErrorCode.ERR_WRITES_FROZEN,
                    dispatched: false, sw.Elapsed.TotalMilliseconds, "写操作在门锁内部复核已被全局熔断器冻结（ERR_WRITES_FROZEN），禁止启动托管浏览器。");
            }

            var launchPayload = new LaunchManagedPayload(
                ExecutablePath: trustedExePath,
                InitialUrl: string.IsNullOrWhiteSpace(initialUrl) ? null : initialUrl.Trim(),
                AllowedOrigins: cleanOrigins,
                AllowedHostPatterns: cleanHostPatterns,
                RequireSameOriginAsInitial: requireSameOriginAsInitial,
                PreferPipe: preferPipe,
                FallbackToLoopbackPort: fallbackToLoopbackPort,
                Headless: headless,
                StartupTimeoutMs: effectiveTimeoutMs,
                ExpectedPhysicalExecutablePath: trustedExePath,
                ExpectedSha256: trustDecision.FileSha256,
                RequireStandardInstallLocation: !matchedExplicitPathRule);

            string launchPayloadJson = FrameCodec.SerializePayload(launchPayload, PhantomWinJsonContext.Default.LaunchManagedPayload);
            int requestEpoch = Math.Max(1, _browserSupervisor.CurrentEpoch);
            var launchEnv = new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, opId, null, 0, requestEpoch);
            _ledger.Create(opId, launchEnv, _circuitBreaker.IsGlobalFrozen);
            _ledger.MarkAdmitted(opId, launchEnv, _circuitBreaker.IsGlobalFrozen);

            WorkerCallResult callResult;
            try
            {
                callResult = await _browserSupervisor.SendRequestAsync(
                    IpcMethod.LaunchManaged,
                    opId,
                    launchPayloadJson,
                    effectiveTimeoutMs,
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // ManagedBrowserSupervisor.SendRequestAsync 仅在 IPC 写入启动前（门锁等待/会话准备）向调用方抛出 OperationCanceledException。
                OperationEnvelope cancelEnv = new(OperationStatus.Rejected, ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED, opId, null, 0, requestEpoch);
                _ledger.Complete(opId, LedgerState.Failed, cancelEnv, dispatched: false, confirmed: false, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
                _auditLogger.Log("launch_managed", opId, null, "launch", null,
                    SanitizeNonPasswordAuditParam(launchPayload.InitialUrl ?? exeName), false,
                    nameof(OperationStatus.Rejected), nameof(ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED), sw.Elapsed.TotalMilliseconds,
                    detail: "canceledBeforeIpcDispatch");
                throw;
            }

            if (callResult.Response.Dispatched)
            {
                _ledger.MarkDispatched(opId, callResult.WorkerEpoch > 0 ? callResult.WorkerEpoch : requestEpoch, _circuitBreaker.IsGlobalFrozen);
            }

            if (!callResult.Response.Success)
            {
                return await HandleFailedLaunchCallAsync(
                    opId,
                    exeName,
                    launchPayload.InitialUrl,
                    callResult,
                    effectiveTimeoutMs,
                    sw,
                    ct).ConfigureAwait(false);
            }

            LaunchManagedResult launchResult = FrameCodec.DeserializePayload(
                callResult.Response.PayloadJson,
                PhantomWinJsonContext.Default.LaunchManagedResult);

            var record = new ManagedBrowserRecord(
                SessionId: launchResult.SessionId,
                BrowserPid: launchResult.BrowserPid,
                BrowserProcessStartTimeUtcTicks: launchResult.BrowserProcessStartTimeUtcTicks,
                ExecutablePath: trustedExePath,
                ProfileDirectory: launchResult.ProfileDirectory,
                TransportMode: launchResult.TransportMode,
                LoopbackPort: launchResult.LoopbackPort,
                AllowedOrigins: launchResult.AllowedOrigins,
                AllowedHostPatterns: launchResult.AllowedHostPatterns,
                InitialUrl: launchResult.InitialUrl,
                LaunchedAtUtc: DateTimeOffset.UtcNow);
            _managedBrowserRegistry.Register(record);

            WindowRef discoveredWindowRef = default;
            long discoveredHwnd = 0;
            bool hasWindow = false;
            bool ambiguousWindow = false;
            int discoverBudgetMs = headless ? 300 : Math.Min(6000, effectiveTimeoutMs);
            var discoverSw = Stopwatch.StartNew();

            try
            {
                while (discoverSw.ElapsedMilliseconds <= discoverBudgetMs && !ct.IsCancellationRequested)
                {
                    _registry.RefreshWindows();
                    if (_registry.TryFindActiveWindowByPid(
                            launchResult.BrowserPid,
                            launchResult.BrowserProcessStartTimeUtcTicks,
                            launchResult.ExpectedWindowBounds,
                            out WindowRef candidateRef,
                            out long candidateHwnd,
                            out ambiguousWindow))
                    {
                        discoveredWindowRef = candidateRef;
                        discoveredHwnd = candidateHwnd;
                        hasWindow = true;
                        _managedBrowserRegistry.AssociateWindow(launchResult.SessionId, candidateRef, candidateHwnd);
                        break;
                    }

                    if (headless)
                    {
                        break;
                    }

                    await Task.Delay(80, ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException)
            {
                _managedBrowserRegistry.Unregister(launchResult.SessionId);
                (bool rollbackConfirmed, bool rollbackPending, string rollbackDetail) = await TryRollbackLaunchManagedAsync(
                    launchResult.SessionId,
                    "cancel-rollback",
                    opId,
                    effectiveTimeoutMs).ConfigureAwait(false);

                (OperationStatus cancelOpStatus, LedgerState cancelLedgerState, ErrorCode cancelErr) =
                    ResolveDispatchedLaunchRollbackOutcome(rollbackConfirmed, ErrorCode.ERR_TARGET_HUNG, ErrorCode.ERR_INTERNAL);
                OperationEnvelope cancelEnv = new(cancelOpStatus, cancelErr, opId, null, 0, callResult.WorkerEpoch);
                _ledger.Complete(opId, cancelLedgerState, cancelEnv, dispatched: true, confirmed: false, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
                _auditLogger.Log("launch_managed", opId, null, "launch", null,
                    SanitizeNonPasswordAuditParam(launchResult.SessionId), false,
                    cancelOpStatus.ToString(), cancelErr.ToString(), sw.Elapsed.TotalMilliseconds,
                    detail: $"canceledDuringWindowDiscovery;rollbackConfirmed={rollbackConfirmed};rollbackPending={rollbackPending};{SanitizeAuditDetail(rollbackDetail)}");
                throw;
            }

            if (!headless && (!hasWindow || discoveredHwnd == 0))
            {
                _managedBrowserRegistry.Unregister(launchResult.SessionId);
                (bool rollbackConfirmed, _, string rollbackDetail) = await TryRollbackLaunchManagedAsync(
                    launchResult.SessionId,
                    "rollback",
                    opId,
                    effectiveTimeoutMs).ConfigureAwait(false);

                sw.Stop();
                string winFailBase = ambiguousWindow
                    ? "托管浏览器启动后存在多个匹配同矩形的顶层窗口"
                    : "托管浏览器启动后未能在超时内精确绑定唯一主窗口 HWND";
                string winFailMsg = rollbackConfirmed
                    ? $"{winFailBase}，按 fail-closed 拒绝绑定并已确认回收进程。"
                    : $"{winFailBase}，且回滚销毁未获确认（{rollbackDetail}）。";
                (OperationStatus winFailStatus, LedgerState winFailLedger, ErrorCode winFailErr) =
                    ResolveDispatchedLaunchRollbackOutcome(rollbackConfirmed, ErrorCode.ERR_STALE_WINDOW, ErrorCode.ERR_INTERNAL);
                OperationEnvelope winFailEnv = new(winFailStatus, winFailErr, opId, null, 0, callResult.WorkerEpoch);
                _ledger.Complete(opId, winFailLedger, winFailEnv, dispatched: true, confirmed: false, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
                return BuildLaunchManagedFailure(opId, "launch", winFailStatus, winFailErr,
                    dispatched: true, sw.Elapsed.TotalMilliseconds, winFailMsg);
            }

            sw.Stop();
            WindowRef? finalWindowRef = hasWindow ? discoveredWindowRef : null;
            OperationEnvelope okEnv = new(OperationStatus.Ok, ErrorCode.None, opId, finalWindowRef, 0, callResult.WorkerEpoch);
            _ledger.Complete(opId, LedgerState.Confirmed, okEnv, dispatched: true, confirmed: true, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
            _auditLogger.Log("launch_managed", opId, finalWindowRef?.Value, "launch", null,
                SanitizeNonPasswordAuditParam(launchResult.InitialUrl ?? exeName), false,
                nameof(OperationStatus.Ok), nameof(ErrorCode.None), sw.Elapsed.TotalMilliseconds,
                detail: $"sessionId={launchResult.SessionId};exe={exeName};mode={launchResult.TransportMode};mayAffectForeground={launchResult.MayAffectForeground}");

            return CompactFormatter.ToToolResult(new LaunchManagedToolResponse(
                Status: OperationStatus.Ok,
                Reason: ErrorCode.None,
                OperationId: opId,
                Mode: "launch",
                Dispatched: true,
                MayAffectForeground: launchResult.MayAffectForeground,
                CountsAgainstZeroIntrusion: launchResult.CountsAgainstZeroIntrusion,
                SessionId: launchResult.SessionId,
                WindowRef: finalWindowRef?.Value,
                ExeName: exeName,
                TransportMode: launchResult.TransportMode,
                LoopbackPort: null,
                Sessions: null,
                Detail: launchResult.Detail ?? $"托管浏览器已启动 (sessionId={launchResult.SessionId}, windowRef={finalWindowRef?.Value ?? "<headless>"})。"));
        }
        finally
        {
            if (launchGateAcquired)
            {
                _actExecutionGate.Release();
            }
        }
    }

    internal Task<CallToolResult> HandleFailedLaunchCallAsync(
        string opId,
        string exeName,
        string? initialUrl,
        WorkerCallResult callResult,
        int effectiveTimeoutMs,
        Stopwatch sw,
        CancellationToken ct) =>
        HandleFailedLaunchCallCoreAsync(opId, exeName, initialUrl, callResult, effectiveTimeoutMs, sw, ct);

    private async Task<CallToolResult> HandleFailedLaunchCallCoreAsync(
        string opId,
        string exeName,
        string? initialUrl,
        WorkerCallResult callResult,
        int effectiveTimeoutMs,
        Stopwatch sw,
        CancellationToken ct)
    {
        bool rollbackConfirmed = true;
        bool rollbackPending = false;
        string? rollbackDetail = null;
        if (callResult.Response.Dispatched && (ct.IsCancellationRequested || callResult.TimedOut))
        {
            (rollbackConfirmed, rollbackPending, rollbackDetail) = await TryRollbackLaunchManagedAsync(
                $"op:{opId}",
                "inflight-cancel-rollback",
                opId,
                effectiveTimeoutMs).ConfigureAwait(false);
        }

        if (ct.IsCancellationRequested)
        {
            (OperationStatus cancelOpStatus, LedgerState cancelLedgerState, ErrorCode cancelErr) = !callResult.Response.Dispatched
                ? (OperationStatus.Rejected, LedgerState.Failed, ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED)
                : ResolveDispatchedLaunchRollbackOutcome(
                    rollbackConfirmed,
                    ErrorCode.ERR_TARGET_HUNG,
                    rollbackPending ? ErrorCode.ERR_TARGET_HUNG : ErrorCode.ERR_INTERNAL);
            OperationEnvelope cancelEnv = new(cancelOpStatus, cancelErr, opId, null, 0, callResult.WorkerEpoch);
            _ledger.Complete(opId, cancelLedgerState, cancelEnv, dispatched: callResult.Response.Dispatched, confirmed: false, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
            _auditLogger.Log("launch_managed", opId, null, "launch", null,
                SanitizeNonPasswordAuditParam(initialUrl ?? exeName), false,
                cancelOpStatus.ToString(), cancelErr.ToString(), sw.Elapsed.TotalMilliseconds,
                detail: $"canceledDuringWait;dispatched={callResult.Response.Dispatched};rollbackConfirmed={rollbackConfirmed};rollbackPending={rollbackPending};{SanitizeAuditDetail(rollbackDetail ?? string.Empty)}");
            ct.ThrowIfCancellationRequested();
        }

        sw.Stop();
        ErrorCode err = callResult.Response.Error != ErrorCode.None
            ? callResult.Response.Error
            : ErrorCode.ERR_INTERNAL;
        if (callResult.Response.Dispatched && err == ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED)
        {
            err = ErrorCode.ERR_TARGET_HUNG;
        }

        OperationStatus failStatus;
        LedgerState failLedger;
        if (callResult.Response.Dispatched && callResult.TimedOut)
        {
            (failStatus, failLedger, err) = ResolveDispatchedLaunchRollbackOutcome(
                rollbackConfirmed,
                ErrorCode.ERR_TARGET_HUNG,
                ErrorCode.ERR_TARGET_HUNG);
        }
        else
        {
            failStatus = err is ErrorCode.ERR_NOT_AUTHORIZED
                or ErrorCode.ERR_INVALID_ARGUMENT
                or ErrorCode.ERR_UNSUPPORTED_BACKGROUND
                or ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED
                ? OperationStatus.Rejected
                : callResult.Response.Dispatched
                    ? OperationStatus.UnknownOutcome
                    : OperationStatus.Failed;
            failLedger = failStatus == OperationStatus.UnknownOutcome ? LedgerState.Unknown : LedgerState.Failed;
        }

        string failMsg = callResult.Response.ErrorMessage ?? "启动托管浏览器失败。";
        if (rollbackDetail is not null)
        {
            failMsg = $"{failMsg}（回滚结果: {rollbackDetail}）";
        }

        OperationEnvelope failEnv = new(failStatus, err, opId, null, 0, callResult.WorkerEpoch);
        _ledger.Complete(
            opId,
            failLedger,
            failEnv,
            callResult.Response.Dispatched,
            confirmed: false,
            guardEvents: null,
            _circuitBreaker.IsGlobalFrozen);
        _auditLogger.Log("launch_managed", opId, null, "launch", null,
            SanitizeNonPasswordAuditParam(initialUrl ?? exeName), false,
            failStatus.ToString(), err.ToString(), sw.Elapsed.TotalMilliseconds,
            detail: $"dispatched={callResult.Response.Dispatched};timedOut={callResult.TimedOut};rollbackConfirmed={rollbackConfirmed};rollbackPending={rollbackPending};{SanitizeAuditDetail(failMsg)}");
        return BuildLaunchManagedFailure(opId, "launch", failStatus, err, callResult.Response.Dispatched, sw.Elapsed.TotalMilliseconds, failMsg);
    }

    internal static (OperationStatus Status, LedgerState Ledger, ErrorCode Reason) ResolveDispatchedLaunchRollbackOutcome(
        bool rollbackConfirmed,
        ErrorCode confirmedError,
        ErrorCode unconfirmedError = ErrorCode.ERR_TARGET_HUNG) =>
        rollbackConfirmed
            ? (OperationStatus.Rejected, LedgerState.Failed, confirmedError)
            : (OperationStatus.UnknownOutcome, LedgerState.Unknown, unconfirmedError);

    private async Task<(bool RollbackConfirmed, bool RollbackPending, string RollbackDetail)> TryRollbackLaunchManagedAsync(
        string targetOrOpId,
        string rollbackSuffix,
        string parentOpId,
        int timeoutMs)
    {
        int rollbackTimeoutMs = Math.Clamp(timeoutMs, 1000, 5000);
        try
        {
            string rollbackJson = FrameCodec.SerializePayload(
                new CloseManagedPayload(targetOrOpId),
                PhantomWinJsonContext.Default.CloseManagedPayload);
            WorkerCallResult rollbackCall = await _browserSupervisor.SendRequestAsync(
                IpcMethod.CloseManaged,
                $"{parentOpId}:{rollbackSuffix}",
                rollbackJson,
                rollbackTimeoutMs,
                CancellationToken.None).ConfigureAwait(false);

            if (rollbackCall.Response.Success)
            {
                CloseManagedResult closed = FrameCodec.DeserializePayload(
                    rollbackCall.Response.PayloadJson,
                    PhantomWinJsonContext.Default.CloseManagedResult);
                if (closed.Closed)
                {
                    _auditLogger.Log("launch_managed", parentOpId, null, $"launch-rollback:{rollbackSuffix}", null,
                        SanitizeNonPasswordAuditParam(closed.SessionId), false,
                        nameof(OperationStatus.Ok), nameof(ErrorCode.None), 0,
                        detail: $"rollbackConfirmed=true;rollbackPending=false;sessionId={closed.SessionId}");
                    return (true, false, closed.Detail ?? $"已确认回滚销毁 '{closed.SessionId}'。");
                }

                string pendingDetail = SanitizeAuditDetail(closed.Detail ?? $"已登记在途取消 '{targetOrOpId}'，实际销毁尚未确认。") ?? "pending_cancel";
                _auditLogger.Log("launch_managed", parentOpId, null, $"launch-rollback:{rollbackSuffix}", null,
                    SanitizeNonPasswordAuditParam(targetOrOpId), false,
                    nameof(OperationStatus.UnknownOutcome), nameof(ErrorCode.ERR_TARGET_HUNG), 0,
                    detail: $"rollbackConfirmed=false;rollbackPending=true;{pendingDetail}");
                return (false, true, pendingDetail);
            }
            else if (rollbackCall.Response.Error == ErrorCode.ERR_WINDOW_NOT_FOUND)
            {
                _auditLogger.Log("launch_managed", parentOpId, null, $"launch-rollback:{rollbackSuffix}", null,
                    SanitizeNonPasswordAuditParam(targetOrOpId), false,
                    nameof(OperationStatus.Ok), nameof(ErrorCode.ERR_WINDOW_NOT_FOUND), 0,
                    detail: $"rollbackConfirmed=true;rollbackPending=false;alreadyGone={targetOrOpId}");
                return (true, false, rollbackCall.Response.ErrorMessage ?? $"目标 '{targetOrOpId}' 已不存在。");
            }

            string failReason = SanitizeAuditDetail(rollbackCall.Response.ErrorMessage ?? $"回滚关闭 '{targetOrOpId}' 返回失败 ({rollbackCall.Response.Error})。") ?? $"rollback_failed:{rollbackCall.Response.Error}";
            _auditLogger.Log("launch_managed", parentOpId, null, $"launch-rollback:{rollbackSuffix}", null,
                SanitizeNonPasswordAuditParam(targetOrOpId), false,
                nameof(OperationStatus.UnknownOutcome), rollbackCall.Response.Error.ToString(), 0,
                detail: $"rollbackConfirmed=false;rollbackPending=false;{failReason}");
            return (false, false, failReason);
        }
        catch (Exception ex)
        {
            string exDetail = SanitizeAuditDetail(ex.Message) ?? "rollback_exception";
            _auditLogger.Log("launch_managed", parentOpId, null, $"launch-rollback:{rollbackSuffix}", null,
                SanitizeNonPasswordAuditParam(targetOrOpId), false,
                nameof(OperationStatus.UnknownOutcome), nameof(ErrorCode.ERR_INTERNAL), 0,
                detail: $"rollbackConfirmed=false;rollbackPending=false;{exDetail}");
            return (false, false, exDetail);
        }
    }

    private async Task<(CallToolResult ToolResult, ActToolResponse Dto)> ExecuteActTier3ChromiumCdpAsync(
        string opId,
        WindowRef wref,
        WindowIdentity identity,
        AuthorizedWindowInfo winInfo,
        ManagedBrowserRecord managedRecord,
        ActionKind parsedAction,
        string? elementRef,
        string? value,
        string? expect,
        string? confirmToken,
        string? frameId,
        FramePx? framePoint,
        string? textMode,
        string? cssSelector,
        string? targetUrl,
        string actionParametersHash,
        string requestDigest,
        string? reservedIdempotencyKey,
        int effectiveTimeoutMs,
        Stopwatch sw,
        Action<bool> setCommittedOrReleasedKey,
        Action<IDisposable?> setGuardScope,
        Action<bool> setScopeTransferred,
        CancellationToken ct)
    {
        const string tierName = ExecutionTiers.Tier3ChromiumCdp;

        if (parsedAction is not (ActionKind.Click or ActionKind.Invoke or ActionKind.SetText))
        {
            sw.Stop();
            ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
            setCommittedOrReleasedKey(released);
            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                sw.Elapsed.TotalMilliseconds, $"Tier3-ChromiumCDP 不支持动作 '{parsedAction}'，仅支持 Click / Invoke / SetText。", tier: tierName);
        }

        if (managedRecord.AssociatedHwnd == 0 || managedRecord.AssociatedHwnd != identity.Hwnd)
        {
            sw.Stop();
            ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
            setCommittedOrReleasedKey(released);
            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_STALE_WINDOW,
                sw.Elapsed.TotalMilliseconds, "受管浏览器会话尚未精确绑定目标窗口 HWND 或目标句柄已漂移，按 fail-closed 拒绝执行。", tier: tierName);
        }

        if (!string.IsNullOrWhiteSpace(targetUrl) && parsedAction != ActionKind.Invoke)
        {
            sw.Stop();
            ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
            setCommittedOrReleasedKey(released);
            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, "Tier3-ChromiumCDP 携带 targetUrl 执行导航时 action 必须为 Invoke。", tier: tierName);
        }

        if (!string.IsNullOrWhiteSpace(elementRef) ||
            ((cssSelector is not null ? 1 : 0) + (targetUrl is not null ? 1 : 0) > 1) ||
            ((cssSelector is not null || targetUrl is not null) && (framePoint.HasValue || frameId is not null)))
        {
            sw.Stop();
            ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
            setCommittedOrReleasedKey(released);
            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, "Tier3-ChromiumCDP 不可混用 targetUrl、cssSelector、frameId/frameX/frameY 或 elementRef。", tier: tierName);
        }

        CachedObservedFrame? cachedFrame = null;
        ScreenPx? clickScreenPoint = null;

        if (framePoint.HasValue || parsedAction == ActionKind.Click)
        {
            if (framePoint.HasValue)
            {
                if (!TryValidateCachedFrameForAct(
                        wref,
                        identity,
                        frameId,
                        framePoint.Value,
                        out cachedFrame,
                        out ScreenPx resolvedPt,
                        out ErrorCode frameErr,
                        out string frameDetail) ||
                    cachedFrame is null)
                {
                    sw.Stop();
                    ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
                    setCommittedOrReleasedKey(released);
                    return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, frameErr,
                        sw.Elapsed.TotalMilliseconds, frameDetail, tier: tierName);
                }

                clickScreenPoint = resolvedPt;
            }
            else if (string.IsNullOrWhiteSpace(cssSelector) && string.IsNullOrWhiteSpace(targetUrl))
            {
                sw.Stop();
                ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
                setCommittedOrReleasedKey(released);
                return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_FRAME_STALE,
                    sw.Elapsed.TotalMilliseconds, "Chromium CDP Click 操作必须提供 (frameId + frameX + frameY)、cssSelector 或 targetUrl。", tier: tierName);
            }
        }
        else if (string.IsNullOrWhiteSpace(cssSelector) && string.IsNullOrWhiteSpace(targetUrl))
        {
            sw.Stop();
            ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
            setCommittedOrReleasedKey(released);
            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, $"Tier3-ChromiumCDP 动作 '{parsedAction}' 必须提供 (frameId + frameX + frameY)、cssSelector 或 targetUrl。", tier: tierName);
        }

        var admissionKey = new AdmissionKey(
            WindowFramework.Chromium,
            "Browser",
            parsedAction,
            winInfo.State,
            winInfo.ExeName,
            winInfo.ExeVersion);

        if (CheckEffectiveAdmissionState(admissionKey, tierName, parsedAction, isManagedBrowser: true) == AdmissionState.Rejected)
        {
            sw.Stop();
            ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
            setCommittedOrReleasedKey(released);
            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                sw.Elapsed.TotalMilliseconds, $"组合 ({WindowFramework.Chromium}/Browser/{parsedAction}/{winInfo.State}) 在学习黑名单中被标为高风险/不稳定，禁止继续执行。",
                tier: tierName);
        }

        // 先执行只读 DOM/URL 预检探针，再触发 ConfirmToken 签发/核销，避免非关键字选择器或坐标点击绕过真实 DOM 文本确认。
        var preflightPayload = new ManagedBrowserActionPayload(
            SessionId: managedRecord.SessionId,
            Target: identity,
            Action: parsedAction,
            TextValue: null,
            TextMode: textMode,
            CssSelector: cssSelector,
            TargetUrl: targetUrl,
            FrameGeometry: cachedFrame?.Geometry,
            FramePoint: framePoint,
            ScreenPoint: clickScreenPoint,
            ExpectCondition: null,
            MainWindowHwnd: identity.Hwnd,
            PreflightInspectOnly: true);

        string preflightJson = FrameCodec.SerializePayload(preflightPayload, PhantomWinJsonContext.Default.ManagedBrowserActionPayload);
        WorkerCallResult preflightCall;
        try
        {
            preflightCall = await _browserSupervisor.SendRequestAsync(
                IpcMethod.ExecuteBrowserAction,
                $"{opId}:pre",
                preflightJson,
                effectiveTimeoutMs,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
            setCommittedOrReleasedKey(released);
            throw;
        }

        if (!preflightCall.Response.Success)
        {
            sw.Stop();
            ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
            setCommittedOrReleasedKey(released);
            ErrorCode preIpcErr = preflightCall.Response.Error != ErrorCode.None
                ? preflightCall.Response.Error
                : ErrorCode.ERR_STALE_TARGET;
            if (preIpcErr == ErrorCode.ERR_STALE_WINDOW)
            {
                _snapshotCache.Invalidate(wref);
                _frameCache.Invalidate(wref);
            }
            else if (preIpcErr == ErrorCode.ERR_FRAME_STALE || preflightCall.Response.LatestGeometryVersion > 0)
            {
                int wgcEpoch = ResolveVisualWorkerEpoch(cachedFrame);
                _frameCache.InvalidateStaleOrUpdateMaxGeometryVersion(
                    wref,
                    identity.Generation,
                    wgcEpoch,
                    preflightCall.Response.LatestGeometryVersion);
            }

            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value,
                false, preIpcErr, sw.Elapsed.TotalMilliseconds,
                preflightCall.Response.ErrorMessage ?? "Tier3 只读预检通信失败。", tier: tierName);
        }

        OperationResult? preflightResult = !string.IsNullOrWhiteSpace(preflightCall.Response.PayloadJson)
            ? FrameCodec.DeserializePayload(preflightCall.Response.PayloadJson, PhantomWinJsonContext.Default.OperationResult)
            : null;
        if (preflightResult is null || preflightResult.Envelope.Status != OperationStatus.Ok)
        {
            sw.Stop();
            ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
            setCommittedOrReleasedKey(released);
            ErrorCode preErr = preflightResult is not null && preflightResult.Envelope.Reason != ErrorCode.None
                ? preflightResult.Envelope.Reason
                : ErrorCode.ERR_STALE_TARGET;
            if (preErr == ErrorCode.ERR_STALE_WINDOW)
            {
                _snapshotCache.Invalidate(wref);
                _frameCache.Invalidate(wref);
            }
            else if (preErr == ErrorCode.ERR_FRAME_STALE)
            {
                int wgcEpoch = ResolveVisualWorkerEpoch(cachedFrame);
                _frameCache.InvalidateStaleOrUpdateMaxGeometryVersion(
                    wref,
                    identity.Generation,
                    wgcEpoch,
                    latestGeometryVersion: 0);
            }

            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value,
                isSensitivePassword: preErr == ErrorCode.ERR_SENSITIVE_TARGET, preErr, sw.Elapsed.TotalMilliseconds,
                preflightResult?.Postcondition ?? "Tier3 只读预检未通过。", tier: tierName);
        }

        if (preflightResult.Candidates is not [ObservedElement probedEl])
        {
            sw.Stop();
            ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
            setCommittedOrReleasedKey(released);
            ErrorCode candErr = preflightResult.Candidates is { Count: > 1 }
                ? ErrorCode.ERR_AMBIGUOUS_TARGET
                : ErrorCode.ERR_STALE_TARGET;
            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value,
                false, candErr, sw.Elapsed.TotalMilliseconds,
                candErr == ErrorCode.ERR_AMBIGUOUS_TARGET
                    ? "Tier3 只读预检命中多个候选目标，拒绝歧义派发。"
                    : "Tier3 只读预检未返回唯一目标候选，拒绝派发。", tier: tierName);
        }

        string fallbackLabel = cssSelector ?? targetUrl ?? $"frame:{frameId}";
        string realDomLabel = probedEl.Fingerprint.Name ?? string.Empty;
        string targetLabel = !string.IsNullOrWhiteSpace(realDomLabel) ? realDomLabel : fallbackLabel;
        string confirmInspectionText = string.Join(" ", new[]
        {
            realDomLabel,
            fallbackLabel,
            probedEl.SafeValuePreview ?? string.Empty
        }.Where(s => !string.IsNullOrWhiteSpace(s)));

        if (_policy.RequiresConfirmation(confirmInspectionText, winInfo.ConfirmKeywords))
        {
            int tokenEpoch = Math.Max(0, _browserSupervisor.CurrentEpoch);
            string fpHash = ActInputNormalizerAndRouter.ComputeSha256Hex($"{identity.Generation}|cdp|{managedRecord.SessionId}|{probedEl.Fingerprint.ControlType}|{probedEl.Fingerprint.AutomationId}|{realDomLabel}|{probedEl.Fingerprint.AncestorPathHash ?? fallbackLabel}");
            string displayLabel = targetLabel.Length > 200 ? string.Concat(targetLabel.AsSpan(0, 200), "...") : targetLabel;
            if (string.IsNullOrWhiteSpace(confirmToken))
            {
                string issuedToken = _confirmTokens.IssueToken(
                    wref,
                    default,
                    parsedAction,
                    targetLabel,
                    identity.Generation,
                    tokenEpoch,
                    fpHash,
                    actionParametersHash);
                sw.Stop();
                ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
                setCommittedOrReleasedKey(released);
                return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_CONFIRMATION_REQUIRED,
                    sw.Elapsed.TotalMilliseconds, $"目标 '{displayLabel}' 命中高危确认关键词，请携带 confirmToken 确认执行。", issuedToken, tier: tierName);
            }

            if (!_confirmTokens.TryConsumeToken(
                    confirmToken,
                    wref,
                    default,
                    parsedAction,
                    targetLabel,
                    identity.Generation,
                    tokenEpoch,
                    fpHash,
                    actionParametersHash,
                    out string? tokenErr))
            {
                sw.Stop();
                ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
                setCommittedOrReleasedKey(released);
                return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_CONFIRMATION_REQUIRED,
                    sw.Elapsed.TotalMilliseconds, tokenErr ?? "确认令牌无效或已过期。", tier: tierName);
            }
        }

        if (!_circuitBreaker.IsToolAllowed("act", wref, out ErrorCode preDispatchBreakerErr))
        {
            sw.Stop();
            ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
            setCommittedOrReleasedKey(released);
            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, preDispatchBreakerErr,
                sw.Elapsed.TotalMilliseconds, "写操作在派发前已被两级熔断器冻结（ERR_WRITES_FROZEN）。", tier: tierName);
        }

        if (CheckEffectiveAdmissionState(admissionKey, tierName, parsedAction, isManagedBrowser: true) == AdmissionState.Rejected)
        {
            sw.Stop();
            ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
            setCommittedOrReleasedKey(released);
            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                sw.Elapsed.TotalMilliseconds, $"组合 ({WindowFramework.Chromium}/Browser/{parsedAction}/{winInfo.State}) 在派发前复核命中学习黑名单，禁止继续执行。",
                tier: tierName);
        }

        int dispatchEpoch = Math.Max(1, _browserSupervisor.CurrentEpoch);

        var initialEnvelope = new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, opId, wref, identity.Generation, dispatchEpoch);
        _ledger.Create(opId, initialEnvelope, _circuitBreaker.IsGlobalFrozen);
        _ledger.MarkAdmitted(opId, initialEnvelope, _circuitBreaker.IsGlobalFrozen);

        HashSet<long> preExistingProcessHwnds = WindowIdentityResolver.EnumerateProcessTopLevelHwnds(identity.Pid, identity.ContentPid);
        IDisposable? guardScope = _guardMonitor.BeginObservation(opId, identity, allowTargetProcessInternalFocus: true);
        setGuardScope(guardScope);
        _ledger.MarkDispatched(opId, dispatchEpoch, _circuitBreaker.IsGlobalFrozen);
        if (reservedIdempotencyKey is not null)
        {
            _ledger.MarkIdempotencyDispatched(reservedIdempotencyKey, opId, requestDigest);
        }

        var cdpPayload = new ManagedBrowserActionPayload(
            SessionId: managedRecord.SessionId,
            Target: identity,
            Action: parsedAction,
            TextValue: value,
            TextMode: textMode,
            CssSelector: cssSelector,
            TargetUrl: targetUrl,
            FrameGeometry: cachedFrame?.Geometry,
            FramePoint: framePoint,
            ScreenPoint: clickScreenPoint,
            ExpectCondition: expect,
            MainWindowHwnd: identity.Hwnd,
            PreflightInspectOnly: false,
            ExpectedTargetFingerprint: probedEl?.Fingerprint.AncestorPathHash);

        string payloadJson = FrameCodec.SerializePayload(cdpPayload, PhantomWinJsonContext.Default.ManagedBrowserActionPayload);
        WorkerCallResult callResult;
        try
        {
            callResult = await _browserSupervisor.SendRequestAsync(
                IpcMethod.ExecuteBrowserAction,
                opId,
                payloadJson,
                effectiveTimeoutMs,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            ReleaseReservedKeyWithOutcome(reservedIdempotencyKey, opId, out bool released);
            setCommittedOrReleasedKey(released);
            OperationEnvelope cancelEnv = new(OperationStatus.Rejected, ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED, opId, wref, identity.Generation, dispatchEpoch);
            _ledger.Complete(opId, LedgerState.Failed, cancelEnv, dispatched: false, confirmed: false, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
            throw;
        }

        bool committedOrReleasedLocal = false;
        int? preCachedFrameEpoch = cachedFrame?.WorkerEpoch > 0 ? cachedFrame.WorkerEpoch : null;
        (CallToolResult ToolResult, ActToolResponse Dto) finalized = await FinalizeDispatchedActAsync(
            callResult,
            opId,
            wref,
            identity,
            parsedAction,
            elementRef,
            value,
            admissionKey,
            tierName,
            dispatchEpoch,
            requestDigest,
            reservedIdempotencyKey,
            guardScope,
            sw,
            preExistingProcessHwnds,
            invalidateFramesOnEpochTimeout: cachedFrame is not null || framePoint.HasValue,
            state => committedOrReleasedLocal = state,
            setScopeTransferred,
            overrideFrameEpoch: preCachedFrameEpoch).ConfigureAwait(false);
        setCommittedOrReleasedKey(committedOrReleasedLocal);
        return finalized;
    }

    private CallToolResult BuildLaunchManagedFailure(
        string opId,
        string mode,
        OperationStatus status,
        ErrorCode error,
        bool dispatched,
        double durationMs,
        string detail,
        string? sessionId = null)
    {
        string safeDetail = SanitizeMcpDiagnosticText(detail);
        _auditLogger.Log("launch_managed", opId, null, mode, null, SanitizeNonPasswordAuditParam(sessionId), false,
            status.ToString(), error.ToString(), durationMs, SanitizeAuditDetail(safeDetail));
        return CompactFormatter.ToToolResult(new LaunchManagedToolResponse(
            Status: status,
            Reason: error,
            OperationId: opId,
            Mode: mode,
            Dispatched: dispatched,
            MayAffectForeground: mode == "launch",
            CountsAgainstZeroIntrusion: false,
            SessionId: sessionId,
            WindowRef: null,
            ExeName: null,
            TransportMode: null,
            LoopbackPort: null,
            Sessions: null,
            Detail: safeDetail));
    }

    private void ReleaseReservedKeyWithOutcome(string? reservedKey, string opId, out bool committedOrReleasedKey)
    {
        committedOrReleasedKey = false;
        ReleaseReservedKeyIfNeeded(reservedKey, opId, ref committedOrReleasedKey);
    }
}
