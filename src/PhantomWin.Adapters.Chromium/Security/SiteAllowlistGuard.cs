using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using PhantomWin.Adapters.Chromium.Cdp;
using PhantomWin.Contracts.Errors;

namespace PhantomWin.Adapters.Chromium.Security;

/// <summary>单条站点白名单规则。</summary>
public sealed record SiteAllowlistRule
{
    public string? Origin { get; init; }
    public string? HostPattern { get; init; }
    public IReadOnlyList<string> AllowedSchemes { get; init; } = ["http", "https"];
}

/// <summary>站点访问白名单策略（默认拒绝）。</summary>
public sealed record SiteAllowlistPolicy
{
    public IReadOnlyList<SiteAllowlistRule> Rules { get; init; } = [];
    public bool RequireSameOriginAsInitial { get; init; }
    public bool AllowAboutBlank { get; init; }
}

/// <summary>站点授权校验结果。</summary>
public sealed record SiteAccessDecision(
    bool IsAuthorized,
    ErrorCode ErrorCode,
    string? NormalizedUrl,
    string? NormalizedOrigin,
    string? Host,
    string Reason);

/// <summary>记录的未授权导航或跨域跳转拦截事件。</summary>
public sealed record SiteNavigationRejection(
    string SourceEvent,
    string? TargetOrFrameId,
    string? Url,
    ErrorCode ErrorCode,
    string Reason,
    DateTimeOffset OccurredAtUtc);

/// <summary>主文档经无竞态重判后确认的绑定上下文。</summary>
public sealed record AuthorizedDocumentContext(
    SiteAccessDecision Decision,
    string PrimaryFrameId,
    string? DocumentUrl,
    string? PrimaryLoaderId = null);

/// <summary>
/// 站点 Origin / Host 白名单与导航后强制重判守卫：
/// 1. 监听 CDP 导航事件（<c>Page.frameNavigated</c>、<c>Page.navigatedWithinDocument</c>、<c>Target.targetInfoChanged</c> 等）；
/// 2. 每次导航变更后立即重新判定白名单，若发生非白名单或跨域跳转，立即拒绝并返回 <see cref="ErrorCode.ERR_NOT_AUTHORIZED"/>；
/// 3. 默认拒绝（空白名单或尚未观测到合法导航前一律 fail-closed）。
/// </summary>
public sealed class SiteAllowlistGuard
{
    private readonly SiteAllowlistPolicy _policy;
    private readonly List<CompiledRule> _compiledRules;
    private readonly object _stateLock = new();
    private readonly Dictionary<string, FrameNavigationState> _frameStates = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<SiteNavigationRejection> _rejections = new();

    private string? _initialAuthorizedOrigin;
    private string? _boundPrimaryTargetId;
    private string? _primaryFrameId;
    private string? _lastObservedUrl;
    private SiteAccessDecision? _lastPrimaryDecision;
    private bool _hasObservedNonBlankPrimaryNavigation;
    private long _navigationEventSeq;

    public SiteAllowlistGuard(SiteAllowlistPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        _policy = policy;
        _compiledRules = CompileRules(policy.Rules);
    }

    public event Action<SiteNavigationRejection>? NavigationRejected;

    public string? InitialAuthorizedOrigin
    {
        get
        {
            lock (_stateLock)
            {
                return _initialAuthorizedOrigin;
            }
        }
    }

    public string? LastObservedUrl
    {
        get
        {
            lock (_stateLock)
            {
                return _lastObservedUrl;
            }
        }
    }

    public IReadOnlyList<SiteNavigationRejection> GetRejections() => _rejections.ToArray();

    /// <summary>显式绑定本次受管浏览器主页面 Target ID，隔离其余标签页/Target 对主状态与启动期空白豁免的影响。</summary>
    public void SetBoundPrimaryTarget(string primaryTargetId)
    {
        if (string.IsNullOrWhiteSpace(primaryTargetId))
        {
            return;
        }

        string trimmed = primaryTargetId.Trim();
        lock (_stateLock)
        {
            _boundPrimaryTargetId = trimmed;
            _primaryFrameId = trimmed;
        }
    }

    /// <summary>在进程/浏览器启动前预检并锁定显式 initialUrl 的初始 Origin，防止 allowlist 内首次重定向反客为主。</summary>
    public SiteAccessDecision LockInitialUrl(string? url)
    {
        SiteAccessDecision decision = EvaluateUrl(url);
        if (!IsStartupBlankUrl(url))
        {
            lock (_stateLock)
            {
                _hasObservedNonBlankPrimaryNavigation = true;
            }
        }

        if (!decision.IsAuthorized)
        {
            return decision;
        }

        lock (_stateLock)
        {
            if (!string.IsNullOrEmpty(decision.NormalizedOrigin))
            {
                _initialAuthorizedOrigin ??= decision.NormalizedOrigin;
            }

            _lastObservedUrl ??= decision.NormalizedUrl;
        }

        return decision;
    }

    /// <summary>对单个 URL 执行纯策略校验（包含 Origin/Host 匹配与可选的初始 Origin 同源锁定检查）。</summary>
    public SiteAccessDecision EvaluateUrl(string? url) =>
        EvaluateUrlCore(url, allowStartupBlankForPrimary: false);

    private SiteAccessDecision EvaluateUrlCore(string? url, bool allowStartupBlankForPrimary)
    {
        string? lockedOrigin;
        lock (_stateLock)
        {
            lockedOrigin = _initialAuthorizedOrigin;
        }

        return EvaluateUrlCorePure(url, allowStartupBlankForPrimary, lockedOrigin);
    }

    private SiteAccessDecision EvaluateUrlCorePure(string? url, bool allowStartupBlankForPrimary, string? lockedOrigin)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return allowStartupBlankForPrimary && _policy.AllowAboutBlank
                ? new SiteAccessDecision(true, ErrorCode.None, "about:blank", null, null, "允许启动期空白文档（受后续首次非空导航限制）。")
                : Reject(url, null, null, "URL 为空，按默认拒绝策略拦截。");
        }

        string trimmed = url.Trim();
        if (string.Equals(trimmed, "about:blank", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmed, "about:srcdoc", StringComparison.OrdinalIgnoreCase))
        {
            if (allowStartupBlankForPrimary && _policy.AllowAboutBlank)
            {
                return new SiteAccessDecision(true, ErrorCode.None, trimmed, null, null, $"策略仅对启动阶段主帧允许 {trimmed}。");
            }

            return Reject(trimmed, null, null, $"策略禁止未授权的 {trimmed} 导航。");
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri))
        {
            return Reject(trimmed, null, null, $"无法解析为有效绝对 URI: {trimmed}");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return Reject(trimmed, null, uri.Host, "禁止包含 userinfo (@) 的欺骗性 URI。");
        }

        string scheme = uri.Scheme.ToLowerInvariant();
        if (scheme is "javascript" or "vbscript" or "data" or "blob" ||
            (string.Equals(scheme, "file", StringComparison.Ordinal) && string.IsNullOrEmpty(uri.Host)))
        {
            return EvaluateSchemeOnlyOrReject(uri, trimmed);
        }

        if (string.IsNullOrEmpty(uri.Host) && !string.Equals(scheme, "file", StringComparison.Ordinal))
        {
            return Reject(trimmed, null, null, $"URI 缺少主机名: {trimmed}");
        }

        if (_compiledRules.Count == 0)
        {
            return Reject(trimmed, null, uri.Host, "站点白名单为空（Default-Deny）。");
        }

        string? normalizedOrigin = BuildNormalizedOrigin(uri);
        string host = NormalizeHost(uri.Host);

        bool matchedRule = false;
        foreach (CompiledRule rule in _compiledRules)
        {
            if (rule.Matches(uri, normalizedOrigin, host))
            {
                matchedRule = true;
                break;
            }
        }

        if (!matchedRule)
        {
            return Reject(uri.AbsoluteUri, normalizedOrigin, host, $"站点未命中白名单: {normalizedOrigin ?? uri.AbsoluteUri}");
        }

        if (_policy.RequireSameOriginAsInitial &&
            lockedOrigin is not null &&
            !string.Equals(lockedOrigin, normalizedOrigin, StringComparison.OrdinalIgnoreCase))
        {
            return Reject(
                uri.AbsoluteUri,
                normalizedOrigin,
                host,
                $"发生跨域跳转：已锁定初始 Origin '{lockedOrigin}'，拒绝跳转至 '{normalizedOrigin ?? uri.AbsoluteUri}'。");
        }

        return new SiteAccessDecision(
            IsAuthorized: true,
            ErrorCode: ErrorCode.None,
            NormalizedUrl: uri.AbsoluteUri,
            NormalizedOrigin: normalizedOrigin,
            Host: host,
            Reason: "命中站点白名单。");
    }

    /// <summary>挂载到 <see cref="CdpPipeClient"/> 实时监听导航及 Target URL 变更，每次变更后立即强制重判白名单。</summary>
    public IDisposable AttachToClient(CdpPipeClient client)
    {
        ArgumentNullException.ThrowIfNull(client);

        IDisposable subNavigated = client.SubscribeEvent("Page.frameNavigated", HandleFrameNavigated);
        IDisposable subWithinDoc = client.SubscribeEvent("Page.navigatedWithinDocument", HandleNavigatedWithinDocument);
        IDisposable subDetached = client.SubscribeEvent("Page.frameDetached", HandleFrameDetached);
        IDisposable subTargetChanged = client.SubscribeEvent("Target.targetInfoChanged", HandleTargetInfoEvent);
        IDisposable subTargetCreated = client.SubscribeEvent("Target.targetCreated", HandleTargetInfoEvent);
        IDisposable subTargetDestroyed = client.SubscribeEvent("Target.targetDestroyed", HandleTargetDestroyedEvent);

        return new CompositeSubscription([subNavigated, subWithinDoc, subDetached, subTargetChanged, subTargetCreated, subTargetDestroyed]);
    }

    internal Action? BeforeCommitLockForTest { get; set; }

    private bool ComputeAllowStartupBlankLocked(string sourceEvent, bool isPrimaryFrame) =>
        isPrimaryFrame &&
        _policy.AllowAboutBlank &&
        !_hasObservedNonBlankPrimaryNavigation &&
        !string.Equals(sourceEvent, "Page.getFrameTree.child", StringComparison.Ordinal);

    /// <summary>手动上报一次导航状态（供直接单元验证或主动拉取刷新后同步重判）。</summary>
    public SiteAccessDecision RecordNavigation(string sourceEvent, string frameOrTargetId, string? url, bool isPrimaryFrame = true)
    {
        string key = string.IsNullOrWhiteSpace(frameOrTargetId) ? "__primary__" : frameOrTargetId.Trim();
        bool allowStartupBlank;
        string? lockedOriginSnapshot;
        lock (_stateLock)
        {
            allowStartupBlank = ComputeAllowStartupBlankLocked(sourceEvent, isPrimaryFrame);
            lockedOriginSnapshot = _initialAuthorizedOrigin;
        }

        SiteAccessDecision decision = EvaluateUrlCorePure(url, allowStartupBlank, lockedOriginSnapshot);
        BeforeCommitLockForTest?.Invoke();

        SiteNavigationRejection? rejection = null;
        lock (_stateLock)
        {
            bool currentAllowStartupBlank = ComputeAllowStartupBlankLocked(sourceEvent, isPrimaryFrame);
            if (currentAllowStartupBlank != allowStartupBlank ||
                (_initialAuthorizedOrigin is not null &&
                 !string.Equals(lockedOriginSnapshot, _initialAuthorizedOrigin, StringComparison.Ordinal)))
            {
                decision = EvaluateUrlCorePure(url, currentAllowStartupBlank, _initialAuthorizedOrigin);
            }

            if (isPrimaryFrame && !IsStartupBlankUrl(url))
            {
                // 只要主帧观测到任何非空白 URL（无论授权或拒绝、也无论是否如 file:// 无 Origin），永久关闭启动空白豁免。
                _hasObservedNonBlankPrimaryNavigation = true;
            }

            if (isPrimaryFrame &&
                decision.IsAuthorized &&
                _initialAuthorizedOrigin is null &&
                !string.IsNullOrEmpty(decision.NormalizedOrigin))
            {
                _initialAuthorizedOrigin = decision.NormalizedOrigin;
            }

            if (isPrimaryFrame && _primaryFrameId is null)
            {
                _primaryFrameId = key;
            }

            _frameStates[key] = new FrameNavigationState(key, isPrimaryFrame, url, decision, DateTimeOffset.UtcNow);

            if (isPrimaryFrame && !key.StartsWith("target:", StringComparison.Ordinal))
            {
                // Chromium 主文档 frameId 与 targetId 同值，刷新主帧时移除旧前置 target: 占位，避免启动瞬态 about:blank 毒化校验。
                _frameStates.Remove($"target:{key}");
            }

            if (isPrimaryFrame || string.Equals(key, _primaryFrameId, StringComparison.Ordinal))
            {
                _lastObservedUrl = url;
                _lastPrimaryDecision = decision;
            }

            if (!decision.IsAuthorized)
            {
                rejection = new SiteNavigationRejection(
                    sourceEvent,
                    key,
                    url,
                    ErrorCode.ERR_NOT_AUTHORIZED,
                    decision.Reason,
                    DateTimeOffset.UtcNow);
            }
        }

        if (rejection is not null)
        {
            _rejections.Enqueue(rejection);
            NavigationRejected?.Invoke(rejection);
        }

        return decision;
    }

    /// <summary>校验当前已追踪目标（或指定 Frame/Target）的最新授权判定，任何未授权或未导航均返回 <see cref="ErrorCode.ERR_NOT_AUTHORIZED"/>。</summary>
    public SiteAccessDecision ValidateCurrentTarget(string? frameOrTargetId = null)
    {
        lock (_stateLock)
        {
            if (!string.IsNullOrWhiteSpace(frameOrTargetId))
            {
                if (_frameStates.TryGetValue(frameOrTargetId.Trim(), out FrameNavigationState? state))
                {
                    return state.Decision;
                }

                return Reject(null, null, null, $"未观测到目标 '{frameOrTargetId}' 的已授权导航状态。");
            }

            if (_lastPrimaryDecision is null)
            {
                return Reject(null, null, null, "尚未观测到任何已授权的主文档导航。");
            }

            if (!_lastPrimaryDecision.IsAuthorized)
            {
                return _lastPrimaryDecision;
            }

            // 即使主框架曾授权，若同一目标内任一已记录框架或标签页当前处于未授权状态，仍拒绝放行。
            foreach (FrameNavigationState state in _frameStates.Values)
            {
                if (!state.Decision.IsAuthorized)
                {
                    return state.Decision;
                }
            }

            return _lastPrimaryDecision;
        }
    }

    /// <summary>
    /// 在执行敏感交互前主动向 CDP 查询 <c>Page.getFrameTree</c> 实时核对页面实际 URL，防止事件乱序或绕过，
    /// 若出现非白名单、跨域跳转、未授权子帧或并发导航竞争，立即阻断并返回 <see cref="ErrorCode.ERR_NOT_AUTHORIZED"/>。
    /// </summary>
    public async Task<SiteAccessDecision> EnsureAuthorizedAndRevalidateAsync(
        CdpPipeClient client,
        string? sessionId = null,
        CancellationToken ct = default)
    {
        AuthorizedDocumentContext ctx = await EnsureAuthorizedDocumentAsync(client, sessionId, ct).ConfigureAwait(false);
        return ctx.Decision;
    }

    /// <summary>
    /// 原子校验并拉取当前已授权主文档上下文 (<see cref="AuthorizedDocumentContext"/>)，
    /// 通过单调 <c>_navigationEventSeq</c> 防止旧 <c>Page.getFrameTree</c> 响应覆盖并发新近导航或拒绝。
    /// </summary>
    public async Task<AuthorizedDocumentContext> EnsureAuthorizedDocumentAsync(
        CdpPipeClient client,
        string? sessionId = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(client);

        for (int attempt = 0; attempt < 2; attempt++)
        {
            long seqBefore;
            lock (_stateLock)
            {
                seqBefore = _navigationEventSeq;
            }

            CdpCommandResult frameTreeResult = await client.SendCommandAsync(
                "Page.getFrameTree",
                parameters: null,
                sessionId: sessionId,
                ct: ct).ConfigureAwait(false);

            if (!frameTreeResult.Result.TryGetProperty("frameTree", out JsonElement frameTree) ||
                !frameTree.TryGetProperty("frame", out JsonElement mainFrame))
            {
                return new AuthorizedDocumentContext(
                    Reject(null, null, null, "Page.getFrameTree 响应缺少 frameTree.frame，按 fail-closed 拒绝。"),
                    "main",
                    null);
            }

            string frameId = mainFrame.TryGetProperty("id", out JsonElement idElem) && idElem.ValueKind == JsonValueKind.String
                ? idElem.GetString() ?? "main"
                : "main";
            string? rawMainUrl = mainFrame.TryGetProperty("url", out JsonElement urlElem) && urlElem.ValueKind == JsonValueKind.String
                ? urlElem.GetString()
                : null;
            string? rawMainFragment = mainFrame.TryGetProperty("urlFragment", out JsonElement fragElem) && fragElem.ValueKind == JsonValueKind.String
                ? fragElem.GetString()
                : null;
            string? rawMainHref = rawMainUrl is not null && !string.IsNullOrEmpty(rawMainFragment)
                ? string.Concat(rawMainUrl, rawMainFragment)
                : rawMainUrl;
            string? unreachableMain = mainFrame.TryGetProperty("unreachableUrl", out JsonElement unreachableElem) &&
                                      unreachableElem.ValueKind == JsonValueKind.String &&
                                      !string.IsNullOrWhiteSpace(unreachableElem.GetString())
                ? unreachableElem.GetString()
                : null;
            string? currentUrl = unreachableMain ?? rawMainHref;
            string? primaryLoaderId = mainFrame.TryGetProperty("loaderId", out JsonElement loaderEl) &&
                                      loaderEl.ValueKind == JsonValueKind.String &&
                                      !string.IsNullOrWhiteSpace(loaderEl.GetString())
                ? loaderEl.GetString()!.Trim()
                : null;

            var childEntries = new List<(string ChildId, string? ChildUrl, string? SecurityOrigin)>();
            var liveChildIds = new HashSet<string>(StringComparer.Ordinal);
            if (frameTree.TryGetProperty("childFrames", out JsonElement childFrames) &&
                childFrames.ValueKind == JsonValueKind.Array)
            {
                CollectChildFrames(childFrames, childEntries, liveChildIds);
            }

            (bool raced, AuthorizedDocumentContext? committed, List<SiteNavigationRejection> pendingRejections) =
                TryCommitFrameTreeSnapshot(seqBefore, frameId, currentUrl, rawMainHref, primaryLoaderId, childEntries, liveChildIds);

            foreach (SiteNavigationRejection rejection in pendingRejections)
            {
                _rejections.Enqueue(rejection);
                NavigationRejected?.Invoke(rejection);
            }

            if (!raced)
            {
                return committed!;
            }

            SiteAccessDecision trackerState = ValidateCurrentTarget();
            if (!trackerState.IsAuthorized)
            {
                return new AuthorizedDocumentContext(trackerState, frameId, null, primaryLoaderId);
            }
        }

        return new AuthorizedDocumentContext(
            Reject(null, null, null, "Page.getFrameTree 重判期间检测到并发导航事件竞争，按 fail-closed 拒绝。"),
            "main",
            null,
            null);
    }

    private (bool Raced, AuthorizedDocumentContext? Context, List<SiteNavigationRejection> Rejections) TryCommitFrameTreeSnapshot(
        long seqBefore,
        string frameId,
        string? currentUrl,
        string? rawMainUrl,
        string? primaryLoaderId,
        List<(string ChildId, string? ChildUrl, string? SecurityOrigin)> childEntries,
        HashSet<string> liveChildIds)
    {
        var rejections = new List<SiteNavigationRejection>();
        lock (_stateLock)
        {
            if (_navigationEventSeq != seqBefore)
            {
                return (true, null, rejections);
            }

            string key = string.IsNullOrWhiteSpace(frameId) ? "__primary__" : frameId.Trim();
            if (!IsStartupBlankUrl(currentUrl))
            {
                _hasObservedNonBlankPrimaryNavigation = true;
            }

            bool allowStartupBlank = _policy.AllowAboutBlank && !_hasObservedNonBlankPrimaryNavigation;
            SiteAccessDecision mainDecision = EvaluateUrlCoreUnderLock(currentUrl, allowStartupBlank);
            if (mainDecision.IsAuthorized &&
                _initialAuthorizedOrigin is null &&
                !string.IsNullOrEmpty(mainDecision.NormalizedOrigin))
            {
                _initialAuthorizedOrigin = mainDecision.NormalizedOrigin;
            }

            _primaryFrameId ??= key;
            _frameStates[key] = new FrameNavigationState(key, true, currentUrl, mainDecision, DateTimeOffset.UtcNow);
            if (!key.StartsWith("target:", StringComparison.Ordinal))
            {
                _frameStates.Remove($"target:{key}");
            }

            _lastObservedUrl = currentUrl;
            _lastPrimaryDecision = mainDecision;

            // 清理已卸载或不在当前 frameTree 中的历史子帧状态，防止旧拒绝残留毒化后续同一 Page Target 的合法操作。
            var staleChildKeys = new List<string>();
            foreach (string existingKey in _frameStates.Keys)
            {
                if (!string.Equals(existingKey, _primaryFrameId, StringComparison.Ordinal) &&
                    !string.Equals(existingKey, key, StringComparison.Ordinal) &&
                    !existingKey.StartsWith("target:", StringComparison.Ordinal) &&
                    !liveChildIds.Contains(existingKey))
                {
                    staleChildKeys.Add(existingKey);
                }
            }

            foreach (string staleKey in staleChildKeys)
            {
                _frameStates.Remove(staleKey);
            }

            if (!mainDecision.IsAuthorized)
            {
                rejections.Add(new SiteNavigationRejection(
                    "Page.getFrameTree",
                    key,
                    currentUrl,
                    ErrorCode.ERR_NOT_AUTHORIZED,
                    mainDecision.Reason,
                    DateTimeOffset.UtcNow));
                return (false, new AuthorizedDocumentContext(mainDecision, key, rawMainUrl, primaryLoaderId), rejections);
            }

            foreach ((string childId, string? childUrl, string? secOrigin) in childEntries)
            {
                string? effectiveUrl = childUrl;
                if (string.IsNullOrWhiteSpace(childUrl) ||
                    string.Equals(childUrl, "about:blank", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(childUrl, "about:srcdoc", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(secOrigin) &&
                        !string.Equals(secOrigin, "null", StringComparison.OrdinalIgnoreCase) &&
                        Uri.TryCreate(secOrigin, UriKind.Absolute, out _))
                    {
                        effectiveUrl = secOrigin;
                    }
                    else
                    {
                        SiteAccessDecision missingOriginDecision = Reject(
                            childUrl,
                            null,
                            null,
                            "子帧（about:blank / about:srcdoc）缺少有效安全源 (securityOrigin)，按 fail-closed 拦截。");
                        _frameStates[childId] = new FrameNavigationState(childId, false, childUrl, missingOriginDecision, DateTimeOffset.UtcNow);
                        rejections.Add(new SiteNavigationRejection(
                            "Page.getFrameTree.child",
                            childId,
                            childUrl,
                            ErrorCode.ERR_NOT_AUTHORIZED,
                            missingOriginDecision.Reason,
                            DateTimeOffset.UtcNow));
                        return (false, new AuthorizedDocumentContext(missingOriginDecision, key, rawMainUrl, primaryLoaderId), rejections);
                    }
                }

                SiteAccessDecision childDecision = EvaluateUrlCoreUnderLock(effectiveUrl, allowStartupBlankForPrimary: false);
                _frameStates[childId] = new FrameNavigationState(childId, false, effectiveUrl, childDecision, DateTimeOffset.UtcNow);
                if (!childDecision.IsAuthorized)
                {
                    rejections.Add(new SiteNavigationRejection(
                        "Page.getFrameTree.child",
                        childId,
                        effectiveUrl,
                        ErrorCode.ERR_NOT_AUTHORIZED,
                        childDecision.Reason,
                        DateTimeOffset.UtcNow));
                    return (false, new AuthorizedDocumentContext(childDecision, key, rawMainUrl, primaryLoaderId), rejections);
                }
            }

            return (false, new AuthorizedDocumentContext(mainDecision, key, rawMainUrl, primaryLoaderId), rejections);
        }
    }

    private SiteAccessDecision EvaluateUrlCoreUnderLock(string? url, bool allowStartupBlankForPrimary) =>
        EvaluateUrlCorePure(url, allowStartupBlankForPrimary, _initialAuthorizedOrigin);

    private static void CollectChildFrames(
        JsonElement childFrames,
        List<(string ChildId, string? ChildUrl, string? SecurityOrigin)> results,
        HashSet<string> liveChildIds)
    {
        foreach (JsonElement node in childFrames.EnumerateArray())
        {
            if (node.TryGetProperty("frame", out JsonElement childFrame))
            {
                string childId = childFrame.TryGetProperty("id", out JsonElement idEl) && idEl.ValueKind == JsonValueKind.String
                    ? idEl.GetString() ?? Guid.NewGuid().ToString("N")
                    : Guid.NewGuid().ToString("N");
                liveChildIds.Add(childId);
                string? childUrl = childFrame.TryGetProperty("url", out JsonElement urlEl) && urlEl.ValueKind == JsonValueKind.String
                    ? urlEl.GetString()
                    : null;

                if (childFrame.TryGetProperty("unreachableUrl", out JsonElement unreachableEl) &&
                    unreachableEl.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(unreachableEl.GetString()))
                {
                    childUrl = unreachableEl.GetString();
                }

                string? secOrigin = childFrame.TryGetProperty("securityOrigin", out JsonElement secEl) &&
                                    secEl.ValueKind == JsonValueKind.String
                    ? secEl.GetString()
                    : null;
                results.Add((childId, childUrl, secOrigin));
            }

            if (node.TryGetProperty("childFrames", out JsonElement nested) && nested.ValueKind == JsonValueKind.Array)
            {
                CollectChildFrames(nested, results, liveChildIds);
            }
        }
    }

    private void HandleFrameNavigated(CdpEventMessage evt)
    {
        BumpNavigationEventSeq();
        if (!evt.Params.TryGetProperty("frame", out JsonElement frame))
        {
            return;
        }

        string frameId = frame.TryGetProperty("id", out JsonElement idElem) && idElem.ValueKind == JsonValueKind.String
            ? idElem.GetString() ?? "main"
            : "main";
        bool isMainFrame = !frame.TryGetProperty("parentId", out JsonElement parentElem) ||
                           parentElem.ValueKind == JsonValueKind.Null ||
                           string.IsNullOrWhiteSpace(parentElem.GetString());

        string? url = frame.TryGetProperty("url", out JsonElement urlElem) && urlElem.ValueKind == JsonValueKind.String
            ? urlElem.GetString()
            : null;

        if (frame.TryGetProperty("unreachableUrl", out JsonElement unreachableElem) &&
            unreachableElem.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(unreachableElem.GetString()))
        {
            url = unreachableElem.GetString();
        }

        RecordNavigation(evt.Method, frameId, url, isPrimaryFrame: isMainFrame);
    }

    private void HandleNavigatedWithinDocument(CdpEventMessage evt)
    {
        BumpNavigationEventSeq();
        string frameId = evt.Params.TryGetProperty("frameId", out JsonElement idElem) && idElem.ValueKind == JsonValueKind.String
            ? idElem.GetString() ?? "main"
            : "main";
        string? url = evt.Params.TryGetProperty("url", out JsonElement urlElem) && urlElem.ValueKind == JsonValueKind.String
            ? urlElem.GetString()
            : null;

        bool isPrimary;
        lock (_stateLock)
        {
            isPrimary = _primaryFrameId is null || string.Equals(_primaryFrameId, frameId, StringComparison.Ordinal);
        }

        RecordNavigation(evt.Method, frameId, url, isPrimaryFrame: isPrimary);
    }

    private void HandleFrameDetached(CdpEventMessage evt)
    {
        BumpNavigationEventSeq();
        if (!evt.Params.TryGetProperty("frameId", out JsonElement idElem) ||
            idElem.ValueKind != JsonValueKind.String)
        {
            return;
        }

        string? frameId = idElem.GetString();
        if (string.IsNullOrWhiteSpace(frameId))
        {
            return;
        }

        string trimmed = frameId.Trim();
        lock (_stateLock)
        {
            if (!string.Equals(trimmed, _primaryFrameId, StringComparison.Ordinal))
            {
                _frameStates.Remove(trimmed);
            }
        }
    }

    private void HandleTargetInfoEvent(CdpEventMessage evt)
    {
        BumpNavigationEventSeq();
        if (!evt.Params.TryGetProperty("targetInfo", out JsonElement info))
        {
            return;
        }

        string? type = info.TryGetProperty("type", out JsonElement typeElem) && typeElem.ValueKind == JsonValueKind.String
            ? typeElem.GetString()
            : null;

        // 仅针对页面 / WebView / iframe 目标执行站点白名单校验，跳过 service_worker 等非页面类型空 URL 干扰。
        if (!string.IsNullOrEmpty(type) &&
            !string.Equals(type, "page", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(type, "webview", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(type, "iframe", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string targetId = info.TryGetProperty("targetId", out JsonElement idElem) && idElem.ValueKind == JsonValueKind.String
            ? idElem.GetString() ?? "target"
            : "target";
        string? url = info.TryGetProperty("url", out JsonElement urlElem) && urlElem.ValueKind == JsonValueKind.String
            ? urlElem.GetString()
            : null;

        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        bool isPage = string.Equals(type, "page", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(type, "webview", StringComparison.OrdinalIgnoreCase);
        bool isBoundPrimary;
        lock (_stateLock)
        {
            isBoundPrimary = isPage &&
                _boundPrimaryTargetId is not null &&
                string.Equals(targetId, _boundPrimaryTargetId, StringComparison.Ordinal);
        }

        RecordNavigation(evt.Method, $"target:{targetId}", url, isPrimaryFrame: isBoundPrimary);
    }

    private void BumpNavigationEventSeq()
    {
        lock (_stateLock)
        {
            _navigationEventSeq++;
        }
    }

    private static bool IsStartupBlankUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return true;
        }

        string trimmed = url.Trim();
        return string.Equals(trimmed, "about:blank", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "about:srcdoc", StringComparison.OrdinalIgnoreCase);
    }

    private void HandleTargetDestroyedEvent(CdpEventMessage evt)
    {
        BumpNavigationEventSeq();
        if (!evt.Params.TryGetProperty("targetId", out JsonElement idElem) ||
            idElem.ValueKind != JsonValueKind.String)
        {
            return;
        }

        string? targetId = idElem.GetString();
        if (string.IsNullOrWhiteSpace(targetId))
        {
            return;
        }

        lock (_stateLock)
        {
            _frameStates.Remove($"target:{targetId}");
        }
    }

    private SiteAccessDecision EvaluateSchemeOnlyOrReject(Uri uri, string rawUrl)
    {
        foreach (CompiledRule rule in _compiledRules)
        {
            if (rule.ExplicitSchemeOnlyMatch(uri.Scheme))
            {
                return new SiteAccessDecision(
                    IsAuthorized: true,
                    ErrorCode: ErrorCode.None,
                    NormalizedUrl: rawUrl,
                    NormalizedOrigin: null,
                    Host: null,
                    Reason: $"策略显式允许协议 {uri.Scheme}。");
            }
        }

        return Reject(rawUrl, null, null, $"默认禁止非标准站点协议 '{uri.Scheme}'。");
    }

    private static SiteAccessDecision Reject(string? url, string? origin, string? host, string reason) =>
        new(
            IsAuthorized: false,
            ErrorCode: ErrorCode.ERR_NOT_AUTHORIZED,
            NormalizedUrl: url,
            NormalizedOrigin: origin,
            Host: host,
            Reason: reason);

    internal static string? BuildNormalizedOrigin(Uri uri)
    {
        if (string.IsNullOrEmpty(uri.Host))
        {
            return null;
        }

        string scheme = uri.Scheme.ToLowerInvariant();
        string host = NormalizeHost(uri.Host);
        int port = uri.IsDefaultPort ? GetDefaultPort(scheme) : uri.Port;
        return port > 0 && port != GetDefaultPort(scheme)
            ? string.Create(CultureInfo.InvariantCulture, $"{scheme}://{host}:{port}")
            : $"{scheme}://{host}";
    }

    private static int GetDefaultPort(string scheme) => scheme switch
    {
        "http" => 80,
        "https" => 443,
        "ws" => 80,
        "wss" => 443,
        _ => -1
    };

    private static string NormalizeHost(string host)
    {
        string trimmed = host.Trim().TrimEnd('.').ToLowerInvariant();
        return trimmed.StartsWith('[') && trimmed.EndsWith(']') ? trimmed : trimmed;
    }

    private static List<CompiledRule> CompileRules(IReadOnlyList<SiteAllowlistRule> rules)
    {
        var list = new List<CompiledRule>(rules.Count);
        foreach (SiteAllowlistRule? rule in rules)
        {
            if (rule is null)
            {
                continue;
            }

            CompiledRule? compiled = CompiledRule.TryCreate(rule);
            if (compiled is not null)
            {
                list.Add(compiled);
            }
        }

        return list;
    }

    private sealed record FrameNavigationState(
        string Key,
        bool IsPrimaryOrTarget,
        string? Url,
        SiteAccessDecision Decision,
        DateTimeOffset UpdatedAtUtc);

    private sealed class CompiledRule
    {
        private readonly string? _expectedOrigin;
        private readonly string? _hostPattern;
        private readonly bool _isWildcardHost;
        private readonly string? _wildcardSuffix;
        private readonly HashSet<string> _schemes;

        private CompiledRule(
            string? expectedOrigin,
            string? hostPattern,
            bool isWildcardHost,
            string? wildcardSuffix,
            HashSet<string> schemes)
        {
            _expectedOrigin = expectedOrigin;
            _hostPattern = hostPattern;
            _isWildcardHost = isWildcardHost;
            _wildcardSuffix = wildcardSuffix;
            _schemes = schemes;
        }

        public static CompiledRule? TryCreate(SiteAllowlistRule rule)
        {
            var schemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (rule.AllowedSchemes is { Count: > 0 })
            {
                foreach (string s in rule.AllowedSchemes)
                {
                    if (!string.IsNullOrWhiteSpace(s))
                    {
                        schemes.Add(s.Trim().ToLowerInvariant());
                    }
                }
            }

            if (schemes.Count == 0)
            {
                schemes.Add("http");
                schemes.Add("https");
            }

            string? normalizedOrigin = null;
            if (!string.IsNullOrWhiteSpace(rule.Origin))
            {
                if (!Uri.TryCreate(rule.Origin.Trim(), UriKind.Absolute, out Uri? originUri))
                {
                    return null;
                }

                normalizedOrigin = BuildNormalizedOrigin(originUri);
                if (normalizedOrigin is null)
                {
                    return null;
                }
            }

            string? hostPattern = null;
            bool isWildcard = false;
            string? wildcardSuffix = null;
            if (!string.IsNullOrWhiteSpace(rule.HostPattern))
            {
                string rawHost = rule.HostPattern.Trim().ToLowerInvariant().TrimEnd('.');
                if (rawHost.StartsWith("*.", StringComparison.Ordinal) && rawHost.Length > 2)
                {
                    isWildcard = true;
                    hostPattern = rawHost;
                    wildcardSuffix = rawHost[1..]; // ".example.com"
                }
                else
                {
                    hostPattern = rawHost;
                }
            }

            if (normalizedOrigin is null && hostPattern is null)
            {
                return null;
            }

            return new CompiledRule(normalizedOrigin, hostPattern, isWildcard, wildcardSuffix, schemes);
        }

        public bool ExplicitSchemeOnlyMatch(string scheme)
        {
            return _expectedOrigin is null &&
                   string.Equals(_hostPattern, "*", StringComparison.Ordinal) &&
                   _schemes.Contains(scheme);
        }

        public bool Matches(Uri uri, string? normalizedOrigin, string normalizedHost)
        {
            if (_expectedOrigin is not null)
            {
                return string.Equals(_expectedOrigin, normalizedOrigin, StringComparison.OrdinalIgnoreCase);
            }

            if (!_schemes.Contains(uri.Scheme))
            {
                return false;
            }

            if (_hostPattern is null)
            {
                return false;
            }

            if (_isWildcardHost && _wildcardSuffix is not null)
            {
                return normalizedHost.Length > _wildcardSuffix.Length &&
                       normalizedHost.EndsWith(_wildcardSuffix, StringComparison.OrdinalIgnoreCase);
            }

            return string.Equals(normalizedHost, _hostPattern, StringComparison.OrdinalIgnoreCase);
        }
    }

    private sealed class CompositeSubscription(IDisposable[] items) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            foreach (IDisposable item in items)
            {
                item.Dispose();
            }
        }
    }
}
