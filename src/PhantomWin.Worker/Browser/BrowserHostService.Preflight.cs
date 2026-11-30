using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using PhantomWin.Adapters.Chromium.Cdp;
using PhantomWin.Adapters.Chromium.Geometry;
using PhantomWin.Adapters.Chromium.Launch;
using PhantomWin.Adapters.Chromium.Security;
using PhantomWin.Adapters.Win32Msg;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;

namespace PhantomWin.Worker;

internal sealed partial class BrowserHostService
{
    private async Task<OperationResult> ExecuteBrowserActionAsync(
        string operationId,
        int workerEpoch,
        ManagedBrowserActionPayload payload,
        CancellationToken ct)
    {
        bool hasSelector = !string.IsNullOrWhiteSpace(payload.CssSelector);
        bool hasTargetUrl = !string.IsNullOrWhiteSpace(payload.TargetUrl);
        bool hasFrame = payload.FramePoint.HasValue || payload.FrameGeometry is not null;
        if ((hasSelector && hasTargetUrl) || ((hasSelector || hasTargetUrl) && hasFrame))
        {
            return BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_INVALID_ARGUMENT,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: "targetUrl、cssSelector 与 frameId/frameX/frameY 不可混用，请仅指定单一目标定位方式。");
        }

        if (string.IsNullOrWhiteSpace(payload.SessionId) ||
            !_sessions.TryGetValue(payload.SessionId.Trim(), out ManagedBrowserEntry? entry))
        {
            return BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_STALE_WINDOW,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: $"托管浏览器会话 '{payload.SessionId}' 不存在或已失效。");
        }

        bool hasExecutedSideEffect = false;
        ManagedBrowserEntry? pendingDisposeAfterLock = null;
        await entry.ActionLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (entry.Session.IsDisposed || entry.Session.HasExited)
            {
                if (_sessions.TryRemove(entry.SessionId, out ManagedBrowserEntry? deadEntry))
                {
                    lock (_launchSessionSync)
                    {
                        RemoveLaunchOpMappingsForSessionLocked(entry.SessionId);
                    }

                    pendingDisposeAfterLock = deadEntry;
                }

                return BuildResult(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_STALE_WINDOW,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    dispatched: false,
                    confirmed: false,
                    postcondition: "托管浏览器进程已退出，已清理孤儿会话与临时 Profile。");
            }

            OperationResult innerResult = await ExecuteBrowserActionCoreAsync(
                entry,
                operationId,
                workerEpoch,
                payload,
                () => hasExecutedSideEffect = true,
                ct).ConfigureAwait(false);

            return EnforceSideEffectInvariant(innerResult, hasExecutedSideEffect);
        }
        catch (CdpException ex)
        {
            bool effectiveDispatched = hasExecutedSideEffect || ex.Dispatched;
            OperationStatus status = effectiveDispatched ? OperationStatus.UnknownOutcome : OperationStatus.Rejected;
            return BuildResult(
                status,
                ex.ErrorCode != ErrorCode.None ? ex.ErrorCode : ErrorCode.ERR_INTERNAL,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: effectiveDispatched,
                confirmed: false,
                postcondition: ex.Message);
        }
        catch (Exception ex) when (hasExecutedSideEffect && ex is not OperationCanceledException)
        {
            return BuildResult(
                OperationStatus.UnknownOutcome,
                ErrorCode.ERR_INTERNAL,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: true,
                confirmed: false,
                postcondition: $"副作用已派发但后续步骤异常 ({ex.GetType().Name})：{ex.Message}");
        }
        catch (OperationCanceledException) when (hasExecutedSideEffect)
        {
            return BuildResult(
                OperationStatus.UnknownOutcome,
                ErrorCode.ERR_TARGET_HUNG,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: true,
                confirmed: false,
                postcondition: "CDP 动作在产生页面副作用后超时或被取消，状态未知，禁止自动重试。");
        }
        finally
        {
            entry.ActionLock.Release();
            if (pendingDisposeAfterLock is not null)
            {
                try
                {
                    await pendingDisposeAfterLock.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
    }

    internal static OperationResult EnforceSideEffectInvariant(OperationResult result, bool hasExecutedSideEffect)
    {
        if (!hasExecutedSideEffect || result.Envelope.Status == OperationStatus.Ok)
        {
            return result;
        }

        return result with
        {
            Envelope = result.Envelope with
            {
                Status = OperationStatus.UnknownOutcome,
                Reason = result.Envelope.Reason != ErrorCode.None ? result.Envelope.Reason : ErrorCode.ERR_INTERNAL
            },
            Dispatched = true,
            Confirmed = false
        };
    }

    private async Task<OperationResult> ExecuteBrowserActionCoreAsync(
        ManagedBrowserEntry entry,
        string operationId,
        int workerEpoch,
        ManagedBrowserActionPayload payload,
        Action markSideEffectExecuted,
        CancellationToken ct)
    {
        if (payload.Target.Hwnd != 0 &&
            !WindowIdentityResolver.TryValidateLiveWindowIdentity(payload.Target, out ErrorCode liveErr, out string? liveReason))
        {
            return BuildResult(
                OperationStatus.Rejected,
                liveErr != ErrorCode.None ? liveErr : ErrorCode.ERR_STALE_WINDOW,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: liveReason ?? "托管浏览器窗口身份已失效。");
        }

        long mainHwnd = payload.MainWindowHwnd != 0 ? payload.MainWindowHwnd : payload.Target.Hwnd;
        if (payload.FramePoint.HasValue)
        {
            if (payload.FrameGeometry is null)
            {
                return BuildResult(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_FRAME_STALE,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    dispatched: false,
                    confirmed: false,
                    postcondition: "缺少有效的 FrameGeometry。");
            }

            if (!CoordinateClickDispatcher.TryValidateFrameFreshness(
                    mainHwnd,
                    payload.FrameGeometry,
                    payload.FrameGeometry.FrameId,
                    payload.FrameGeometry.GeometryVersion,
                    out ErrorCode freshErr,
                    out string freshDetail))
            {
                return BuildResult(
                    OperationStatus.Rejected,
                    freshErr,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    dispatched: false,
                    confirmed: false,
                    postcondition: freshDetail);
            }
        }

        (bool bindingOk, ErrorCode bindingErr, string bindingDetail, string pageSessionId) =
            await ResolveAndVerifyBoundPageTargetAsync(entry, mainHwnd, ct).ConfigureAwait(false);
        if (!bindingOk)
        {
            return BuildResult(
                OperationStatus.Rejected,
                bindingErr,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: bindingDetail);
        }

        // 所有动作前先执行只读站点白名单实时重判并获取当前主文档权威绑定上下文（尚未产生任何页面副作用）
        AuthorizedDocumentContext docCtx = await entry.Guard.EnsureAuthorizedDocumentAsync(
            entry.Session.Client,
            pageSessionId,
            ct).ConfigureAwait(false);
        SiteAccessDecision trackerSite = entry.Guard.ValidateCurrentTarget();
        if (!docCtx.Decision.IsAuthorized || !trackerSite.IsAuthorized)
        {
            string reason = !docCtx.Decision.IsAuthorized ? docCtx.Decision.Reason : trackerSite.Reason;
            return BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_NOT_AUTHORIZED,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: $"站点白名单重判拒绝: {reason}");
        }

        if (string.IsNullOrWhiteSpace(docCtx.PrimaryLoaderId))
        {
            return BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_STALE_TARGET,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: "主文档缺少有效 loaderId 实例标识，按 fail-closed 拒绝操作。");
        }

        if (payload.PreflightInspectOnly)
        {
            return await ExecutePreflightInspectAsync(
                entry,
                pageSessionId,
                mainHwnd,
                operationId,
                workerEpoch,
                docCtx,
                payload,
                ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(payload.TargetUrl))
        {
            if (payload.Action != ActionKind.Invoke)
            {
                return BuildResult(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_INVALID_ARGUMENT,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    dispatched: false,
                    confirmed: false,
                    postcondition: "Tier3-ChromiumCDP 携带 targetUrl 导航动作仅支持 Invoke。");
            }

            SiteAccessDecision preNavDecision = entry.Guard.EvaluateUrl(payload.TargetUrl.Trim());
            if (!preNavDecision.IsAuthorized)
            {
                return BuildResult(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_NOT_AUTHORIZED,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    dispatched: false,
                    confirmed: false,
                    postcondition: $"目标 URL 未命中站点白名单: {preNavDecision.Reason}");
            }

            // 一旦派发 Page.navigate 即认为已产生真实副作用；任何后续失败必须维持 dispatched:true。
            markSideEffectExecuted();
            await entry.Session.Client.SendCommandAsync(
                "Page.navigate",
                new { url = preNavDecision.NormalizedUrl ?? payload.TargetUrl.Trim() },
                sessionId: pageSessionId,
                ct: ct).ConfigureAwait(false);

            await WaitForPageSettledAsync(entry.Session.Client, pageSessionId, ct).ConfigureAwait(false);

            SiteAccessDecision postNavSite = await entry.Guard.EnsureAuthorizedAndRevalidateAsync(
                entry.Session.Client,
                pageSessionId,
                ct).ConfigureAwait(false);
            SiteAccessDecision postNavTracker = entry.Guard.ValidateCurrentTarget();
            if (!postNavSite.IsAuthorized || !postNavTracker.IsAuthorized)
            {
                string reason = !postNavSite.IsAuthorized ? postNavSite.Reason : postNavTracker.Reason;
                return BuildResult(
                    OperationStatus.UnknownOutcome,
                    ErrorCode.ERR_NOT_AUTHORIZED,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    dispatched: true,
                    confirmed: false,
                    postcondition: $"导航后站点白名单重判拒绝（导航副作用已派发）: {reason}");
            }

            if (!string.IsNullOrWhiteSpace(payload.ExpectCondition))
            {
                bool expectOk = await CheckBodyContainsExpectAsync(entry.Session.Client, entry.Guard, pageSessionId, payload.ExpectCondition, ct).ConfigureAwait(false);
                if (!expectOk)
                {
                    return BuildResult(
                        OperationStatus.UnknownOutcome,
                        ErrorCode.ERR_POSTCONDITION_FAILED,
                        operationId,
                        payload.Target.Generation,
                        workerEpoch,
                        dispatched: true,
                        confirmed: false,
                        postcondition: $"导航后页面正文未满足 expect 条件 (len={payload.ExpectCondition.Length})。");
                }
            }

            return BuildResult(
                OperationStatus.Ok,
                ErrorCode.None,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: true,
                confirmed: true,
                postcondition: $"已授权导航至 {postNavSite.NormalizedUrl ?? payload.TargetUrl}。");
        }

        if (payload.FramePoint.HasValue && payload.FrameGeometry is not null)
        {
            return await ExecutePointActionAsync(
                entry,
                pageSessionId,
                mainHwnd,
                operationId,
                workerEpoch,
                docCtx,
                payload,
                markSideEffectExecuted,
                ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(payload.CssSelector))
        {
            return await ExecuteSelectorActionAsync(
                entry,
                pageSessionId,
                operationId,
                workerEpoch,
                docCtx,
                payload,
                markSideEffectExecuted,
                ct).ConfigureAwait(false);
        }

        return BuildResult(
            OperationStatus.Rejected,
            ErrorCode.ERR_INVALID_ARGUMENT,
            operationId,
            payload.Target.Generation,
            workerEpoch,
            dispatched: false,
            confirmed: false,
            postcondition: "Chromium CDP 操作必须提供有效的 (frameId + frameX + frameY)、cssSelector 或 targetUrl。");
    }

    private async Task<OperationResult> ExecutePreflightInspectAsync(
        ManagedBrowserEntry entry,
        string pageSessionId,
        long mainHwnd,
        string operationId,
        int workerEpoch,
        AuthorizedDocumentContext docCtx,
        ManagedBrowserActionPayload payload,
        CancellationToken ct)
    {
        CdpPipeClient client = entry.Session.Client;
        string expectedDocUrl = ResolveExpectedDocumentUrl(docCtx);
        if (payload.FramePoint.HasValue && payload.FrameGeometry is not null)
        {
            ChromiumViewportMetrics metrics = await ReadViewportMetricsAsync(
                client,
                pageSessionId,
                mainHwnd,
                payload.FrameGeometry,
                entry.Guard,
                docCtx,
                ct).ConfigureAwait(false);

            if (!ViewportCssCoordinateConverter.TryFrameToCss(payload.FramePoint.Value, payload.FrameGeometry, metrics, out CssPx cssPoint, out ErrorCode mapErr))
            {
                return BuildResult(
                    OperationStatus.Rejected,
                    mapErr != ErrorCode.None ? mapErr : ErrorCode.ERR_INVALID_ARGUMENT,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    dispatched: false,
                    confirmed: false,
                    postcondition: $"帧坐标 ({payload.FramePoint.Value.X},{payload.FramePoint.Value.Y}) 超出 Chromium 视口有效范围。");
            }

            (OperationResult coordRes, string? coordIdentity) = await ProbeCoordinateTargetAsync(
                client,
                entry.Guard,
                docCtx,
                pageSessionId,
                operationId,
                workerEpoch,
                payload,
                cssPoint,
                ct).ConfigureAwait(false);
            if (coordRes.Envelope.Status == OperationStatus.Ok &&
                coordRes.Candidates is [ObservedElement coordCandidate] &&
                !string.IsNullOrEmpty(coordIdentity))
            {
                RecordPreflightIdentity(entry.SessionId, pageSessionId, coordCandidate.Fingerprint.AncestorPathHash, coordIdentity, expectedDocUrl, docCtx.PrimaryLoaderId ?? string.Empty);
            }

            return coordRes;
        }

        if (!string.IsNullOrWhiteSpace(payload.CssSelector))
        {
            (OperationResult selRes, string? selIdentity) = await ProbeSelectorTargetAsync(
                client,
                entry.Guard,
                docCtx,
                pageSessionId,
                operationId,
                workerEpoch,
                payload,
                ct).ConfigureAwait(false);
            if (selRes.Envelope.Status == OperationStatus.Ok &&
                selRes.Candidates is [ObservedElement selCandidate] &&
                !string.IsNullOrEmpty(selIdentity))
            {
                RecordPreflightIdentity(entry.SessionId, pageSessionId, selCandidate.Fingerprint.AncestorPathHash, selIdentity, expectedDocUrl, docCtx.PrimaryLoaderId ?? string.Empty);
            }

            return selRes;
        }

        if (payload.Action != ActionKind.Invoke)
        {
            return BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_INVALID_ARGUMENT,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: "Tier3-ChromiumCDP 携带 targetUrl 导航动作仅支持 Invoke。");
        }

        string navUrl = payload.TargetUrl?.Trim() ?? string.Empty;
        SiteAccessDecision navDecision = entry.Guard.EvaluateUrl(navUrl);
        if (!navDecision.IsAuthorized)
        {
            return BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_NOT_AUTHORIZED,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: $"目标 URL 未命中站点白名单: {navDecision.Reason}");
        }

        string effectiveNavUrl = navDecision.NormalizedUrl ?? navUrl;
        var navCandidate = new ObservedElement(
            Ref: default,
            Fingerprint: new ElementFingerprint(
                RuntimeId: [0],
                ControlType: "Document",
                AutomationId: "navigate",
                Name: $"navigate:{effectiveNavUrl}",
                AncestorPathHash: ComputeFingerprintHash($"nav|{effectiveNavUrl}"),
                WindowGeneration: payload.Target.Generation,
                Bounds: default),
            IsEnabled: true,
            IsOffscreen: false,
            IsPassword: false,
            SupportedActions: [ActionKind.Invoke],
            SafeValuePreview: effectiveNavUrl);

        return new OperationResult(
            new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, operationId, null, payload.Target.Generation, workerEpoch),
            Dispatched: false,
            Confirmed: false,
            Tier: TierName,
            Guard: GuardVerdict.Unobserved,
            Postcondition: "预检通过（Navigation）",
            Candidates: [navCandidate]);
    }

    private async Task<(OperationResult Outcome, string? IdentityKey)> ProbeCoordinateTargetAsync(
        CdpPipeClient client,
        SiteAllowlistGuard guard,
        AuthorizedDocumentContext docCtx,
        string pageSessionId,
        string operationId,
        int workerEpoch,
        ManagedBrowserActionPayload payload,
        CssPx cssPoint,
        CancellationToken ct)
    {
        string probeExpr = BrowserDomScripts.BuildDeepPointProbeScript(cssPoint);
        string probeJson = await EvaluateAuthorizedStringAsync(
            client,
            pageSessionId,
            guard,
            docCtx.PrimaryFrameId,
            ResolveExpectedDocumentUrl(docCtx),
            docCtx.PrimaryLoaderId,
            probeExpr,
            ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(probeJson))
        {
            return (BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_STALE_TARGET,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: "坐标探针未返回有效节点，拒绝无目标派发。"), null);
        }

        using JsonDocument doc = JsonDocument.Parse(probeJson);
        JsonElement root = doc.RootElement;
        if (!root.TryGetProperty("found", out JsonElement foundEl) || !foundEl.GetBoolean())
        {
            return (BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_STALE_TARGET,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: "目标坐标未命中任何可见 DOM 节点，拒绝操作。"), null);
        }

        if (root.TryGetProperty("isIframe", out JsonElement iframeEl) && iframeEl.GetBoolean())
        {
            string? iframeSrc = root.TryGetProperty("iframeSrc", out JsonElement srcEl) ? srcEl.GetString() : null;
            return (BuildIframeRejectionResult(guard, iframeSrc, operationId, payload.Target.Generation, workerEpoch, alreadyDispatched: false), null);
        }

        if (root.TryGetProperty("shadowTruncated", out JsonElement stEl) && stEl.GetBoolean())
        {
            string shadowWhy = root.TryGetProperty("shadowReason", out JsonElement srEl) ? srEl.GetString() ?? "unknown" : "unknown";
            return (BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_SENSITIVE_TARGET,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: $"目标命中超过 Shadow DOM 层级上限或受限边界 ({shadowWhy})，按 fail-closed 拒绝。"), null);
        }

        if (root.TryGetProperty("isPwd", out JsonElement pwdEl) && pwdEl.GetBoolean())
        {
            return (BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_SENSITIVE_TARGET,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: "目标位置（或其关联 label/shadow 控件）命中密码输入框，已无条件阻断。"), null);
        }

        if (root.TryGetProperty("labelOverflow", out JsonElement loEl) && loEl.GetBoolean())
        {
            return (BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_INVALID_ARGUMENT,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: "目标 DOM 可访问标签文本超过安全上限 (65536)，按 fail-closed 拒绝。"), null);
        }

        if (root.TryGetProperty("disabled", out JsonElement disEl) && disEl.GetBoolean())
        {
            return (BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_ELEMENT_DISABLED,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: "目标 DOM 元素处于禁用状态（disabled）。"), null);
        }

        if (payload.Action == ActionKind.SetText &&
            !(root.TryGetProperty("editable", out JsonElement edEl) && edEl.GetBoolean()))
        {
            return (BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_PATTERN_UNAVAILABLE,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: "坐标命中的 DOM 目标不支持文本输入。"), null);
        }

        string identityKey = root.TryGetProperty("identityKey", out JsonElement ikEl) ? ikEl.GetString() ?? string.Empty : string.Empty;
        ObservedElement candidate = BuildCandidateFromProbeJson(root, payload.Target.Generation, isPassword: false, docCtx.PrimaryLoaderId);
        var okOutcome = new OperationResult(
            new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, operationId, null, payload.Target.Generation, workerEpoch),
            Dispatched: false,
            Confirmed: false,
            Tier: TierName,
            Guard: GuardVerdict.Unobserved,
            Postcondition: "坐标只读预检通过",
            Candidates: [candidate]);
        return (okOutcome, identityKey);
    }

    private async Task<(OperationResult Outcome, string? IdentityKey)> ProbeSelectorTargetAsync(
        CdpPipeClient client,
        SiteAllowlistGuard guard,
        AuthorizedDocumentContext docCtx,
        string pageSessionId,
        string operationId,
        int workerEpoch,
        ManagedBrowserActionPayload payload,
        CancellationToken ct)
    {
        string selectorLiteral = JsonSerializer.Serialize(payload.CssSelector!.Trim());
        bool includeCenterHit = payload.Action is ActionKind.Click or ActionKind.Invoke;
        string inspectExpr = BrowserDomScripts.BuildSelectorInspectWithoutSideEffectScript(selectorLiteral, includeCenterHit);
        string inspectJson = await EvaluateAuthorizedStringAsync(
            client,
            pageSessionId,
            guard,
            docCtx.PrimaryFrameId,
            ResolveExpectedDocumentUrl(docCtx),
            docCtx.PrimaryLoaderId,
            inspectExpr,
            ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(inspectJson))
        {
            return (BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_STALE_TARGET,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: $"选择器 '{payload.CssSelector}' 只读预检未返回结果。"), null);
        }

        using JsonDocument doc = JsonDocument.Parse(inspectJson);
        JsonElement root = doc.RootElement;
        if (root.TryGetProperty("ambiguous", out JsonElement ambEl) && ambEl.GetBoolean())
        {
            int matchCount = root.TryGetProperty("matchCount", out JsonElement mcEl) && mcEl.TryGetInt32(out int mc) ? mc : 2;
            return (BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_AMBIGUOUS_TARGET,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: $"选择器 '{payload.CssSelector}' 命中了 {matchCount} 个 DOM 元素，拒绝在非唯一目标上执行操作。"), null);
        }

        if (!root.TryGetProperty("found", out JsonElement foundEl) || !foundEl.GetBoolean())
        {
            return (BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_STALE_TARGET,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: $"未在当前页面找到匹配选择器的元素: {payload.CssSelector}"), null);
        }

        if (root.TryGetProperty("isIframe", out JsonElement iframeEl) && iframeEl.GetBoolean())
        {
            string? iframeSrc = root.TryGetProperty("iframeSrc", out JsonElement srcEl) ? srcEl.GetString() : null;
            return (BuildIframeRejectionResult(guard, iframeSrc, operationId, payload.Target.Generation, workerEpoch, alreadyDispatched: false), null);
        }

        if (root.TryGetProperty("shadowTruncated", out JsonElement stEl) && stEl.GetBoolean())
        {
            string shadowWhy = root.TryGetProperty("shadowReason", out JsonElement srEl) ? srEl.GetString() ?? "unknown" : "unknown";
            return (BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_SENSITIVE_TARGET,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: $"目标命中超过 Shadow DOM 层级上限或受限边界 ({shadowWhy})，按 fail-closed 拒绝。"), null);
        }

        if (root.TryGetProperty("isPwd", out JsonElement pwdEl) && pwdEl.GetBoolean())
        {
            return (BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_SENSITIVE_TARGET,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: "目标元素为密码输入框（<input type=\"password\">），无条件阻断。"), null);
        }

        if (root.TryGetProperty("labelOverflow", out JsonElement loEl) && loEl.GetBoolean())
        {
            return (BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_INVALID_ARGUMENT,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: "目标 DOM 可访问标签文本超过安全上限 (65536)，按 fail-closed 拒绝。"), null);
        }

        if (root.TryGetProperty("disabled", out JsonElement disEl) && disEl.GetBoolean())
        {
            return (BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_ELEMENT_DISABLED,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: $"目标元素 '{payload.CssSelector}' 当前处于禁用状态。"), null);
        }

        if (payload.Action is ActionKind.Click or ActionKind.Invoke &&
            root.TryGetProperty("centerChecked", out JsonElement ccEl) &&
            ccEl.GetBoolean())
        {
            if (root.TryGetProperty("hitIsIframe", out JsonElement hif) && hif.GetBoolean())
            {
                string? hitIframeSrc = root.TryGetProperty("hitIframeSrc", out JsonElement his) ? his.GetString() : null;
                return (BuildIframeRejectionResult(guard, hitIframeSrc, operationId, payload.Target.Generation, workerEpoch, alreadyDispatched: false), null);
            }

            if (root.TryGetProperty("hitIsPwd", out JsonElement hp) && hp.GetBoolean())
            {
                return (BuildResult(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_SENSITIVE_TARGET,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    dispatched: false,
                    confirmed: false,
                    postcondition: "选择器矩形中心命中的实际子节点为密码框，已阻断。"), null);
            }

            if (root.TryGetProperty("hitDisabled", out JsonElement hd) && hd.GetBoolean())
            {
                return (BuildResult(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_ELEMENT_DISABLED,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    dispatched: false,
                    confirmed: false,
                    postcondition: "选择器矩形中心命中的实际接收节点处于禁用状态。"), null);
            }

            bool centerMatchesSelf = root.TryGetProperty("centerMatchesSelf", out JsonElement cm) && cm.GetBoolean();
            bool hitDifferentInteractive = root.TryGetProperty("hitDifferentInteractive", out JsonElement hdi) && hdi.GetBoolean();
            if (!centerMatchesSelf || hitDifferentInteractive)
            {
                return (BuildResult(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_AMBIGUOUS_TARGET,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    dispatched: false,
                    confirmed: false,
                    postcondition: hitDifferentInteractive
                        ? $"选择器 '{payload.CssSelector}' 矩形中心落到独立交互后代控件上，拒绝模糊触发。"
                        : $"选择器 '{payload.CssSelector}' 矩形中心被上层或跨节点元素遮挡，拒绝盲目点击。"), null);
            }
        }

        if (payload.Action == ActionKind.SetText &&
            !(root.TryGetProperty("editable", out JsonElement edEl) && edEl.GetBoolean()))
        {
            return (BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_PATTERN_UNAVAILABLE,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: $"目标元素 '{payload.CssSelector}' 不支持文本输入。"), null);
        }

        string identityKey = root.TryGetProperty("identityKey", out JsonElement ikEl) ? ikEl.GetString() ?? string.Empty : string.Empty;
        ObservedElement candidate = BuildCandidateFromProbeJson(root, payload.Target.Generation, isPassword: false, docCtx.PrimaryLoaderId);
        var okOutcome = new OperationResult(
            new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, operationId, null, payload.Target.Generation, workerEpoch),
            Dispatched: false,
            Confirmed: false,
            Tier: TierName,
            Guard: GuardVerdict.Unobserved,
            Postcondition: "选择器只读预检通过",
            Candidates: [candidate]);
        return (okOutcome, identityKey);
    }

    private void RecordPreflightIdentity(
        string sessionId,
        string pageSessionId,
        string fingerprintHash,
        string identityKey,
        string documentUrl,
        string primaryLoaderId)
    {
        if (string.IsNullOrWhiteSpace(fingerprintHash) || string.IsNullOrWhiteSpace(identityKey))
        {
            return;
        }

        string compositeKey = $"{sessionId}|{pageSessionId}|{fingerprintHash}";
        lock (_preflightIdentityLock)
        {
            if (!_preflightIdentityByKey.ContainsKey(compositeKey))
            {
                while (_preflightIdentityOrder.Count > 0 && !_preflightIdentityByKey.ContainsKey(_preflightIdentityOrder.Peek()))
                {
                    _preflightIdentityOrder.Dequeue();
                }

                while (_preflightIdentityByKey.Count >= MaxPreflightIdentityCacheEntries && _preflightIdentityOrder.Count > 0)
                {
                    string oldestKey = _preflightIdentityOrder.Dequeue();
                    _preflightIdentityByKey.Remove(oldestKey);
                }

                _preflightIdentityOrder.Enqueue(compositeKey);
            }

            _preflightIdentityByKey[compositeKey] = new PreflightBoundIdentity(identityKey, documentUrl, primaryLoaderId);
        }
    }

    private bool TryGetPreflightIdentity(
        string sessionId,
        string pageSessionId,
        string fingerprintHash,
        out PreflightBoundIdentity? identity)
    {
        string compositeKey = $"{sessionId}|{pageSessionId}|{fingerprintHash}";
        lock (_preflightIdentityLock)
        {
            return _preflightIdentityByKey.TryGetValue(compositeKey, out identity);
        }
    }

    private void ClearPreflightIdentitiesForSession(string sessionId)
    {
        string prefix = sessionId + "|";
        lock (_preflightIdentityLock)
        {
            if (_preflightIdentityByKey.Count == 0 && _preflightIdentityOrder.Count == 0)
            {
                return;
            }

            var toRemove = new List<string>();
            foreach (string key in _preflightIdentityByKey.Keys)
            {
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                {
                    toRemove.Add(key);
                }
            }

            foreach (string key in toRemove)
            {
                _preflightIdentityByKey.Remove(key);
            }

            int queuedCount = _preflightIdentityOrder.Count;
            for (int i = 0; i < queuedCount; i++)
            {
                string queuedKey = _preflightIdentityOrder.Dequeue();
                if (_preflightIdentityByKey.ContainsKey(queuedKey))
                {
                    _preflightIdentityOrder.Enqueue(queuedKey);
                }
            }
        }
    }
}
