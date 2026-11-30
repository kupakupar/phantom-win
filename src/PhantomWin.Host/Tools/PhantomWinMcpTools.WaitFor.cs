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
    [McpServerTool(Name = "wait_for", ReadOnly = true, UseStructuredContent = true)]
    [Description("后台短片轮询等待授权窗口满足指定条件（ElementExists / ElementGone / PropertyEquals / TextContains / WindowClosed）。")]
    public async Task<CallToolResult> WaitForAsync(
        [Description("目标窗口的不透明引用标识（windowRef）。")] string windowRef,
        [Description("等待条件：ElementExists / ElementGone / PropertyEquals / TextContains / WindowClosed。")] string condition,
        [Description("元素匹配关键词、AutomationId、ControlType 或属性表达式（可选）。")] string? queryOrProperty = null,
        [Description("期望匹配的文本或属性值（可选）。")] string? expectedValue = null,
        [Description("等待超时毫秒数（默认 3000）。")] int timeoutMs = DefaultWaitTimeoutMs,
        CancellationToken ct = default)
    {
        (CallToolResult result, _) = await ExecuteWaitForCoreAsync(
            windowRef,
            condition,
            queryOrProperty,
            expectedValue,
            timeoutMs,
            ct).ConfigureAwait(false);
        return result;
    }

    internal async Task<(CallToolResult ToolResult, WaitForToolResponse Dto)> ExecuteWaitForCoreAsync(
        string windowRef,
        string condition,
        string? queryOrProperty = null,
        string? expectedValue = null,
        int timeoutMs = DefaultWaitTimeoutMs,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        string opId = NextOperationId("wait");

        if (string.IsNullOrWhiteSpace(windowRef) ||
            !ActInputNormalizerAndRouter.TryParseEnumStrict(condition, out WaitConditionKind parsedCondition))
        {
            sw.Stop();
            return BuildWaitFailureTuple(opId, string.IsNullOrWhiteSpace(windowRef) ? null : new WindowRef(windowRef.Trim()),
                OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT, sw.Elapsed.TotalMilliseconds,
                $"参数无效：windowRef='{windowRef}', condition='{condition}'。");
        }

        if (parsedCondition == WaitConditionKind.TextContains &&
            string.IsNullOrEmpty(expectedValue) &&
            string.IsNullOrEmpty(queryOrProperty))
        {
            sw.Stop();
            return BuildWaitFailureTuple(opId, new WindowRef(windowRef.Trim()),
                OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT, sw.Elapsed.TotalMilliseconds,
                "WaitConditionKind.TextContains 必须指定 queryOrProperty 或 expectedValue。");
        }

        if (parsedCondition == WaitConditionKind.PropertyEquals && string.IsNullOrWhiteSpace(queryOrProperty))
        {
            sw.Stop();
            return BuildWaitFailureTuple(opId, new WindowRef(windowRef.Trim()),
                OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT, sw.Elapsed.TotalMilliseconds,
                "WaitConditionKind.PropertyEquals 必须指定属性名称（queryOrProperty）。");
        }

        var wref = new WindowRef(windowRef.Trim());
        if (!_registry.TryResolveAuthorized(wref, _policy, out WindowIdentity? identity, out AuthorizedWindowInfo? winInfo, out ErrorCode resolveErr) ||
            identity is null ||
            winInfo is null)
        {
            sw.Stop();
            return BuildWaitFailureTuple(opId, wref, OperationStatus.Rejected, resolveErr, sw.Elapsed.TotalMilliseconds, "窗口不存在或已失效。");
        }

        if (winInfo.AuthorizedScope == AuthorizationScope.Denied)
        {
            sw.Stop();
            return BuildWaitFailureTuple(opId, wref, OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED,
                sw.Elapsed.TotalMilliseconds, $"进程 '{winInfo.ExeName}' 未被授权访问。");
        }

        int effectiveWaitMs = Math.Clamp(timeoutMs >= 0 ? timeoutMs : DefaultWaitTimeoutMs, 0, 60000);
        var waitEnv = new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, opId, wref, identity.Generation, _supervisor.CurrentEpoch);
        _ledger.Create(opId, waitEnv, _circuitBreaker.IsGlobalFrozen);

        WaitForResult? latestResult = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            if (!_registry.TryResolveAuthorized(wref, _policy, out WindowIdentity? liveIdentity, out AuthorizedWindowInfo? liveWinInfo, out ErrorCode liveErr) ||
                liveIdentity is null ||
                liveWinInfo is null)
            {
                if (parsedCondition == WaitConditionKind.WindowClosed &&
                    liveErr is ErrorCode.ERR_STALE_WINDOW or ErrorCode.ERR_WINDOW_NOT_FOUND &&
                    !WindowIdentityResolver.IsWindowValid(identity.Hwnd))
                {
                    sw.Stop();
                    var closedResult = new WaitForResult(true, sw.Elapsed.TotalMilliseconds, null, "窗口已关闭或句柄已失效。");
                    OperationEnvelope okEnv = waitEnv with { WorkerEpoch = _supervisor.CurrentEpoch };
                    _ledger.Complete(opId, LedgerState.Confirmed, okEnv, dispatched: true, confirmed: true, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
                    _auditLogger.Log("wait_for", opId, wref.Value, parsedCondition.ToString(), null,
                        SanitizeNonPasswordAuditParam(expectedValue), false,
                        nameof(OperationStatus.Ok), nameof(ErrorCode.None), sw.Elapsed.TotalMilliseconds, "matched=True");
                    var closedDto = new WaitForToolResponse(OperationStatus.Ok, ErrorCode.None, opId, wref, closedResult);
                    return (CompactFormatter.ToToolResult(closedDto), closedDto);
                }

                sw.Stop();
                OperationEnvelope revokedEnv = waitEnv with { Status = OperationStatus.Rejected, Reason = liveErr, WorkerEpoch = _supervisor.CurrentEpoch };
                _ledger.Complete(opId, LedgerState.Failed, revokedEnv, dispatched: false, confirmed: false, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
                return BuildWaitFailureTuple(opId, wref, OperationStatus.Rejected, liveErr, sw.Elapsed.TotalMilliseconds, "等待期间目标窗口已失效或被移除。");
            }

            if (liveWinInfo.AuthorizedScope == AuthorizationScope.Denied)
            {
                sw.Stop();
                OperationEnvelope deniedEnv = waitEnv with { Status = OperationStatus.Rejected, Reason = ErrorCode.ERR_NOT_AUTHORIZED, WorkerEpoch = _supervisor.CurrentEpoch };
                _ledger.Complete(opId, LedgerState.Failed, deniedEnv, dispatched: false, confirmed: false, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
                return BuildWaitFailureTuple(opId, wref, OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED, sw.Elapsed.TotalMilliseconds, $"等待期间进程 '{liveWinInfo.ExeName}' 授权已被撤销。");
            }

            identity = liveIdentity;

            if (parsedCondition == WaitConditionKind.WindowClosed)
            {
                latestResult = new WaitForResult(false, sw.Elapsed.TotalMilliseconds, null, "窗口仍处于打开状态。");
            }
            else
            {
                var stepPayload = new WaitForPayload(identity, parsedCondition, queryOrProperty, expectedValue, TimeoutMs: 0);
                string payloadJson = FrameCodec.SerializePayload(stepPayload, PhantomWinJsonContext.Default.WaitForPayload);
                int rawRemainingBudgetMs = effectiveWaitMs - (int)sw.ElapsedMilliseconds;
                if (latestResult is not null && rawRemainingBudgetMs <= 0)
                {
                    break;
                }

                int remainingSliceBudgetMs = Math.Max(1, rawRemainingBudgetMs);
                int sliceTimeoutMs = Math.Clamp(remainingSliceBudgetMs + 500, 1000, DefaultActTimeoutMs);

                WorkerCallResult callResult = await _supervisor.SendRequestAsync(
                    IpcMethod.WaitFor,
                    opId,
                    payloadJson,
                    writeLockTarget: null,
                    timeoutMs: sliceTimeoutMs,
                    ct: ct).ConfigureAwait(false);

                if (!callResult.Response.Success)
                {
                    sw.Stop();
                    OperationStatus failStatus = OperationStatus.Failed;
                    ErrorCode err = callResult.Response.Error != ErrorCode.None ? callResult.Response.Error : ErrorCode.ERR_INTERNAL;
                    LedgerState failLedger = LedgerState.Failed;
                    OperationEnvelope failEnv = waitEnv with { Status = failStatus, Reason = err, WorkerEpoch = callResult.WorkerEpoch };
                    _ledger.Complete(opId, failLedger, failEnv, callResult.Response.Dispatched, confirmed: false, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
                    _auditLogger.Log("wait_for", opId, wref.Value, parsedCondition.ToString(), null,
                        SanitizeNonPasswordAuditParam(expectedValue), false,
                        failStatus.ToString(), err.ToString(), sw.Elapsed.TotalMilliseconds, SanitizeAuditDetail(callResult.Response.ErrorMessage));

                    var errDto = new WaitForToolResponse(
                        Status: failStatus,
                        Reason: err,
                        OperationId: opId,
                        WindowRef: wref,
                        Result: new WaitForResult(false, sw.Elapsed.TotalMilliseconds, null, callResult.Response.ErrorMessage));
                    return (CompactFormatter.ToToolResult(errDto), errDto);
                }

                WaitForResult sliceResult = FrameCodec.DeserializePayload(
                    callResult.Response.PayloadJson,
                    PhantomWinJsonContext.Default.WaitForResult);

                if (sliceResult.Matched)
                {
                    sw.Stop();
                    if (!string.IsNullOrWhiteSpace(sliceResult.SnapshotId) &&
                        sliceResult.SnapshotId.StartsWith('s') &&
                        int.TryParse(sliceResult.SnapshotId.AsSpan(1), out int matchedSeq) &&
                        matchedSeq > 0)
                    {
                        _supervisor.RecordObservedSnapshotSeq(matchedSeq);
                    }

                    WaitForResult matchedResult = sliceResult with { ElapsedMs = sw.Elapsed.TotalMilliseconds };
                    OperationEnvelope okEnv = waitEnv with { WorkerEpoch = callResult.WorkerEpoch };
                    _ledger.Complete(opId, LedgerState.Confirmed, okEnv, dispatched: true, confirmed: true, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
                    _auditLogger.Log("wait_for", opId, wref.Value, parsedCondition.ToString(), null,
                        SanitizeNonPasswordAuditParam(expectedValue), false,
                        nameof(OperationStatus.Ok), nameof(ErrorCode.None), sw.Elapsed.TotalMilliseconds, "matched=True");

                    var matchedDto = new WaitForToolResponse(
                        Status: OperationStatus.Ok,
                        Reason: ErrorCode.None,
                        OperationId: opId,
                        WindowRef: wref,
                        Result: matchedResult);
                    return (CompactFormatter.ToToolResult(matchedDto), matchedDto);
                }

                latestResult = sliceResult;
            }

            long remainingMs = effectiveWaitMs - sw.ElapsedMilliseconds;
            if (remainingMs <= 0)
            {
                break;
            }

            int delayMs = (int)Math.Min(50, remainingMs);
            if (delayMs > 0)
            {
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }

        sw.Stop();
        WaitForResult finalWaitResult = (latestResult ?? new WaitForResult(false, sw.Elapsed.TotalMilliseconds, null, "等待条件超时未满足。")) with
        {
            Matched = false,
            ElapsedMs = sw.Elapsed.TotalMilliseconds
        };
        OperationEnvelope unmatchedEnv = waitEnv with { WorkerEpoch = _supervisor.CurrentEpoch };
        _ledger.Complete(opId, LedgerState.Failed, unmatchedEnv, dispatched: true, confirmed: false, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
        _auditLogger.Log("wait_for", opId, wref.Value, parsedCondition.ToString(), null,
            SanitizeNonPasswordAuditParam(expectedValue), false,
            nameof(OperationStatus.Ok), nameof(ErrorCode.None), sw.Elapsed.TotalMilliseconds, "matched=False");

        var timeoutDto = new WaitForToolResponse(
            Status: OperationStatus.Ok,
            Reason: ErrorCode.None,
            OperationId: opId,
            WindowRef: wref,
            Result: finalWaitResult);
        return (CompactFormatter.ToToolResult(timeoutDto), timeoutDto);
    }
}
