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
    private async Task<OperationResult> ExecutePointActionAsync(
        ManagedBrowserEntry entry,
        string pageSessionId,
        long mainHwnd,
        string operationId,
        int workerEpoch,
        AuthorizedDocumentContext docCtx,
        ManagedBrowserActionPayload payload,
        Action markSideEffectExecuted,
        CancellationToken ct)
    {
        FrameGeometry frameGeo = payload.FrameGeometry!;
        FramePx framePt = payload.FramePoint!.Value;
        CdpPipeClient client = entry.Session.Client;
        string expectedDocUrl = ResolveExpectedDocumentUrl(docCtx);

        ChromiumViewportMetrics metrics = await ReadViewportMetricsAsync(
            client,
            pageSessionId,
            mainHwnd,
            frameGeo,
            entry.Guard,
            docCtx,
            ct).ConfigureAwait(false);

        if (!ViewportCssCoordinateConverter.TryFrameToCss(framePt, frameGeo, metrics, out CssPx cssPoint, out ErrorCode mapErr))
        {
            return BuildResult(
                OperationStatus.Rejected,
                mapErr != ErrorCode.None ? mapErr : ErrorCode.ERR_INVALID_ARGUMENT,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: $"帧坐标 ({framePt.X},{framePt.Y}) 超出 Chromium 视口有效范围。");
        }

        string expectedIdentityKey = string.Empty;
        string expectedCoordFingerprint = payload.ExpectedTargetFingerprint ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(payload.ExpectedTargetFingerprint) &&
            TryGetPreflightIdentity(entry.SessionId, pageSessionId, payload.ExpectedTargetFingerprint, out PreflightBoundIdentity? cachedPre) &&
            cachedPre is not null)
        {
            if (!string.Equals(cachedPre.DocumentUrl, expectedDocUrl, StringComparison.Ordinal) ||
                !string.Equals(cachedPre.PrimaryLoaderId, docCtx.PrimaryLoaderId, StringComparison.Ordinal))
            {
                return BuildResult(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_STALE_TARGET,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    dispatched: false,
                    confirmed: false,
                    postcondition: "预检与执行阶段页面文档或实例标识（loaderId）已发生变化，请重新观测后再确认。");
            }

            expectedIdentityKey = cachedPre.IdentityKey;
        }
        else
        {
            (OperationResult probeOutcome, string? probedIdentityKey) = await ProbeCoordinateTargetAsync(
                client,
                entry.Guard,
                docCtx,
                pageSessionId,
                operationId,
                workerEpoch,
                payload,
                cssPoint,
                ct).ConfigureAwait(false);

            if (probeOutcome.Envelope.Status != OperationStatus.Ok)
            {
                return probeOutcome;
            }

            if (!string.IsNullOrWhiteSpace(payload.ExpectedTargetFingerprint) &&
                (probeOutcome.Candidates is not [ObservedElement matched] ||
                 !string.Equals(matched.Fingerprint.AncestorPathHash, payload.ExpectedTargetFingerprint, StringComparison.Ordinal)))
            {
                return BuildResult(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_STALE_TARGET,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    dispatched: false,
                    confirmed: false,
                    postcondition: "预检与执行阶段命中的 DOM 节点身份不一致，请重新观测后再确认。");
            }

            expectedIdentityKey = probedIdentityKey ?? string.Empty;
            if (string.IsNullOrWhiteSpace(expectedCoordFingerprint) &&
                probeOutcome.Candidates is [ObservedElement preCoordMatched])
            {
                expectedCoordFingerprint = preCoordMatched.Fingerprint.AncestorPathHash;
            }
        }

        if (string.IsNullOrWhiteSpace(expectedIdentityKey))
        {
            return BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_STALE_TARGET,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: "未能锁定有效坐标目标 DOM 身份键，按 fail-closed 拒绝执行。");
        }

        if (payload.Action is ActionKind.Click or ActionKind.Invoke)
        {
            int isolatedCtxId = await CreateAuthorizedIsolatedWorldAsync(
                client,
                pageSessionId,
                entry.Guard,
                docCtx.PrimaryFrameId,
                expectedDocUrl,
                docCtx.PrimaryLoaderId,
                ct).ConfigureAwait(false);

            string clickExpr = BrowserDomScripts.BuildPointSingleTurnAtomicClickScript(cssPoint, expectedDocUrl, expectedIdentityKey);
            string clickJson;
            try
            {
                clickJson = await EvaluateStringInContextAsync(client, pageSessionId, isolatedCtxId, clickExpr, ct).ConfigureAwait(false);
            }
            catch
            {
                markSideEffectExecuted();
                throw;
            }

            using JsonDocument clickDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(clickJson) ? "{}" : clickJson);
            JsonElement clickRoot = clickDoc.RootElement;
            if (!(clickRoot.TryGetProperty("ok", out JsonElement okEl) && okEl.GetBoolean()))
            {
                return MapAtomicClickRejection(
                    clickRoot,
                    entry.Guard,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    isCoordinateMode: true,
                    selectorHint: null,
                    markSideEffectExecuted);
            }

            markSideEffectExecuted();

            OperationResult? postSiteDeny = await VerifyPostActionSiteAuthorizedAsync(
                client,
                entry.Guard,
                pageSessionId,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                ct).ConfigureAwait(false);
            if (postSiteDeny is not null)
            {
                return postSiteDeny;
            }

            if (!string.IsNullOrWhiteSpace(payload.ExpectCondition))
            {
                bool expectOk = await CheckBodyContainsExpectAsync(client, entry.Guard, pageSessionId, payload.ExpectCondition, ct).ConfigureAwait(false);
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
                        postcondition: $"CDP 坐标点击已执行但页面未满足 expect 条件 (len={payload.ExpectCondition.Length})。");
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
                postcondition: $"CDP 坐标单回合隔离世界原子点击已执行 CSS=({cssPoint.X:F2},{cssPoint.Y:F2})。");
        }

        if (payload.Action == ActionKind.SetText)
        {
            int isolatedCtxId = await CreateAuthorizedIsolatedWorldAsync(
                client,
                pageSessionId,
                entry.Guard,
                docCtx.PrimaryFrameId,
                expectedDocUrl,
                docCtx.PrimaryLoaderId,
                ct).ConfigureAwait(false);
            string hitNodeExpr = BrowserDomScripts.BuildDeepHitNodeScript(cssPoint);
            CdpCommandResult hitObjRes = await client.SendCommandAsync(
                "Runtime.evaluate",
                new { expression = hitNodeExpr, contextId = isolatedCtxId, returnByValue = false },
                sessionId: pageSessionId,
                ct: ct).ConfigureAwait(false);
            string? coordObjectId = hitObjRes.Result.TryGetProperty("result", out JsonElement hResObj) &&
                                    hResObj.TryGetProperty("objectId", out JsonElement hOidEl)
                ? hOidEl.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(coordObjectId))
            {
                return BuildResult(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_STALE_TARGET,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    dispatched: false,
                    confirmed: false,
                    postcondition: "坐标 SetText 执行前未能锁定命中节点对象，已中止写入。");
            }

            try
            {
                string prepJson = await CallFunctionOnStringAsync(
                    client,
                    pageSessionId,
                    coordObjectId,
                    BrowserDomScripts.BuildBoundElementInspectAndScrollCheckScript(),
                    ct: ct).ConfigureAwait(false);
                using (JsonDocument prepDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(prepJson) ? "{}" : prepJson))
                {
                    JsonElement prepRoot = prepDoc.RootElement;
                    if (!prepRoot.TryGetProperty("found", out JsonElement pf) || !pf.GetBoolean())
                    {
                        return BuildResult(
                            OperationStatus.Rejected,
                            ErrorCode.ERR_STALE_TARGET,
                            operationId,
                            payload.Target.Generation,
                            workerEpoch,
                            dispatched: false,
                            confirmed: false,
                            postcondition: "坐标 SetText 锁定节点已断开文档连接。");
                    }

                    if (!VerifyBoundSnapshotMatchesAndSafe(prepRoot, entry.Guard, expectedCoordFingerprint, ActionKind.SetText, scrolled: false, operationId, payload.Target.Generation, workerEpoch, docCtx.PrimaryLoaderId, out OperationResult? denyCoordPrep))
                    {
                        return denyCoordPrep!;
                    }

                    if (string.IsNullOrEmpty(expectedIdentityKey))
                    {
                        expectedIdentityKey = prepRoot.TryGetProperty("identityKey", out JsonElement ik) ? ik.GetString() ?? string.Empty : string.Empty;
                    }
                }

                AuthorizedDocumentContext preWriteDocCtx = await entry.Guard.EnsureAuthorizedDocumentAsync(client, pageSessionId, ct).ConfigureAwait(false);
                SiteAccessDecision preWriteTracker = entry.Guard.ValidateCurrentTarget();
                if (!preWriteDocCtx.Decision.IsAuthorized || !preWriteTracker.IsAuthorized)
                {
                    string reason = !preWriteDocCtx.Decision.IsAuthorized ? preWriteDocCtx.Decision.Reason : preWriteTracker.Reason;
                    return BuildResult(
                        OperationStatus.Rejected,
                        ErrorCode.ERR_NOT_AUTHORIZED,
                        operationId,
                        payload.Target.Generation,
                        workerEpoch,
                        dispatched: false,
                        confirmed: false,
                        postcondition: $"写入前站点白名单重判拒绝: {reason}");
                }

                if (!string.Equals(preWriteDocCtx.PrimaryFrameId, docCtx.PrimaryFrameId, StringComparison.Ordinal) ||
                    !string.Equals(preWriteDocCtx.PrimaryLoaderId, docCtx.PrimaryLoaderId, StringComparison.Ordinal) ||
                    !string.Equals(ResolveExpectedDocumentUrl(preWriteDocCtx), expectedDocUrl, StringComparison.Ordinal))
                {
                    return BuildResult(
                        OperationStatus.Rejected,
                        ErrorCode.ERR_STALE_TARGET,
                        operationId,
                        payload.Target.Generation,
                        workerEpoch,
                        dispatched: false,
                        confirmed: false,
                        postcondition: "坐标 SetText 写入前主文档实例（loaderId/URL）发生变化，已中止写入。");
                }

                OperationResult setTextOutcome = await ExecuteBoundAtomicSetTextAsync(
                    client,
                    entry.Guard,
                    pageSessionId,
                    coordObjectId,
                    payload.TextValue ?? string.Empty,
                    expectedDocUrl,
                    expectedIdentityKey,
                    payload.ExpectCondition,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    isCoordinateMode: true,
                    selectorHint: null,
                    markSideEffectExecuted,
                    alreadyDispatched: false,
                    ct).ConfigureAwait(false);

                if (setTextOutcome.Envelope.Status == OperationStatus.Ok)
                {
                    OperationResult? postSiteDeny = await VerifyPostActionSiteAuthorizedAsync(
                        client,
                        entry.Guard,
                        pageSessionId,
                        operationId,
                        payload.Target.Generation,
                        workerEpoch,
                        ct).ConfigureAwait(false);
                    if (postSiteDeny is not null)
                    {
                        return postSiteDeny;
                    }
                }

                return setTextOutcome;
            }
            finally
            {
                try
                {
                    await client.SendCommandAsync(
                        "Runtime.releaseObject",
                        new { objectId = coordObjectId },
                        sessionId: pageSessionId,
                        timeout: TimeSpan.FromMilliseconds(500),
                        ct: CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        return BuildResult(
            OperationStatus.Rejected,
            ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
            operationId,
            payload.Target.Generation,
            workerEpoch,
            dispatched: false,
            confirmed: false,
            postcondition: $"Chromium 坐标模式不支持动作 '{payload.Action}'。");
    }

    private async Task<OperationResult> ExecuteSelectorActionAsync(
        ManagedBrowserEntry entry,
        string pageSessionId,
        string operationId,
        int workerEpoch,
        AuthorizedDocumentContext docCtx,
        ManagedBrowserActionPayload payload,
        Action markSideEffectExecuted,
        CancellationToken ct)
    {
        CdpPipeClient client = entry.Session.Client;
        string trimmedSelector = payload.CssSelector!.Trim();
        string expectedDocUrl = ResolveExpectedDocumentUrl(docCtx);

        string expectedIdentityKey = string.Empty;
        string expectedFingerprint = payload.ExpectedTargetFingerprint ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(payload.ExpectedTargetFingerprint) &&
            TryGetPreflightIdentity(entry.SessionId, pageSessionId, payload.ExpectedTargetFingerprint, out PreflightBoundIdentity? cachedPre) &&
            cachedPre is not null)
        {
            if (!string.Equals(cachedPre.DocumentUrl, expectedDocUrl, StringComparison.Ordinal) ||
                !string.Equals(cachedPre.PrimaryLoaderId, docCtx.PrimaryLoaderId, StringComparison.Ordinal))
            {
                return BuildResult(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_STALE_TARGET,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    dispatched: false,
                    confirmed: false,
                    postcondition: "预检与执行阶段页面文档或实例标识（loaderId）已发生变化，请重新确认。");
            }

            expectedIdentityKey = cachedPre.IdentityKey;
        }
        else
        {
            (OperationResult probeOutcome, string? probedIdentityKey) = await ProbeSelectorTargetAsync(
                client,
                entry.Guard,
                docCtx,
                pageSessionId,
                operationId,
                workerEpoch,
                payload,
                ct).ConfigureAwait(false);

            if (probeOutcome.Envelope.Status != OperationStatus.Ok)
            {
                return probeOutcome;
            }

            if (!string.IsNullOrWhiteSpace(payload.ExpectedTargetFingerprint) &&
                (probeOutcome.Candidates is not [ObservedElement matched] ||
                 !string.Equals(matched.Fingerprint.AncestorPathHash, payload.ExpectedTargetFingerprint, StringComparison.Ordinal)))
            {
                return BuildResult(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_STALE_TARGET,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    dispatched: false,
                    confirmed: false,
                    postcondition: "预检与执行阶段选择器命中的 DOM 节点身份不一致，请重新确认。");
            }

            expectedIdentityKey = probedIdentityKey ?? string.Empty;
            if (string.IsNullOrWhiteSpace(expectedFingerprint) &&
                probeOutcome.Candidates is [ObservedElement preMatched])
            {
                expectedFingerprint = preMatched.Fingerprint.AncestorPathHash;
            }
        }

        if (string.IsNullOrWhiteSpace(expectedIdentityKey))
        {
            return BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_STALE_TARGET,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: $"未能锁定选择器 '{payload.CssSelector}' 的有效 DOM 身份键，按 fail-closed 拒绝执行。");
        }

        if (payload.Action is ActionKind.Click or ActionKind.Invoke)
        {
            int clickCtxId = await CreateAuthorizedIsolatedWorldAsync(
                client,
                pageSessionId,
                entry.Guard,
                docCtx.PrimaryFrameId,
                expectedDocUrl,
                docCtx.PrimaryLoaderId,
                ct).ConfigureAwait(false);

            string clickExpr = BrowserDomScripts.BuildSelectorSingleTurnAtomicClickScript(
                JsonSerializer.Serialize(trimmedSelector),
                expectedDocUrl,
                expectedIdentityKey);
            string clickJson;
            try
            {
                clickJson = await EvaluateStringInContextAsync(client, pageSessionId, clickCtxId, clickExpr, ct).ConfigureAwait(false);
            }
            catch
            {
                markSideEffectExecuted();
                throw;
            }

            using JsonDocument clickDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(clickJson) ? "{}" : clickJson);
            JsonElement clickRoot = clickDoc.RootElement;
            if (!(clickRoot.TryGetProperty("ok", out JsonElement okEl) && okEl.GetBoolean()))
            {
                return MapAtomicClickRejection(
                    clickRoot,
                    entry.Guard,
                    operationId,
                    payload.Target.Generation,
                    workerEpoch,
                    isCoordinateMode: false,
                    selectorHint: payload.CssSelector,
                    markSideEffectExecuted);
            }

            markSideEffectExecuted();

            OperationResult? postSiteDeny = await VerifyPostActionSiteAuthorizedAsync(
                client,
                entry.Guard,
                pageSessionId,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                ct).ConfigureAwait(false);
            if (postSiteDeny is not null)
            {
                return postSiteDeny;
            }

            if (!string.IsNullOrWhiteSpace(payload.ExpectCondition))
            {
                bool expectOk = await CheckBodyContainsExpectAsync(client, entry.Guard, pageSessionId, payload.ExpectCondition, ct).ConfigureAwait(false);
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
                        postcondition: $"CDP 选择器 '{payload.CssSelector}' 点击已执行但页面未满足 expect 条件 (len={payload.ExpectCondition.Length})。");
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
                postcondition: $"CDP 选择器 '{payload.CssSelector}' 单回合隔离世界原子点击已执行。");
        }

        int isolatedCtxId = await CreateAuthorizedIsolatedWorldAsync(
            client,
            pageSessionId,
            entry.Guard,
            docCtx.PrimaryFrameId,
            expectedDocUrl,
            docCtx.PrimaryLoaderId,
            ct).ConfigureAwait(false);
        CdpCommandResult domDoc = await client.SendCommandAsync("DOM.getDocument", new { depth = 1 }, sessionId: pageSessionId, ct: ct).ConfigureAwait(false);
        int rootNodeId = domDoc.Result.GetProperty("root").GetProperty("nodeId").GetInt32();
        CdpCommandResult qRes = await client.SendCommandAsync(
            "DOM.querySelectorAll",
            new { nodeId = rootNodeId, selector = trimmedSelector },
            sessionId: pageSessionId,
            ct: ct).ConfigureAwait(false);
        int[] matchedNodeIds = qRes.Result.TryGetProperty("nodeIds", out JsonElement nidsEl) &&
                               nidsEl.ValueKind == JsonValueKind.Array
            ? nidsEl.EnumerateArray().Select(e => e.GetInt32()).Where(id => id > 0).ToArray()
            : [];
        if (matchedNodeIds.Length == 0)
        {
            return BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_STALE_TARGET,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: $"DOM.querySelectorAll 未找到 '{payload.CssSelector}'。");
        }

        if (matchedNodeIds.Length > 1)
        {
            return BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_AMBIGUOUS_TARGET,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: $"DOM.querySelectorAll 命中 {matchedNodeIds.Length} 个匹配 '{payload.CssSelector}' 的节点，拒绝在非唯一目标上执行。");
        }

        int nodeId = matchedNodeIds[0];

        CdpCommandResult resolvedNode = await client.SendCommandAsync(
            "DOM.resolveNode",
            new { nodeId, executionContextId = isolatedCtxId },
            sessionId: pageSessionId,
            ct: ct).ConfigureAwait(false);
        string? boundObjectId = resolvedNode.Result.TryGetProperty("object", out JsonElement objEl) &&
                                objEl.TryGetProperty("objectId", out JsonElement oidEl)
            ? oidEl.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(boundObjectId))
        {
            return BuildResult(
                OperationStatus.Rejected,
                ErrorCode.ERR_STALE_TARGET,
                operationId,
                payload.Target.Generation,
                workerEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: $"DOM.resolveNode 无法锁定选择器 '{payload.CssSelector}' 的节点对象引用。");
        }

        try
        {
            string prepJson = await CallFunctionOnStringAsync(
                client,
                pageSessionId,
                boundObjectId,
                BrowserDomScripts.BuildBoundElementInspectAndScrollCheckScript(),
                ct).ConfigureAwait(false);
            using (JsonDocument prepDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(prepJson) ? "{}" : prepJson))
            {
                JsonElement prepRoot = prepDoc.RootElement;
                if (!prepRoot.TryGetProperty("found", out JsonElement pf) || !pf.GetBoolean())
                {
                    return BuildResult(OperationStatus.Rejected, ErrorCode.ERR_STALE_TARGET, operationId, payload.Target.Generation, workerEpoch,
                        dispatched: false, confirmed: false, postcondition: $"目标 '{payload.CssSelector}' 已断开文档连接。");
                }

                if (!VerifyBoundSnapshotMatchesAndSafe(prepRoot, entry.Guard, expectedFingerprint, payload.Action, scrolled: false, operationId, payload.Target.Generation, workerEpoch, docCtx.PrimaryLoaderId, out OperationResult? denyPrep))
                {
                    return denyPrep!;
                }

                if (string.IsNullOrEmpty(expectedIdentityKey))
                {
                    expectedIdentityKey = prepRoot.TryGetProperty("identityKey", out JsonElement ik) ? ik.GetString() ?? string.Empty : string.Empty;
                }

                bool needsScroll = prepRoot.TryGetProperty("needsScroll", out JsonElement ns) && ns.GetBoolean();
                bool scrolled = false;
                if (needsScroll || payload.Action == ActionKind.ScrollIntoView)
                {
                    markSideEffectExecuted();
                    scrolled = true;
                    string scrollRes = await CallFunctionOnStringAsync(
                        client,
                        pageSessionId,
                        boundObjectId,
                        BrowserDomScripts.BuildBoundElementScrollAndReinspectScript(),
                        ct).ConfigureAwait(false);

                    using JsonDocument postScrollDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(scrollRes) ? "{}" : scrollRes);
                    JsonElement postScrollRoot = postScrollDoc.RootElement;
                    if (!postScrollRoot.TryGetProperty("found", out JsonElement psf) || !psf.GetBoolean())
                    {
                        return BuildResult(OperationStatus.UnknownOutcome, ErrorCode.ERR_STALE_TARGET, operationId, payload.Target.Generation, workerEpoch,
                            dispatched: true, confirmed: false, postcondition: "滚动后目标节点已脱离 DOM，已中止操作。");
                    }

                    if (!VerifyBoundSnapshotMatchesAndSafe(postScrollRoot, entry.Guard, expectedFingerprint, payload.Action, scrolled: true, operationId, payload.Target.Generation, workerEpoch, docCtx.PrimaryLoaderId, out OperationResult? denyPostScroll))
                    {
                        return denyPostScroll!;
                    }
                }

                switch (payload.Action)
                {
                    case ActionKind.SetText:
                    {
                        AuthorizedDocumentContext preWriteDocCtx = await entry.Guard.EnsureAuthorizedDocumentAsync(client, pageSessionId, ct).ConfigureAwait(false);
                        SiteAccessDecision preWriteTracker = entry.Guard.ValidateCurrentTarget();
                        if (!preWriteDocCtx.Decision.IsAuthorized || !preWriteTracker.IsAuthorized)
                        {
                            string reason = !preWriteDocCtx.Decision.IsAuthorized ? preWriteDocCtx.Decision.Reason : preWriteTracker.Reason;
                            return BuildResult(
                                scrolled ? OperationStatus.UnknownOutcome : OperationStatus.Rejected,
                                ErrorCode.ERR_NOT_AUTHORIZED,
                                operationId,
                                payload.Target.Generation,
                                workerEpoch,
                                dispatched: scrolled,
                                confirmed: false,
                                postcondition: $"写入前站点白名单重判拒绝: {reason}");
                        }

                        if (!string.Equals(preWriteDocCtx.PrimaryFrameId, docCtx.PrimaryFrameId, StringComparison.Ordinal) ||
                            !string.Equals(preWriteDocCtx.PrimaryLoaderId, docCtx.PrimaryLoaderId, StringComparison.Ordinal) ||
                            !string.Equals(ResolveExpectedDocumentUrl(preWriteDocCtx), expectedDocUrl, StringComparison.Ordinal))
                        {
                            return BuildResult(
                                scrolled ? OperationStatus.UnknownOutcome : OperationStatus.Rejected,
                                ErrorCode.ERR_STALE_TARGET,
                                operationId,
                                payload.Target.Generation,
                                workerEpoch,
                                dispatched: scrolled,
                                confirmed: false,
                                postcondition: "选择器 SetText 写入前主文档实例（loaderId/URL）发生变化，已中止写入。");
                        }

                        OperationResult setTextOutcome = await ExecuteBoundAtomicSetTextAsync(
                            client,
                            entry.Guard,
                            pageSessionId,
                            boundObjectId,
                            payload.TextValue ?? string.Empty,
                            expectedDocUrl,
                            expectedIdentityKey,
                            payload.ExpectCondition,
                            operationId,
                            payload.Target.Generation,
                            workerEpoch,
                            isCoordinateMode: false,
                            selectorHint: payload.CssSelector,
                            markSideEffectExecuted,
                            alreadyDispatched: scrolled,
                            ct).ConfigureAwait(false);

                        if (setTextOutcome.Envelope.Status == OperationStatus.Ok)
                        {
                            OperationResult? postSiteDeny = await VerifyPostActionSiteAuthorizedAsync(
                                client,
                                entry.Guard,
                                pageSessionId,
                                operationId,
                                payload.Target.Generation,
                                workerEpoch,
                                ct).ConfigureAwait(false);
                            if (postSiteDeny is not null)
                            {
                                return postSiteDeny;
                            }
                        }

                        return setTextOutcome;
                    }

                    case ActionKind.ScrollIntoView:
                        return BuildResult(
                            OperationStatus.Ok,
                            ErrorCode.None,
                            operationId,
                            payload.Target.Generation,
                            workerEpoch,
                            dispatched: true,
                            confirmed: true,
                            postcondition: $"CDP ScrollIntoView '{payload.CssSelector}' 已执行。");

                    default:
                        return BuildResult(
                            scrolled ? OperationStatus.UnknownOutcome : OperationStatus.Rejected,
                            ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                            operationId,
                            payload.Target.Generation,
                            workerEpoch,
                            dispatched: scrolled,
                            confirmed: false,
                            postcondition: $"Chromium CDP 暂不支持动作 '{payload.Action}'。");
                }
            }
        }
        finally
        {
            try
            {
                await client.SendCommandAsync(
                    "Runtime.releaseObject",
                    new { objectId = boundObjectId },
                    sessionId: pageSessionId,
                    timeout: TimeSpan.FromMilliseconds(500),
                    ct: CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private static bool VerifyBoundSnapshotMatchesAndSafe(
        JsonElement root,
        SiteAllowlistGuard guard,
        string expectedFingerprint,
        ActionKind action,
        bool scrolled,
        string operationId,
        long generation,
        int workerEpoch,
        string? expectedLoaderId,
        out OperationResult? denial)
    {
        if (root.TryGetProperty("isIframe", out JsonElement iframeEl) && iframeEl.GetBoolean())
        {
            string? iframeSrc = root.TryGetProperty("iframeSrc", out JsonElement srcEl) ? srcEl.GetString() : null;
            denial = BuildIframeRejectionResult(guard, iframeSrc, operationId, generation, workerEpoch, alreadyDispatched: scrolled);
            return false;
        }

        if (root.TryGetProperty("shadowTruncated", out JsonElement stEl) && stEl.GetBoolean())
        {
            denial = BuildResult(
                scrolled ? OperationStatus.UnknownOutcome : OperationStatus.Rejected,
                ErrorCode.ERR_SENSITIVE_TARGET,
                operationId,
                generation,
                workerEpoch,
                dispatched: scrolled,
                confirmed: false,
                postcondition: "目标节点涉及受限 Shadow DOM 边界或超过遍历上限，已阻断。");
            return false;
        }

        if (root.TryGetProperty("isPwd", out JsonElement pwdEl) && pwdEl.GetBoolean())
        {
            denial = BuildResult(
                scrolled ? OperationStatus.UnknownOutcome : OperationStatus.Rejected,
                ErrorCode.ERR_SENSITIVE_TARGET,
                operationId,
                generation,
                workerEpoch,
                dispatched: scrolled,
                confirmed: false,
                postcondition: "锁定的目标节点及其关联元素属于密码框，已阻断。");
            return false;
        }

        if (root.TryGetProperty("labelOverflow", out JsonElement loEl) && loEl.GetBoolean())
        {
            denial = BuildResult(
                scrolled ? OperationStatus.UnknownOutcome : OperationStatus.Rejected,
                ErrorCode.ERR_INVALID_ARGUMENT,
                operationId,
                generation,
                workerEpoch,
                dispatched: scrolled,
                confirmed: false,
                postcondition: "锁定的目标节点可访问标签文本超过安全上限 (65536)，按 fail-closed 拒绝。");
            return false;
        }

        if (root.TryGetProperty("disabled", out JsonElement disEl) && disEl.GetBoolean())
        {
            denial = BuildResult(
                scrolled ? OperationStatus.UnknownOutcome : OperationStatus.Rejected,
                ErrorCode.ERR_ELEMENT_DISABLED,
                operationId,
                generation,
                workerEpoch,
                dispatched: scrolled,
                confirmed: false,
                postcondition: "锁定的 DOM 节点当前处于禁用状态。");
            return false;
        }

        if (action == ActionKind.SetText &&
            !(root.TryGetProperty("editable", out JsonElement edEl) && edEl.GetBoolean()))
        {
            denial = BuildResult(
                scrolled ? OperationStatus.UnknownOutcome : OperationStatus.Rejected,
                ErrorCode.ERR_PATTERN_UNAVAILABLE,
                operationId,
                generation,
                workerEpoch,
                dispatched: scrolled,
                confirmed: false,
                postcondition: "锁定的 DOM 节点不支持文本输入。");
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedFingerprint))
        {
            string currentFp = ComputeProbeFingerprintHash(root, expectedLoaderId);
            if (!string.Equals(currentFp, expectedFingerprint, StringComparison.Ordinal))
            {
                denial = BuildResult(
                    scrolled ? OperationStatus.UnknownOutcome : OperationStatus.Rejected,
                    ErrorCode.ERR_STALE_TARGET,
                    operationId,
                    generation,
                    workerEpoch,
                    dispatched: scrolled,
                    confirmed: false,
                    postcondition: "滚动/锁定后目标 DOM 节点指纹发生漂移，已中止执行。");
                return false;
            }
        }

        denial = null;
        return true;
    }

    private static string ResolveExpectedDocumentUrl(AuthorizedDocumentContext docCtx) =>
        docCtx.DocumentUrl ?? docCtx.Decision.NormalizedUrl ?? string.Empty;

    private static OperationResult BuildIframeRejectionResult(
        SiteAllowlistGuard guard,
        string? iframeSrc,
        string operationId,
        long generation,
        int workerEpoch,
        bool alreadyDispatched)
    {
        bool unauthorizedOrBlank = string.IsNullOrWhiteSpace(iframeSrc) ||
            string.Equals(iframeSrc, "about:blank", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(iframeSrc, "about:srcdoc", StringComparison.OrdinalIgnoreCase) ||
            !guard.EvaluateUrl(iframeSrc).IsAuthorized;
        OperationStatus status = alreadyDispatched ? OperationStatus.UnknownOutcome : OperationStatus.Rejected;
        return BuildResult(
            status,
            unauthorizedOrBlank ? ErrorCode.ERR_NOT_AUTHORIZED : ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
            operationId,
            generation,
            workerEpoch,
            dispatched: alreadyDispatched,
            confirmed: false,
            postcondition: unauthorizedOrBlank
                ? $"目标命中未授权或空白嵌入式 iframe ({iframeSrc ?? "empty"})，按默认拒绝策略拦截。"
                : $"目标命中同源嵌入式 iframe ({iframeSrc})，受管单页会话无法穿透校验内部敏感状态，按 fail-closed 拒绝。");
    }

    private OperationResult MapAtomicClickRejection(
        JsonElement clickRoot,
        SiteAllowlistGuard guard,
        string operationId,
        long generation,
        int workerEpoch,
        bool isCoordinateMode,
        string? selectorHint,
        Action markSideEffectExecuted)
    {
        string stage = clickRoot.TryGetProperty("stage", out JsonElement sEl) ? sEl.GetString() ?? "pre" : "pre";
        bool hadSideEffect = !string.Equals(stage, "pre", StringComparison.Ordinal);
        if (hadSideEffect)
        {
            markSideEffectExecuted();
        }

        string reason = clickRoot.TryGetProperty("reason", out JsonElement rEl) ? rEl.GetString() ?? "unknown" : "unknown";
        if (string.Equals(reason, "iframe", StringComparison.Ordinal) ||
            string.Equals(reason, "hit_iframe", StringComparison.Ordinal))
        {
            string? iframeSrc = clickRoot.TryGetProperty("iframeSrc", out JsonElement srcEl) ? srcEl.GetString() : null;
            return BuildIframeRejectionResult(guard, iframeSrc, operationId, generation, workerEpoch, hadSideEffect);
        }

        ErrorCode err = reason switch
        {
            "doc_mismatch" => ErrorCode.ERR_NOT_AUTHORIZED,
            "ambiguous_selector" or "hit_ambiguous" => ErrorCode.ERR_AMBIGUOUS_TARGET,
            "is_pwd" or "hit_pwd" => ErrorCode.ERR_SENSITIVE_TARGET,
            "disabled" or "hit_disabled" => ErrorCode.ERR_ELEMENT_DISABLED,
            _ => ErrorCode.ERR_STALE_TARGET
        };

        string desc = reason switch
        {
            "doc_mismatch" => "隔离世界执行时检测到页面文档 URL 与授权重判上下文不一致，已阻断。",
            "ambiguous_selector" => $"选择器 '{selectorHint}' 命中多个元素，拒绝在非唯一目标上点击。",
            "hit_ambiguous" => isCoordinateMode
                ? "坐标中心命中位置不可达或存在冲突。"
                : $"选择器 '{selectorHint}' 矩形中心被遮挡或落到独立交互后代控件上，拒绝模糊触发。",
            "is_pwd" or "hit_pwd" => "目标或中心实际接收节点涉及密码输入框，已无条件阻断。",
            "disabled" or "hit_disabled" => "目标或中心实际接收节点处于禁用状态（disabled）。",
            "identity_changed" => "执行阶段目标身份键与预检绑定快照不一致，已中止点击。",
            _ => isCoordinateMode
                ? "坐标点击执行前未命中有效连通节点，已中止。"
                : $"选择器 '{selectorHint}' 在执行前节点已失效或不可见，已中止。"
        };

        return BuildResult(
            hadSideEffect ? OperationStatus.UnknownOutcome : OperationStatus.Rejected,
            err,
            operationId,
            generation,
            workerEpoch,
            dispatched: hadSideEffect,
            confirmed: false,
            postcondition: desc);
    }

    private static async Task<OperationResult> ExecuteBoundAtomicSetTextAsync(
        CdpPipeClient client,
        SiteAllowlistGuard guard,
        string pageSessionId,
        string targetObjectId,
        string text,
        string expectedDocumentUrl,
        string expectedIdentityKey,
        string? expectCondition,
        string operationId,
        long generation,
        int workerEpoch,
        bool isCoordinateMode,
        string? selectorHint,
        Action markSideEffectExecuted,
        bool alreadyDispatched,
        CancellationToken ct)
    {
        string atomicJson;
        try
        {
            atomicJson = await CallFunctionOnStringAsync(
                client,
                pageSessionId,
                targetObjectId,
                BrowserDomScripts.BuildBoundAtomicSetTextScript(),
                arguments: [new { value = new { value = text, expectedDocUrl = expectedDocumentUrl, expectedIdentityKey } }],
                ct: ct).ConfigureAwait(false);
        }
        catch
        {
            markSideEffectExecuted();
            throw;
        }

        using JsonDocument doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(atomicJson) ? "{}" : atomicJson);
        JsonElement root = doc.RootElement;
        if (!(root.TryGetProperty("ok", out JsonElement okEl) && okEl.GetBoolean()))
        {
            string stage = root.TryGetProperty("stage", out JsonElement sEl) ? sEl.GetString() ?? "post" : "post";
            bool isPreOnly = string.Equals(stage, "pre", StringComparison.Ordinal);
            if (!isPreOnly)
            {
                markSideEffectExecuted();
            }

            bool effectiveDispatched = alreadyDispatched || !isPreOnly;
            OperationStatus failStatus = effectiveDispatched
                ? OperationStatus.UnknownOutcome
                : OperationStatus.Rejected;

            string failReason = root.TryGetProperty("reason", out JsonElement rEl) ? rEl.GetString() ?? "unknown" : "unknown";
            ErrorCode err = failReason switch
            {
                "doc_mismatch" => ErrorCode.ERR_NOT_AUTHORIZED,
                "is_pwd" => ErrorCode.ERR_SENSITIVE_TARGET,
                "disabled" => ErrorCode.ERR_ELEMENT_DISABLED,
                "not_editable" => ErrorCode.ERR_PATTERN_UNAVAILABLE,
                "readback_mismatch" => ErrorCode.ERR_POSTCONDITION_FAILED,
                _ => ErrorCode.ERR_STALE_TARGET
            };
            return BuildResult(
                failStatus,
                err,
                operationId,
                generation,
                workerEpoch,
                dispatched: effectiveDispatched,
                confirmed: false,
                postcondition: effectiveDispatched
                    ? $"CDP 原子隔离世界 SetText 未能确认成功 (stage={stage}, reason={failReason})。"
                    : $"CDP SetText 聚焦前预检拒绝 (reason={failReason})。");
        }

        markSideEffectExecuted();

        string readback = root.TryGetProperty("value", out JsonElement valEl) ? valEl.GetString() ?? string.Empty : string.Empty;
        if (!string.Equals(readback, text, StringComparison.Ordinal))
        {
            return BuildResult(
                OperationStatus.UnknownOutcome,
                ErrorCode.ERR_POSTCONDITION_FAILED,
                operationId,
                generation,
                workerEpoch,
                dispatched: true,
                confirmed: false,
                postcondition: $"CDP SetText 回读与预期不一致 (expectedLen={text.Length}, actualLen={readback.Length})。");
        }

        if (!string.IsNullOrWhiteSpace(expectCondition) &&
            !readback.Contains(expectCondition, StringComparison.Ordinal))
        {
            return BuildResult(
                OperationStatus.UnknownOutcome,
                ErrorCode.ERR_POSTCONDITION_FAILED,
                operationId,
                generation,
                workerEpoch,
                dispatched: true,
                confirmed: false,
                postcondition: $"CDP SetText 回读未包含期望 expect 条件 (len={expectCondition.Length})。");
        }

        string okMsg = isCoordinateMode
            ? $"CDP 坐标文本输入已原子写回验证通过 (len={readback.Length})。"
            : $"CDP SetText '{selectorHint}' 已原子写回验证通过 (len={readback.Length})。";
        return BuildResult(
            OperationStatus.Ok,
            ErrorCode.None,
            operationId,
            generation,
            workerEpoch,
            dispatched: true,
            confirmed: true,
            postcondition: okMsg);
    }
}
