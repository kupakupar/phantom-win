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
    private static async Task<ChromiumViewportMetrics> ReadViewportMetricsAsync(
        CdpPipeClient client,
        string pageSessionId,
        long mainHwnd,
        FrameGeometry frameGeo,
        SiteAllowlistGuard guard,
        AuthorizedDocumentContext docCtx,
        CancellationToken ct)
    {
        CdpCommandResult layoutRes = await client.SendCommandAsync(
            "Page.getLayoutMetrics",
            sessionId: pageSessionId,
            ct: ct).ConfigureAwait(false);

        double visualScale = 1.0;
        double offsetX = 0.0;
        double offsetY = 0.0;
        double cssClientWidth = 0.0;
        double cssClientHeight = 0.0;

        if (layoutRes.Result.TryGetProperty("cssVisualViewport", out JsonElement cssViewport))
        {
            if (cssViewport.TryGetProperty("scale", out JsonElement s) && s.TryGetDouble(out double sv) && sv > 0)
            {
                visualScale = sv;
            }

            if (cssViewport.TryGetProperty("offsetX", out JsonElement ox) && ox.TryGetDouble(out double oxv))
            {
                offsetX = oxv;
            }

            if (cssViewport.TryGetProperty("offsetY", out JsonElement oy) && oy.TryGetDouble(out double oyv))
            {
                offsetY = oyv;
            }

            if (cssViewport.TryGetProperty("clientWidth", out JsonElement cw) && cw.TryGetDouble(out double cwv))
            {
                cssClientWidth = cwv;
            }

            if (cssViewport.TryGetProperty("clientHeight", out JsonElement ch) && ch.TryGetDouble(out double chv))
            {
                cssClientHeight = chv;
            }
        }

        double dpr = await EvaluateAuthorizedDoubleAsync(
            client,
            pageSessionId,
            guard,
            docCtx.PrimaryFrameId,
            ResolveExpectedDocumentUrl(docCtx),
            docCtx.PrimaryLoaderId,
            "window.devicePixelRatio || 1",
            ct).ConfigureAwait(false);
        if (dpr <= 0 || double.IsNaN(dpr) || double.IsInfinity(dpr))
        {
            dpr = 1.0;
        }

        WindowIdentityResolver.Win32ChildControlInfo? rwhInfo = mainHwnd != 0
            ? WindowIdentityResolver.FindFirstChildWindowByClass(mainHwnd, "Chrome_RenderWidgetHostHWND")
            : null;

        if (rwhInfo is not null && !rwhInfo.Bounds.IsEmpty)
        {
            return new ChromiumViewportMetrics(
                DevicePixelRatio: dpr,
                PageZoom: visualScale,
                ViewportClientSize: new PixelSize(rwhInfo.Bounds.Width, rwhInfo.Bounds.Height),
                ViewportOriginInClient: new ClientPx(
                    rwhInfo.Bounds.Left - frameGeo.ClientOrigin.X,
                    rwhInfo.Bounds.Top - frameGeo.ClientOrigin.Y),
                VisualViewportOffsetCss: new CssPx(offsetX, offsetY));
        }

        double effectiveScale = dpr * visualScale;
        int pixelW = Math.Max(1, cssClientWidth > 0
            ? (int)Math.Round(cssClientWidth * effectiveScale, MidpointRounding.AwayFromZero)
            : frameGeo.ExtFrameBounds.Right - frameGeo.ClientOrigin.X);
        int pixelH = Math.Max(1, cssClientHeight > 0
            ? (int)Math.Round(cssClientHeight * effectiveScale, MidpointRounding.AwayFromZero)
            : frameGeo.ExtFrameBounds.Bottom - frameGeo.ClientOrigin.Y);

        int fullClientW = Math.Max(pixelW, frameGeo.ExtFrameBounds.Right - frameGeo.ClientOrigin.X);
        int fullClientH = Math.Max(pixelH, frameGeo.ExtFrameBounds.Bottom - frameGeo.ClientOrigin.Y);
        int originX = Math.Max(0, (fullClientW - pixelW) / 2);
        int originY = Math.Max(0, fullClientH - pixelH);

        return new ChromiumViewportMetrics(
            DevicePixelRatio: dpr,
            PageZoom: visualScale,
            ViewportClientSize: new PixelSize(pixelW, pixelH),
            ViewportOriginInClient: new ClientPx(originX, originY),
            VisualViewportOffsetCss: new CssPx(offsetX, offsetY));
    }

    private static async Task<OperationResult?> VerifyPostActionSiteAuthorizedAsync(
        CdpPipeClient client,
        SiteAllowlistGuard guard,
        string pageSessionId,
        string operationId,
        long generation,
        int workerEpoch,
        CancellationToken ct)
    {
        AuthorizedDocumentContext postCtx = await guard.EnsureAuthorizedDocumentAsync(client, pageSessionId, ct).ConfigureAwait(false);
        SiteAccessDecision postTracker = guard.ValidateCurrentTarget();
        if (!postCtx.Decision.IsAuthorized || !postTracker.IsAuthorized)
        {
            string reason = !postCtx.Decision.IsAuthorized ? postCtx.Decision.Reason : postTracker.Reason;
            return BuildResult(
                OperationStatus.UnknownOutcome,
                ErrorCode.ERR_NOT_AUTHORIZED,
                operationId,
                generation,
                workerEpoch,
                dispatched: true,
                confirmed: false,
                postcondition: $"动作派发后站点白名单重判拒绝: {reason}");
        }

        return null;
    }

    private static async Task<(bool Ok, ErrorCode Error, string Detail, string PageSessionId)> ResolveAndVerifyBoundPageTargetAsync(
        ManagedBrowserEntry entry,
        long mainHwnd,
        CancellationToken ct)
    {
        CdpPipeClient client = entry.Session.Client;
        CdpCommandResult targetsRes = await client.SendCommandAsync("Target.getTargets", ct: ct).ConfigureAwait(false);
        var windowSiblingTargets = new List<string>();
        bool primaryPresent = false;

        if (targetsRes.Result.TryGetProperty("targetInfos", out JsonElement targetInfos) &&
            targetInfos.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in targetInfos.EnumerateArray())
            {
                string? type = item.TryGetProperty("type", out JsonElement t) ? t.GetString() : null;
                string? targetId = item.TryGetProperty("targetId", out JsonElement id) ? id.GetString() : null;
                if (!string.Equals(type, "page", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(targetId))
                {
                    continue;
                }

                if (string.Equals(targetId, entry.PrimaryTargetId, StringComparison.Ordinal))
                {
                    primaryPresent = true;
                }
                else
                {
                    windowSiblingTargets.Add(targetId);
                }
            }
        }

        if (!primaryPresent)
        {
            return (false, ErrorCode.ERR_STALE_TARGET, "托管浏览器初始绑定页面 Target 已关闭或被替换，请重新 launch_managed。", string.Empty);
        }

        // 强制校验 Target 所属 Chromium 窗口保持不变（缺失、异常或拆分为多窗均 fail-closed）
        if (!entry.PrimaryWindowId.HasValue)
        {
            return (false, ErrorCode.ERR_STALE_TARGET, "受管浏览器会话缺少有效的主窗口 windowId 绑定。", string.Empty);
        }

        int currentWindowId;
        try
        {
            CdpCommandResult winRes = await client.SendCommandAsync(
                "Browser.getWindowForTarget",
                new { targetId = entry.PrimaryTargetId },
                ct: ct).ConfigureAwait(false);
            if (!winRes.Result.TryGetProperty("windowId", out JsonElement winIdEl) ||
                !winIdEl.TryGetInt32(out currentWindowId))
            {
                return (false, ErrorCode.ERR_STALE_TARGET, "Browser.getWindowForTarget 未返回有效的 windowId，拒绝盲目操作。", string.Empty);
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return (false, ErrorCode.ERR_STALE_TARGET, "无法校验绑定页面 Target 所属 Chromium 窗口 ID，按 fail-closed 拒绝。", string.Empty);
        }

        if (currentWindowId != entry.PrimaryWindowId.Value)
        {
            return (false, ErrorCode.ERR_STALE_TARGET, "目标页面已移动至其他浏览器窗口，与原 windowRef 绑定不一致。", string.Empty);
        }

        if (!entry.Headless && mainHwnd == 0)
        {
            return (false, ErrorCode.ERR_STALE_WINDOW, "非无头托管浏览器缺少有效主窗口 HWND，拒绝执行页面操作。", string.Empty);
        }

        if (!entry.Headless)
        {
            int hwndPid = WindowIdentityResolver.GetWindowProcessId(mainHwnd);
            long browserStartTicks = WindowIdentityResolver.GetProcessStartTimeUtcTicks(entry.Session.Metadata.ProcessId);
            if (hwndPid <= 0 ||
                browserStartTicks <= 0 ||
                !WindowIdentityResolver.IsSameOrDescendantProcess(
                    entry.Session.Metadata.ProcessId,
                    browserStartTicks,
                    hwndPid))
            {
                return (false, ErrorCode.ERR_STALE_WINDOW, "主窗口句柄 PID 不再归属于当前托管浏览器进程树。", string.Empty);
            }

            if (WindowIdentityResolver.GetVisualState(mainHwnd) == WindowVisualState.Minimized)
            {
                return (false, ErrorCode.ERR_WINDOW_MINIMIZED, "托管浏览器主窗口处于最小化状态，按 fail-closed 拒绝继续交互。", string.Empty);
            }

            try
            {
                CdpCommandResult boundsRes = await client.SendCommandAsync(
                    "Browser.getWindowBounds",
                    new { windowId = entry.PrimaryWindowId.Value },
                    ct: ct).ConfigureAwait(false);
                if (!boundsRes.Result.TryGetProperty("bounds", out JsonElement boundsEl))
                {
                    return (false, ErrorCode.ERR_STALE_TARGET, "Browser.getWindowBounds 缺少 bounds，按 fail-closed 拒绝。", string.Empty);
                }

                string? winState = boundsEl.TryGetProperty("windowState", out JsonElement wsEl) ? wsEl.GetString() : null;
                if (string.Equals(winState, "minimized", StringComparison.OrdinalIgnoreCase))
                {
                    return (false, ErrorCode.ERR_WINDOW_MINIMIZED, "Browser.getWindowBounds 报告浏览器窗口处于最小化状态。", string.Empty);
                }

                if (!boundsEl.TryGetProperty("left", out JsonElement blEl) || !blEl.TryGetInt32(out int bl) ||
                    !boundsEl.TryGetProperty("top", out JsonElement btEl) || !btEl.TryGetInt32(out int bt) ||
                    !boundsEl.TryGetProperty("width", out JsonElement bwEl) || !bwEl.TryGetInt32(out int bw) ||
                    !boundsEl.TryGetProperty("height", out JsonElement bhEl) || !bhEl.TryGetInt32(out int bh) ||
                    bw <= 0 || bh <= 0)
                {
                    return (false, ErrorCode.ERR_STALE_TARGET, "Browser.getWindowBounds 缺少完整四维坐标或尺寸为空，按 fail-closed 拒绝。", string.Empty);
                }

                var cdpDipBounds = new ScreenRect(bl, bt, bl + bw, bt + bh);
                const double tolerancePx = 16.0;
                if (!WindowIdentityResolver.MatchesChromiumWindowBounds(mainHwnd, cdpDipBounds, tolerancePx))
                {
                    return (false, ErrorCode.ERR_STALE_TARGET, "Browser.getWindowBounds 全四维位置尺寸与主窗口 HWND 不匹配。", string.Empty);
                }

                // 核查同进程树内不存在第二个均匹配同一份 CDP 窗口矩形的可见顶层窗口，杜绝 ±14px 双侧容差或同尺寸多窗歧义
                IReadOnlyList<long> topWindows = WindowIdentityResolver.EnumerateTopLevelWindows();
                foreach (long candidateHwnd in topWindows)
                {
                    if (candidateHwnd == mainHwnd || candidateHwnd == 0)
                    {
                        continue;
                    }

                    int candPid = WindowIdentityResolver.GetWindowProcessId(candidateHwnd);
                    if (candPid <= 0 ||
                        !WindowIdentityResolver.IsSameOrDescendantProcess(entry.Session.Metadata.ProcessId, browserStartTicks, candPid))
                    {
                        continue;
                    }

                    if (WindowIdentityResolver.GetVisualState(candidateHwnd) is WindowVisualState.Minimized or WindowVisualState.Cloaked)
                    {
                        continue;
                    }

                    if (WindowIdentityResolver.MatchesChromiumWindowBounds(candidateHwnd, cdpDipBounds, tolerancePx))
                    {
                        return (false, ErrorCode.ERR_AMBIGUOUS_TARGET, "同浏览器进程树存在多个均匹配同矩形的可见顶层窗口，按 fail-closed 拒绝。", string.Empty);
                    }
                }
            }
            catch (CdpException) when (!ct.IsCancellationRequested)
            {
                return (false, ErrorCode.ERR_STALE_TARGET, "Browser.getWindowBounds 核验窗口绑定失败，拒绝继续执行。", string.Empty);
            }
        }

        // 若同进程同窗口新增了标签页，检查绑定页是否仍处于当前激活可见状态（未被 target=_blank 遮挡）
        string visState = await EvaluateReadOnlySystemStateAsync(client, entry.PageSessionId, "document.visibilityState || 'visible'", ct).ConfigureAwait(false);
        if (windowSiblingTargets.Count > 0 && string.Equals(visState, "hidden", StringComparison.OrdinalIgnoreCase))
        {
            foreach (string siblingId in windowSiblingTargets)
            {
                try
                {
                    CdpCommandResult sibWin = await client.SendCommandAsync(
                        "Browser.getWindowForTarget",
                        new { targetId = siblingId },
                        ct: ct).ConfigureAwait(false);
                    if (!sibWin.Result.TryGetProperty("windowId", out JsonElement sibWinIdEl) ||
                        !sibWinIdEl.TryGetInt32(out int sibWindowId))
                    {
                        return (false, ErrorCode.ERR_STALE_TARGET, "存在未知归属的新建页面且当前绑定页已隐藏，拒绝误打后台标签页。", string.Empty);
                    }

                    if (sibWindowId == entry.PrimaryWindowId.Value)
                    {
                        return (false, ErrorCode.ERR_STALE_TARGET, "同窗口已切换到新标签页（如 target=_blank），原绑定页面已退居后台，拒绝误打旧标签页。", string.Empty);
                    }
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    return (false, ErrorCode.ERR_STALE_TARGET, "存在不可查询窗口归属的并行页面且当前绑定页已退居后台，按 fail-closed 拒绝。", string.Empty);
                }
            }
        }

        // 验证 PageSessionId 活跃响应
        try
        {
            CdpCommandResult ping = await client.SendCommandAsync(
                "Runtime.evaluate",
                new { expression = "1", returnByValue = true },
                sessionId: entry.PageSessionId,
                timeout: TimeSpan.FromSeconds(2),
                ct: ct).ConfigureAwait(false);
            if (ping.Result.ValueKind != JsonValueKind.Object)
            {
                return (false, ErrorCode.ERR_STALE_TARGET, "绑定页面 CDP 会话已失活。", string.Empty);
            }
        }
        catch (CdpException)
        {
            return (false, ErrorCode.ERR_STALE_TARGET, "绑定页面 CDP 会话不可达。", string.Empty);
        }

        return (true, ErrorCode.None, string.Empty, entry.PageSessionId);
    }

    private static async Task<ScreenRect?> TryGetChromiumWindowBoundsAsync(
        CdpPipeClient client,
        int windowId,
        CancellationToken ct)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                CdpCommandResult res = await client.SendCommandAsync(
                    "Browser.getWindowBounds",
                    new { windowId },
                    timeout: TimeSpan.FromSeconds(2),
                    ct: ct).ConfigureAwait(false);
                if (res.Result.TryGetProperty("bounds", out JsonElement boundsEl) &&
                    boundsEl.TryGetProperty("left", out JsonElement blEl) && blEl.TryGetInt32(out int left) &&
                    boundsEl.TryGetProperty("top", out JsonElement btEl) && btEl.TryGetInt32(out int top) &&
                    boundsEl.TryGetProperty("width", out JsonElement bwEl) && bwEl.TryGetInt32(out int width) &&
                    boundsEl.TryGetProperty("height", out JsonElement bhEl) && bhEl.TryGetInt32(out int height) &&
                    width > 0 && height > 0)
                {
                    return new ScreenRect(left, top, left + width, top + height);
                }
            }
            catch
            {
            }

            if (attempt < 4)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }

        return null;
    }

    private static string NormalizeUriIgnoringFragment(Uri uri)
    {
        if (string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Scheme, "ws", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
        {
            string authority = uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
            return string.Concat(authority, uri.PathAndQuery);
        }

        return new UriBuilder(uri)
        {
            Fragment = string.Empty,
            Scheme = uri.Scheme.ToLowerInvariant(),
            Host = uri.Host.ToLowerInvariant()
        }.Uri.AbsoluteUri;
    }

    private static async Task<(string TargetId, string PageSessionId, int? WindowId)> AttachInitialPageTargetAsync(
        CdpPipeClient client,
        Uri? expectedUri,
        CancellationToken ct)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(8);
        string? candidateTargetId = null;
        bool sawAnyPageTargets = false;
        int lastAllPageTargetsCount = 0;
        int lastAuthorityMatchesCount = 0;
        string? expectedNormalizedUri = expectedUri is null ? null : NormalizeUriIgnoringFragment(expectedUri);
        string? expectedAuthority = expectedUri?.GetLeftPart(UriPartial.Authority);

        while (DateTimeOffset.UtcNow < deadline)
        {
            var exactMatches = new List<string>();
            var authorityMatches = new List<string>();
            var allPageTargets = new List<string>();

            CdpCommandResult targetsRes = await client.SendCommandAsync("Target.getTargets", ct: ct).ConfigureAwait(false);
            if (targetsRes.Result.TryGetProperty("targetInfos", out JsonElement targetInfos) &&
                targetInfos.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in targetInfos.EnumerateArray())
                {
                    string? type = item.TryGetProperty("type", out JsonElement t) ? t.GetString() : null;
                    string? targetId = item.TryGetProperty("targetId", out JsonElement id) ? id.GetString() : null;
                    string? url = item.TryGetProperty("url", out JsonElement u) ? u.GetString() : null;
                    if (!string.Equals(type, "page", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(targetId))
                    {
                        continue;
                    }

                    allPageTargets.Add(targetId);
                    if (expectedNormalizedUri is not null && expectedAuthority is not null)
                    {
                        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? actualUri))
                        {
                            if (string.Equals(NormalizeUriIgnoringFragment(actualUri), expectedNormalizedUri, StringComparison.Ordinal))
                            {
                                exactMatches.Add(targetId);
                            }
                            else if (string.Equals(actualUri.GetLeftPart(UriPartial.Authority), expectedAuthority, StringComparison.OrdinalIgnoreCase))
                            {
                                authorityMatches.Add(targetId);
                            }
                        }
                    }
                }
            }

            if (allPageTargets.Count > 0)
            {
                sawAnyPageTargets = true;
            }

            lastAllPageTargetsCount = allPageTargets.Count;
            lastAuthorityMatchesCount = authorityMatches.Count;

            if (expectedNormalizedUri is not null)
            {
                if (exactMatches.Count > 1)
                {
                    throw new CdpException(ErrorCode.ERR_AMBIGUOUS_TARGET, "存在多个与 initialUrl 完全匹配的页面目标，按 fail-closed 拒绝歧义绑定。", dispatched: true);
                }

                if (exactMatches.Count == 1)
                {
                    candidateTargetId = exactMatches[0];
                    break;
                }

                if (authorityMatches.Count > 1)
                {
                    throw new CdpException(ErrorCode.ERR_AMBIGUOUS_TARGET, "存在多个同 Origin 候选页面，按 fail-closed 拒绝盲选。", dispatched: true);
                }

                if (authorityMatches.Count == 1 && allPageTargets.Count == 1)
                {
                    candidateTargetId = authorityMatches[0];
                    break;
                }
            }
            else
            {
                if (allPageTargets.Count > 1)
                {
                    throw new CdpException(ErrorCode.ERR_AMBIGUOUS_TARGET, "未指定 initialUrl 且存在多个页面目标，按 fail-closed 拒绝歧义绑定。", dispatched: true);
                }

                if (allPageTargets.Count == 1)
                {
                    candidateTargetId = allPageTargets[0];
                    break;
                }
            }

            await Task.Delay(50, ct).ConfigureAwait(false);
        }

        if (candidateTargetId is null)
        {
            if (sawAnyPageTargets || lastAllPageTargetsCount > 0)
            {
                throw new CdpException(
                    lastAllPageTargetsCount > 1 || lastAuthorityMatchesCount > 0
                        ? ErrorCode.ERR_AMBIGUOUS_TARGET
                        : ErrorCode.ERR_STALE_TARGET,
                    "浏览器存在页面目标但无法与 initialUrl 唯一匹配绑定，拒绝创建新标签页或回退到 about:blank。",
                    dispatched: true);
            }

            CdpCommandResult created = await client.SendCommandAsync(
                "Target.createTarget",
                new { url = expectedUri?.AbsoluteUri ?? "about:blank" },
                ct: ct).ConfigureAwait(false);
            candidateTargetId = created.Result.GetProperty("targetId").GetString()
                ?? throw new CdpException(ErrorCode.ERR_STALE_TARGET, "Target.createTarget 未返回 targetId。", dispatched: true);
        }

        CdpCommandResult attached = await client.SendCommandAsync(
            "Target.attachToTarget",
            new { targetId = candidateTargetId, flatten = true },
            ct: ct).ConfigureAwait(false);

        string sessionId = attached.Result.GetProperty("sessionId").GetString()
            ?? throw new CdpException(ErrorCode.ERR_STALE_TARGET, "Target.attachToTarget 未返回 sessionId。", dispatched: true);

        int windowId;
        try
        {
            CdpCommandResult winRes = await client.SendCommandAsync(
                "Browser.getWindowForTarget",
                new { targetId = candidateTargetId },
                ct: ct).ConfigureAwait(false);
            if (!winRes.Result.TryGetProperty("windowId", out JsonElement widEl) || !widEl.TryGetInt32(out windowId))
            {
                throw new CdpException(ErrorCode.ERR_STALE_TARGET, "Browser.getWindowForTarget 未返回初始窗口 windowId，按 fail-closed 拒绝绑定。", dispatched: true);
            }
        }
        catch (CdpException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new CdpException(ErrorCode.ERR_STALE_TARGET, $"获取初始绑定页面 windowId 失败: {ex.Message}", dispatched: true);
        }

        return (candidateTargetId, sessionId, windowId);
    }

    private static async Task<SiteAccessDecision> EnsureInitialNavigationAuthorizedAsync(
        CdpPipeClient client,
        SiteAllowlistGuard guard,
        string pageSessionId,
        Uri expectedUri,
        CancellationToken ct)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
        SiteAccessDecision latest = await guard.EnsureAuthorizedAndRevalidateAsync(client, pageSessionId, ct).ConfigureAwait(false);

        while (!latest.IsAuthorized && DateTimeOffset.UtcNow < deadline)
        {
            if (string.Equals(latest.NormalizedUrl, "about:blank", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrEmpty(latest.NormalizedUrl))
            {
                await Task.Delay(60, ct).ConfigureAwait(false);
                latest = await guard.EnsureAuthorizedAndRevalidateAsync(client, pageSessionId, ct).ConfigureAwait(false);
                continue;
            }

            break;
        }

        if (!latest.IsAuthorized &&
            (string.Equals(latest.NormalizedUrl, "about:blank", StringComparison.OrdinalIgnoreCase) ||
             string.IsNullOrEmpty(latest.NormalizedUrl)))
        {
            await client.SendCommandAsync("Page.navigate", new { url = expectedUri.AbsoluteUri }, sessionId: pageSessionId, ct: ct).ConfigureAwait(false);
            await WaitForPageSettledAsync(client, pageSessionId, ct).ConfigureAwait(false);
            latest = await guard.EnsureAuthorizedAndRevalidateAsync(client, pageSessionId, ct).ConfigureAwait(false);
        }

        return latest;
    }

    private static async Task WaitForPageSettledAsync(CdpPipeClient client, string pageSessionId, CancellationToken ct)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(4);
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                string state = await EvaluateReadOnlySystemStateAsync(client, pageSessionId, "document.readyState", ct).ConfigureAwait(false);
                if (string.Equals(state, "complete", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(state, "interactive", StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
            catch
            {
            }

            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> CreateAuthorizedIsolatedWorldAsync(
        CdpPipeClient client,
        string pageSessionId,
        SiteAllowlistGuard guard,
        string expectedFrameId,
        string? expectedDocumentUrl,
        string? expectedLoaderId,
        CancellationToken ct)
    {
        AuthorizedDocumentContext ctx = await guard.EnsureAuthorizedDocumentAsync(client, pageSessionId, ct).ConfigureAwait(false);
        SiteAccessDecision trackerDecision = guard.ValidateCurrentTarget();
        if (!ctx.Decision.IsAuthorized || !trackerDecision.IsAuthorized)
        {
            string reason = !ctx.Decision.IsAuthorized ? ctx.Decision.Reason : trackerDecision.Reason;
            throw new CdpException(ErrorCode.ERR_NOT_AUTHORIZED, $"创建隔离世界前站点白名单重判拒绝: {reason}", dispatched: false);
        }

        string frameId = ctx.PrimaryFrameId;
        if (!string.IsNullOrWhiteSpace(expectedFrameId) &&
            !string.Equals(frameId, expectedFrameId, StringComparison.Ordinal))
        {
            throw new CdpException(ErrorCode.ERR_NOT_AUTHORIZED, "主文档 FrameId 与已授权上下文不匹配，拒绝创建隔离世界。", dispatched: false);
        }

        if (string.IsNullOrWhiteSpace(ctx.PrimaryLoaderId) ||
            (!string.IsNullOrWhiteSpace(expectedLoaderId) &&
             !string.Equals(ctx.PrimaryLoaderId, expectedLoaderId, StringComparison.Ordinal)))
        {
            throw new CdpException(ErrorCode.ERR_STALE_TARGET, "主文档 loaderId 已变更（页面可能已重载），拒绝创建隔离世界。", dispatched: false);
        }

        string? currentDocUrl = ResolveExpectedDocumentUrl(ctx);
        if (!string.IsNullOrWhiteSpace(expectedDocumentUrl) &&
            !string.Equals(currentDocUrl, expectedDocumentUrl, StringComparison.Ordinal))
        {
            throw new CdpException(ErrorCode.ERR_NOT_AUTHORIZED, "主文档 URL 在创建隔离世界前发生漂移，拒绝绑定旧文档。", dispatched: false);
        }

        CdpCommandResult worldRes = await client.SendCommandAsync(
            "Page.createIsolatedWorld",
            new { frameId, worldName = "phantomwin_isolated" },
            sessionId: pageSessionId,
            ct: ct).ConfigureAwait(false);

        if (!worldRes.Result.TryGetProperty("executionContextId", out JsonElement ctxEl) ||
            !ctxEl.TryGetInt32(out int ctxId) ||
            ctxId <= 0)
        {
            throw new CdpException(ErrorCode.ERR_STALE_TARGET, "Page.createIsolatedWorld 未返回有效的 executionContextId。", dispatched: false);
        }

        AuthorizedDocumentContext postWorldCtx = await guard.EnsureAuthorizedDocumentAsync(client, pageSessionId, ct).ConfigureAwait(false);
        SiteAccessDecision postTrackerDecision = guard.ValidateCurrentTarget();
        if (!postWorldCtx.Decision.IsAuthorized || !postTrackerDecision.IsAuthorized)
        {
            string reason = !postWorldCtx.Decision.IsAuthorized ? postWorldCtx.Decision.Reason : postTrackerDecision.Reason;
            throw new CdpException(ErrorCode.ERR_NOT_AUTHORIZED, $"创建隔离世界后站点白名单重判拒绝: {reason}", dispatched: false);
        }

        if (!string.Equals(postWorldCtx.PrimaryFrameId, frameId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(postWorldCtx.PrimaryLoaderId) ||
            !string.Equals(postWorldCtx.PrimaryLoaderId, ctx.PrimaryLoaderId, StringComparison.Ordinal) ||
            (!string.IsNullOrWhiteSpace(expectedLoaderId) &&
             !string.Equals(postWorldCtx.PrimaryLoaderId, expectedLoaderId, StringComparison.Ordinal)) ||
            !string.Equals(ResolveExpectedDocumentUrl(postWorldCtx), currentDocUrl, StringComparison.Ordinal))
        {
            throw new CdpException(ErrorCode.ERR_STALE_TARGET, "Page.createIsolatedWorld 返回期间主文档实例（loaderId/URL）发生变化，按 fail-closed 拒绝。", dispatched: false);
        }

        string actualHref = await EvaluateStringInContextAsync(
            client,
            pageSessionId,
            ctxId,
            "(() => String(window.location && window.location.href || ''))()",
            ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(actualHref) ||
            (!string.IsNullOrWhiteSpace(expectedDocumentUrl) && !string.Equals(actualHref, expectedDocumentUrl, StringComparison.Ordinal)) ||
            !guard.EvaluateUrl(actualHref).IsAuthorized)
        {
            throw new CdpException(
                ErrorCode.ERR_NOT_AUTHORIZED,
                $"隔离世界实际文档地址 '{actualHref}' 与已授权绑定文档不匹配，按 fail-closed 拦截。",
                dispatched: false);
        }

        return ctxId;
    }

    private static async Task<string> EvaluateReadOnlySystemStateAsync(
        CdpPipeClient client,
        string pageSessionId,
        string expression,
        CancellationToken ct)
    {
        CdpCommandResult ftRes = await client.SendCommandAsync(
            "Page.getFrameTree",
            parameters: null,
            sessionId: pageSessionId,
            ct: ct).ConfigureAwait(false);
        string frameId = ftRes.Result.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString()
            ?? throw new CdpException(ErrorCode.ERR_STALE_TARGET, "Page.getFrameTree 未返回主框架 frameId。");

        CdpCommandResult worldRes = await client.SendCommandAsync(
            "Page.createIsolatedWorld",
            new { frameId, worldName = "phantomwin_isolated" },
            sessionId: pageSessionId,
            ct: ct).ConfigureAwait(false);
        if (!worldRes.Result.TryGetProperty("executionContextId", out JsonElement ctxEl) ||
            !ctxEl.TryGetInt32(out int ctxId) ||
            ctxId <= 0)
        {
            throw new CdpException(ErrorCode.ERR_STALE_TARGET, "Page.createIsolatedWorld 未返回有效的 executionContextId。");
        }

        return await EvaluateStringInContextAsync(client, pageSessionId, ctxId, expression, ct).ConfigureAwait(false);
    }

    private static async Task<string> EvaluateStringInContextAsync(
        CdpPipeClient client,
        string pageSessionId,
        int ctxId,
        string expression,
        CancellationToken ct)
    {
        CdpCommandResult res = await client.SendCommandAsync(
            "Runtime.evaluate",
            new { expression, contextId = ctxId, returnByValue = true },
            sessionId: pageSessionId,
            ct: ct).ConfigureAwait(false);

        if (res.Result.TryGetProperty("result", out JsonElement valObj) &&
            valObj.TryGetProperty("value", out JsonElement valueElem))
        {
            return valueElem.ValueKind == JsonValueKind.String
                ? valueElem.GetString() ?? string.Empty
                : valueElem.ToString();
        }

        return string.Empty;
    }

    private static async Task<string> EvaluateAuthorizedStringAsync(
        CdpPipeClient client,
        string pageSessionId,
        SiteAllowlistGuard guard,
        string expectedFrameId,
        string? expectedDocumentUrl,
        string? expectedLoaderId,
        string expression,
        CancellationToken ct)
    {
        int ctxId = await CreateAuthorizedIsolatedWorldAsync(
            client,
            pageSessionId,
            guard,
            expectedFrameId,
            expectedDocumentUrl,
            expectedLoaderId,
            ct).ConfigureAwait(false);
        return await EvaluateStringInContextAsync(client, pageSessionId, ctxId, expression, ct).ConfigureAwait(false);
    }

    private static async Task<double> EvaluateAuthorizedDoubleAsync(
        CdpPipeClient client,
        string pageSessionId,
        SiteAllowlistGuard guard,
        string expectedFrameId,
        string? expectedDocumentUrl,
        string? expectedLoaderId,
        string expression,
        CancellationToken ct)
    {
        int ctxId = await CreateAuthorizedIsolatedWorldAsync(
            client,
            pageSessionId,
            guard,
            expectedFrameId,
            expectedDocumentUrl,
            expectedLoaderId,
            ct).ConfigureAwait(false);
        CdpCommandResult res = await client.SendCommandAsync(
            "Runtime.evaluate",
            new { expression, contextId = ctxId, returnByValue = true },
            sessionId: pageSessionId,
            ct: ct).ConfigureAwait(false);

        if (res.Result.TryGetProperty("result", out JsonElement valObj) &&
            valObj.TryGetProperty("value", out JsonElement valueElem) &&
            valueElem.TryGetDouble(out double d))
        {
            return d;
        }

        return 1.0;
    }

    private static async Task<string> CallFunctionOnStringAsync(
        CdpPipeClient client,
        string pageSessionId,
        string objectId,
        string functionDeclaration,
        CancellationToken ct,
        object[]? arguments = null)
    {
        CdpCommandResult res = arguments is { Length: > 0 }
            ? await client.SendCommandAsync(
                "Runtime.callFunctionOn",
                new { objectId, functionDeclaration, arguments, returnByValue = true },
                sessionId: pageSessionId,
                ct: ct).ConfigureAwait(false)
            : await client.SendCommandAsync(
                "Runtime.callFunctionOn",
                new { objectId, functionDeclaration, returnByValue = true },
                sessionId: pageSessionId,
                ct: ct).ConfigureAwait(false);

        if (res.Result.TryGetProperty("exceptionDetails", out JsonElement _))
        {
            return string.Empty;
        }

        if (res.Result.TryGetProperty("result", out JsonElement valObj) &&
            valObj.TryGetProperty("value", out JsonElement valueElem))
        {
            return valueElem.ValueKind == JsonValueKind.String
                ? valueElem.GetString() ?? string.Empty
                : valueElem.ToString();
        }

        return string.Empty;
    }

    private static List<SiteAllowlistRule> BuildAllowlistRules(
        IReadOnlyList<string>? allowedOrigins,
        IReadOnlyList<string>? allowedHostPatterns)
    {
        var rules = new List<SiteAllowlistRule>();
        if (allowedOrigins is not null)
        {
            foreach (string raw in allowedOrigins)
            {
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    rules.Add(new SiteAllowlistRule { Origin = raw.Trim() });
                }
            }
        }

        if (allowedHostPatterns is not null)
        {
            foreach (string raw in allowedHostPatterns)
            {
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    rules.Add(new SiteAllowlistRule { HostPattern = raw.Trim() });
                }
            }
        }

        return rules;
    }

    private static OperationResult BuildResult(
        OperationStatus status,
        ErrorCode reason,
        string operationId,
        long generation,
        int workerEpoch,
        bool dispatched,
        bool confirmed,
        string? postcondition)
    {
        var envelope = new OperationEnvelope(
            Status: status,
            Reason: reason,
            OperationId: operationId,
            WindowRef: null,
            Generation: generation,
            WorkerEpoch: workerEpoch);

        return new OperationResult(
            Envelope: envelope,
            Dispatched: dispatched,
            Confirmed: confirmed,
            Tier: TierName,
            Guard: GuardVerdict.Unobserved,
            Postcondition: postcondition,
            Candidates: null);
    }

    private static async Task<bool> CheckBodyContainsExpectAsync(
        CdpPipeClient client,
        SiteAllowlistGuard guard,
        string pageSessionId,
        string expectCondition,
        CancellationToken ct)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            AuthorizedDocumentContext pollCtx = await guard.EnsureAuthorizedDocumentAsync(client, pageSessionId, ct).ConfigureAwait(false);
            SiteAccessDecision tracker = guard.ValidateCurrentTarget();
            if (!pollCtx.Decision.IsAuthorized || !tracker.IsAuthorized)
            {
                string reason = !pollCtx.Decision.IsAuthorized ? pollCtx.Decision.Reason : tracker.Reason;
                throw new CdpException(ErrorCode.ERR_NOT_AUTHORIZED, $"期望状态校验期间站点白名单重判拒绝: {reason}", dispatched: true);
            }

            string bodyText = await EvaluateAuthorizedStringAsync(
                client,
                pageSessionId,
                guard,
                pollCtx.PrimaryFrameId,
                ResolveExpectedDocumentUrl(pollCtx),
                pollCtx.PrimaryLoaderId,
                "(() => document.body ? (document.body.innerText || document.body.textContent || '') : '')()",
                ct).ConfigureAwait(false);
            if (bodyText.Contains(expectCondition, StringComparison.Ordinal))
            {
                return true;
            }

            if (attempt < 2)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
        }

        return false;
    }

    private static ObservedElement BuildCandidateFromProbeJson(JsonElement root, long generation, bool isPassword, string? primaryLoaderId)
    {
        string tag = root.TryGetProperty("tag", out JsonElement t) ? t.GetString() ?? string.Empty : string.Empty;
        string domId = root.TryGetProperty("domId", out JsonElement id) ? id.GetString() ?? string.Empty : string.Empty;
        string label = root.TryGetProperty("label", out JsonElement l) ? l.GetString() ?? string.Empty : string.Empty;
        if (string.IsNullOrEmpty(label) && root.TryGetProperty("fullLabel", out JsonElement fl))
        {
            label = fl.GetString() ?? string.Empty;
        }
        string valuePreview = root.TryGetProperty("valuePreview", out JsonElement vp) ? vp.GetString() ?? string.Empty : string.Empty;
        string fpHash = ComputeProbeFingerprintHash(root, primaryLoaderId);

        return new ObservedElement(
            Ref: default,
            Fingerprint: new ElementFingerprint(
                RuntimeId: [0],
                ControlType: tag,
                AutomationId: domId,
                Name: label,
                AncestorPathHash: fpHash,
                WindowGeneration: generation,
                Bounds: default),
            IsEnabled: !(root.TryGetProperty("disabled", out JsonElement dis) && dis.GetBoolean()),
            IsOffscreen: false,
            IsPassword: isPassword,
            SupportedActions: [ActionKind.Click, ActionKind.Invoke, ActionKind.SetText],
            SafeValuePreview: isPassword ? null : valuePreview);
    }

    private static string ComputeProbeFingerprintHash(JsonElement root, string? primaryLoaderId)
    {
        string loaderId = primaryLoaderId ?? string.Empty;
        string tag = root.TryGetProperty("tag", out JsonElement t) ? t.GetString() ?? string.Empty : string.Empty;
        string domId = root.TryGetProperty("domId", out JsonElement id) ? id.GetString() ?? string.Empty : string.Empty;
        string name = root.TryGetProperty("attrName", out JsonElement nm) ? nm.GetString() ?? string.Empty : string.Empty;
        string type = root.TryGetProperty("attrType", out JsonElement tp) ? tp.GetString() ?? string.Empty : string.Empty;
        string role = root.TryGetProperty("attrRole", out JsonElement rl) ? rl.GetString() ?? string.Empty : string.Empty;
        string identityKey = root.TryGetProperty("identityKey", out JsonElement ik) ? ik.GetString() ?? string.Empty : string.Empty;
        string domPath = root.TryGetProperty("domPath", out JsonElement dp) ? dp.GetString() ?? string.Empty : string.Empty;
        int w = root.TryGetProperty("width", out JsonElement we) && we.TryGetInt32(out int wi) ? wi : 0;
        int h = root.TryGetProperty("height", out JsonElement he) && he.TryGetInt32(out int hi) ? hi : 0;
        return ComputeFingerprintHash($"{loaderId}|{tag}|{domId}|{name}|{type}|{role}|{identityKey}|{domPath}|{w}:{h}");
    }

    private static string ComputeFingerprintHash(string raw)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexStringLower(hash);
    }
}
