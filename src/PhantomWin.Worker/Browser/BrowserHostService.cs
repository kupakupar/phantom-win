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

/// <summary>
/// 独立运行于 <c>PhantomWin.Worker --mode browser-host</c> 中的受管浏览器宿主服务：
/// 1. 独占托管 <see cref="ManagedChromiumSession"/> 与 <see cref="SiteAllowlistGuard"/>，与 UIA Worker 彻底隔离；
/// 2. 每次 CDP 动作前强制执行实时站点白名单重判（<see cref="SiteAllowlistGuard.EnsureAuthorizedAndRevalidateAsync"/>）；
/// 3. 进程退出或销毁时自动关闭全部浏览器进程树并清理临时 Profile 目录。
/// </summary>
internal sealed partial class BrowserHostService : IAsyncDisposable
{
    private const string TierName = ExecutionTiers.Tier3ChromiumCdp;
    private const int MaxPreflightIdentityCacheEntries = 512;
    private const int MaxCanceledLaunchOperations = 512;
    private const int MaxEndedLaunchOperations = 512;

    private readonly ManagedBrowserTracker _tracker = new();
    private readonly ManagedChromiumLauncher _launcher;
    private readonly ConcurrentDictionary<string, ManagedBrowserEntry> _sessions = new(StringComparer.Ordinal);
    private readonly Lock _launchSessionSync = new();
    private readonly LinkedList<string> _canceledLaunchOrder = new();
    private readonly Dictionary<string, LinkedListNode<string>> _canceledLaunchNodes = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _endedLaunchOrder = new();
    private readonly Dictionary<string, LinkedListNode<string>> _endedLaunchNodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _sessionIdByLaunchOpId = new(StringComparer.Ordinal);
    private readonly object _preflightIdentityLock = new();
    private readonly Queue<string> _preflightIdentityOrder = new();
    private readonly Dictionary<string, PreflightBoundIdentity> _preflightIdentityByKey = new(StringComparer.Ordinal);
    private long _sessionSequence;
    private int _disposed;

    internal (int CanceledCount, int EndedCount, int MappingCount) GetLaunchTrackingCountsForTest()
    {
        lock (_launchSessionSync)
        {
            return (_canceledLaunchNodes.Count, _endedLaunchNodes.Count, _sessionIdByLaunchOpId.Count);
        }
    }

    internal (int CanceledCount, int EndedCount) GetLaunchCancelQueueCountsForTest()
    {
        lock (_launchSessionSync)
        {
            return (_canceledLaunchNodes.Count, _endedLaunchNodes.Count);
        }
    }

    internal bool HasPendingCancelForTest(string opId)
    {
        lock (_launchSessionSync)
        {
            return _canceledLaunchNodes.ContainsKey(opId);
        }
    }

    private static bool TryRemoveBoundedOperationLocked(
        Dictionary<string, LinkedListNode<string>> map,
        LinkedList<string> order,
        string opId)
    {
        if (!map.Remove(opId, out LinkedListNode<string>? node))
        {
            return false;
        }

        order.Remove(node);
        return true;
    }

    private static void AddBoundedOperationLocked(
        Dictionary<string, LinkedListNode<string>> map,
        LinkedList<string> order,
        int maxEntries,
        string opId)
    {
        if (map.TryGetValue(opId, out LinkedListNode<string>? existing))
        {
            order.Remove(existing);
            order.AddLast(existing);
            return;
        }

        while (map.Count >= maxEntries && order.First is { } oldest)
        {
            order.RemoveFirst();
            map.Remove(oldest.Value);
        }

        LinkedListNode<string> node = order.AddLast(opId);
        map[opId] = node;
    }

    private void RemoveLaunchOpMappingsForSessionLocked(string sessionId)
    {
        string[] matchingOps = _sessionIdByLaunchOpId
            .Where(kv => string.Equals(kv.Value, sessionId, StringComparison.Ordinal))
            .Select(kv => kv.Key)
            .ToArray();
        foreach (string k in matchingOps)
        {
            _sessionIdByLaunchOpId.Remove(k);
            AddBoundedOperationLocked(_endedLaunchNodes, _endedLaunchOrder, MaxEndedLaunchOperations, k);
        }
    }

    private sealed record PreflightBoundIdentity(string IdentityKey, string DocumentUrl, string PrimaryLoaderId);

    public BrowserHostService()
    {
        ManagedChromiumLauncher.CleanupOrphanedProfileDirectoriesBestEffort();
        _launcher = new ManagedChromiumLauncher(tracker: _tracker);
    }

    public async Task<IpcResponse> HandleRequestAsync(
        IpcRequest request,
        int epoch,
        DateTimeOffset startedAt,
        CancellationTokenSource shutdownCts,
        CancellationToken ct)
    {
        switch (request.Method)
        {
            case IpcMethod.Ping:
            {
                string payload = FrameCodec.SerializePayload(
                    new PingResult(Environment.ProcessId, epoch, startedAt),
                    PhantomWinJsonContext.Default.PingResult);
                return new IpcResponse(request.RequestId, true, ErrorCode.None, null, true, payload);
            }

            case IpcMethod.Shutdown:
            {
                await DisposeAllSessionsAsync().ConfigureAwait(false);
                shutdownCts.CancelAfter(50);
                return new IpcResponse(request.RequestId, true, ErrorCode.None, null, true, null);
            }

            case IpcMethod.LaunchManaged:
            {
                LaunchManagedPayload payload = FrameCodec.DeserializePayload(
                    request.PayloadJson,
                    PhantomWinJsonContext.Default.LaunchManagedPayload);
                return await LaunchManagedAsync(request.RequestId, request.OperationId, payload, ct).ConfigureAwait(false);
            }

            case IpcMethod.CloseManaged:
            {
                CloseManagedPayload payload = FrameCodec.DeserializePayload(
                    request.PayloadJson,
                    PhantomWinJsonContext.Default.CloseManagedPayload);
                return await CloseManagedAsync(request.RequestId, payload).ConfigureAwait(false);
            }

            case IpcMethod.ExecuteBrowserAction:
            {
                ManagedBrowserActionPayload payload = FrameCodec.DeserializePayload(
                    request.PayloadJson,
                    PhantomWinJsonContext.Default.ManagedBrowserActionPayload);
                OperationResult result = await ExecuteBrowserActionAsync(
                    request.OperationId,
                    epoch,
                    payload,
                    ct).ConfigureAwait(false);

                string json = FrameCodec.SerializePayload(result, PhantomWinJsonContext.Default.OperationResult);
                bool ok = result.Envelope.Status == OperationStatus.Ok;
                return new IpcResponse(
                    request.RequestId,
                    Success: ok,
                    Error: ok ? ErrorCode.None : result.Envelope.Reason,
                    ErrorMessage: ok ? null : result.Postcondition,
                    Dispatched: result.Dispatched,
                    PayloadJson: json);
            }

            default:
                return new IpcResponse(
                    request.RequestId,
                    Success: false,
                    ErrorCode.ERR_INVALID_ARGUMENT,
                    $"browser-host 模式不支持 IPC 方法 '{request.Method}'。",
                    Dispatched: false,
                    PayloadJson: null);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await DisposeAllSessionsAsync().ConfigureAwait(false);
    }

    private async Task DisposeAllSessionsAsync()
    {
        string[] sessionIds = _sessions.Keys.ToArray();
        foreach (string id in sessionIds)
        {
            if (_sessions.TryRemove(id, out ManagedBrowserEntry? entry))
            {
                lock (_launchSessionSync)
                {
                    RemoveLaunchOpMappingsForSessionLocked(id);
                }

                try
                {
                    await entry.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
    }

    private async Task<IpcResponse> LaunchManagedAsync(
        string requestId,
        string launchOperationId,
        LaunchManagedPayload payload,
        CancellationToken ct)
    {
        ManagedChromiumSession? session = null;
        IDisposable? guardSub = null;
        bool registeredInSessions = false;

        try
        {
            List<SiteAllowlistRule> rules = BuildAllowlistRules(payload.AllowedOrigins, payload.AllowedHostPatterns);
            if (rules.Count == 0)
            {
                return new IpcResponse(
                    requestId,
                    Success: false,
                    ErrorCode.ERR_NOT_AUTHORIZED,
                    "站点白名单不能为空（Default-Deny），请至少提供一个有效的 allowedOrigins 或 allowedHostPatterns。",
                    Dispatched: false,
                    PayloadJson: null);
            }

            var policy = new SiteAllowlistPolicy
            {
                Rules = rules,
                RequireSameOriginAsInitial = payload.RequireSameOriginAsInitial,
                AllowAboutBlank = string.IsNullOrWhiteSpace(payload.InitialUrl)
            };
            var guard = new SiteAllowlistGuard(policy);

            Uri? initialUri = null;
            if (!string.IsNullOrWhiteSpace(payload.InitialUrl))
            {
                if (!Uri.TryCreate(payload.InitialUrl.Trim(), UriKind.Absolute, out initialUri))
                {
                    return new IpcResponse(
                        requestId,
                        Success: false,
                        ErrorCode.ERR_INVALID_ARGUMENT,
                        $"initialUrl 格式无效: '{payload.InitialUrl}'。",
                        Dispatched: false,
                        PayloadJson: null);
                }

                // P1-03: 显式 initialUrl 通过预检后立即锁定初始 Origin，防止 allowlist 内首次重定向反客为主。
                SiteAccessDecision initialCheck = guard.LockInitialUrl(initialUri.AbsoluteUri);
                if (!initialCheck.IsAuthorized)
                {
                    return new IpcResponse(
                        requestId,
                        Success: false,
                        ErrorCode.ERR_NOT_AUTHORIZED,
                        $"initialUrl 未通过站点白名单校验: {initialCheck.Reason}",
                        Dispatched: false,
                        PayloadJson: null);
                }
            }

            int startupTimeoutMs = Math.Clamp(payload.StartupTimeoutMs > 0 ? payload.StartupTimeoutMs : 10000, 1000, 60000);
            var launchOptions = new ChromiumLaunchOptions
            {
                ExecutablePath = payload.ExecutablePath,
                ExpectedPhysicalExecutablePath = payload.ExpectedPhysicalExecutablePath,
                ExpectedSha256 = payload.ExpectedSha256,
                RequireStandardInstallLocation = payload.RequireStandardInstallLocation,
                InitialUrl = initialUri,
                PreferPipe = payload.PreferPipe,
                FallbackToLoopbackPort = payload.FallbackToLoopbackPort,
                Headless = payload.Headless,
                StartupTimeout = TimeSpan.FromMilliseconds(startupTimeoutMs),
                ExtraArguments = payload.Headless
                    ? []
                    : ["--window-position=120,120", "--window-size=960,700"]
            };

            session = await _launcher.LaunchAsync(launchOptions, ct).ConfigureAwait(false);
            long startTicks = WindowIdentityResolver.GetProcessStartTimeUtcTicks(session.Metadata.ProcessId);
            if (startTicks <= 0)
            {
                await session.DisposeAsync().ConfigureAwait(false);
                return new IpcResponse(
                    requestId,
                    Success: false,
                    ErrorCode.ERR_NOT_AUTHORIZED,
                    "无法读取受管浏览器进程创建时间，按安全基线拒绝登记（禁止 PID-only 降级）。",
                    Dispatched: true,
                    PayloadJson: null);
            }

            (string primaryTargetId, string pageSessionId, int? primaryWindowId) =
                await AttachInitialPageTargetAsync(session.Client, initialUri, ct).ConfigureAwait(false);
            guard.SetBoundPrimaryTarget(primaryTargetId);
            guardSub = guard.AttachToClient(session.Client);
            await session.Client.SendCommandAsync("Page.enable", sessionId: pageSessionId, ct: ct).ConfigureAwait(false);
            await session.Client.SendCommandAsync("DOM.enable", sessionId: pageSessionId, ct: ct).ConfigureAwait(false);
            await session.Client.SendCommandAsync("Runtime.enable", sessionId: pageSessionId, ct: ct).ConfigureAwait(false);

            if (initialUri is not null)
            {
                SiteAccessDecision reval = await EnsureInitialNavigationAuthorizedAsync(
                    session.Client,
                    guard,
                    pageSessionId,
                    initialUri,
                    ct).ConfigureAwait(false);

                if (!reval.IsAuthorized)
                {
                    guardSub.Dispose();
                    await session.DisposeAsync().ConfigureAwait(false);
                    return new IpcResponse(
                        requestId,
                        Success: false,
                        ErrorCode.ERR_NOT_AUTHORIZED,
                        $"托管浏览器启动后站点重判拒绝: {reval.Reason}",
                        Dispatched: true,
                        PayloadJson: null);
                }
            }
            else
            {
                _ = await guard.EnsureAuthorizedAndRevalidateAsync(session.Client, pageSessionId, ct).ConfigureAwait(false);
            }

            ScreenRect? expectedWindowBounds = (!payload.Headless && primaryWindowId.HasValue)
                ? await TryGetChromiumWindowBoundsAsync(session.Client, primaryWindowId.Value, ct).ConfigureAwait(false)
                : null;

            string sessionId = $"mb_{Interlocked.Increment(ref _sessionSequence)}_{Guid.NewGuid().ToString("N")[..8]}";
            var entry = new ManagedBrowserEntry(
                sessionId,
                session,
                guard,
                guardSub,
                primaryTargetId,
                pageSessionId,
                primaryWindowId,
                payload.Headless);

            bool canceledInFlight = false;
            lock (_launchSessionSync)
            {
                if (!string.IsNullOrWhiteSpace(launchOperationId) &&
                    TryRemoveBoundedOperationLocked(_canceledLaunchNodes, _canceledLaunchOrder, launchOperationId))
                {
                    canceledInFlight = true;
                }
                else
                {
                    _sessions[sessionId] = entry;
                    registeredInSessions = true;
                    if (!string.IsNullOrWhiteSpace(launchOperationId))
                    {
                        _sessionIdByLaunchOpId[launchOperationId] = sessionId;
                    }
                }
            }

            if (canceledInFlight)
            {
                guardSub?.Dispose();
                await session.DisposeAsync().ConfigureAwait(false);
                return new IpcResponse(
                    requestId,
                    Success: false,
                    ErrorCode.ERR_TARGET_HUNG,
                    "LaunchManaged 在途已被宿主取消回滚，已销毁浏览器实例。",
                    Dispatched: true,
                    PayloadJson: null);
            }

            var result = new LaunchManagedResult(
                SessionId: sessionId,
                BrowserPid: session.Metadata.ProcessId,
                BrowserProcessStartTimeUtcTicks: startTicks,
                ProfileDirectory: session.Metadata.ProfileDirectory,
                TransportMode: session.Metadata.TransportMode.ToString(),
                LoopbackPort: session.Metadata.LoopbackPort,
                MayAffectForeground: session.Metadata.MayAffectForeground,
                CountsAgainstZeroIntrusion: session.Metadata.CountsAgainstZeroIntrusion,
                AllowedOrigins: payload.AllowedOrigins ?? [],
                AllowedHostPatterns: payload.AllowedHostPatterns ?? [],
                InitialUrl: initialUri?.AbsoluteUri,
                Detail: $"托管浏览器已启动 (mode={session.Metadata.TransportMode})。",
                ExpectedWindowBounds: expectedWindowBounds);

            string json = FrameCodec.SerializePayload(result, PhantomWinJsonContext.Default.LaunchManagedResult);
            return new IpcResponse(requestId, true, ErrorCode.None, null, true, json);
        }
        catch (CdpException ex)
        {
            guardSub?.Dispose();
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }

            return new IpcResponse(
                requestId,
                Success: false,
                ex.ErrorCode != ErrorCode.None ? ex.ErrorCode : ErrorCode.ERR_INTERNAL,
                ex.Message,
                Dispatched: ex.Dispatched,
                PayloadJson: null);
        }
        catch (Exception ex)
        {
            guardSub?.Dispose();
            if (session is not null)
            {
                await session.DisposeAsync().ConfigureAwait(false);
            }

            return new IpcResponse(
                requestId,
                Success: false,
                ErrorCode.ERR_INTERNAL,
                ex.Message,
                Dispatched: false,
                PayloadJson: null);
        }
        finally
        {
            // 若启动在进入会话注册表之前即失败或已回滚，清理取消占位并记录有限期已结束操作，防止后续迟到 op: 关闭误增无效占位。
            if (!registeredInSessions && !string.IsNullOrWhiteSpace(launchOperationId))
            {
                lock (_launchSessionSync)
                {
                    _ = TryRemoveBoundedOperationLocked(_canceledLaunchNodes, _canceledLaunchOrder, launchOperationId);
                    AddBoundedOperationLocked(_endedLaunchNodes, _endedLaunchOrder, MaxEndedLaunchOperations, launchOperationId);
                }
            }
        }
    }

    private async Task<IpcResponse> CloseManagedAsync(string requestId, CloseManagedPayload payload)
    {
        if (string.IsNullOrWhiteSpace(payload.SessionId))
        {
            return new IpcResponse(
                requestId,
                Success: false,
                ErrorCode.ERR_INVALID_ARGUMENT,
                "sessionId 不能为空。",
                Dispatched: false,
                PayloadJson: null);
        }

        string id = payload.SessionId.Trim();
        if (id.StartsWith("op:", StringComparison.Ordinal))
        {
            string opId = id[3..].Trim();
            bool recordedPendingCancel = false;
            bool alreadyEndedWithoutSession = false;
            lock (_launchSessionSync)
            {
                if (!string.IsNullOrWhiteSpace(opId) &&
                    _sessionIdByLaunchOpId.Remove(opId, out string? mappedSessionId))
                {
                    AddBoundedOperationLocked(_endedLaunchNodes, _endedLaunchOrder, MaxEndedLaunchOperations, opId);
                    id = mappedSessionId;
                }
                else if (!string.IsNullOrWhiteSpace(opId) &&
                         _endedLaunchNodes.ContainsKey(opId))
                {
                    alreadyEndedWithoutSession = true;
                }
                else if (!string.IsNullOrWhiteSpace(opId))
                {
                    AddBoundedOperationLocked(_canceledLaunchNodes, _canceledLaunchOrder, MaxCanceledLaunchOperations, opId);
                    recordedPendingCancel = true;
                }
            }

            if (alreadyEndedWithoutSession)
            {
                var ended = new CloseManagedResult(payload.SessionId.Trim(), Closed: false, Detail: $"启动操作 '{opId}' 已结束且未创建活跃会话。");
                string endedJson = FrameCodec.SerializePayload(ended, PhantomWinJsonContext.Default.CloseManagedResult);
                return new IpcResponse(
                    requestId,
                    Success: false,
                    ErrorCode.ERR_WINDOW_NOT_FOUND,
                    ended.Detail,
                    Dispatched: false,
                    PayloadJson: endedJson);
            }

            if (recordedPendingCancel)
            {
                var pendingCanceled = new CloseManagedResult(payload.SessionId.Trim(), Closed: false, Detail: $"pending_cancel:已登记在途启动操作 '{opId}' 的取消回滚。");
                string pendingJson = FrameCodec.SerializePayload(pendingCanceled, PhantomWinJsonContext.Default.CloseManagedResult);
                return new IpcResponse(requestId, true, ErrorCode.None, null, true, pendingJson);
            }
        }
        else
        {
            lock (_launchSessionSync)
            {
                RemoveLaunchOpMappingsForSessionLocked(id);
            }
        }

        if (!_sessions.TryRemove(id, out ManagedBrowserEntry? entry))
        {
            var missing = new CloseManagedResult(id, Closed: false, Detail: $"托管浏览器会话 '{id}' 不存在或已关闭。");
            string missingJson = FrameCodec.SerializePayload(missing, PhantomWinJsonContext.Default.CloseManagedResult);
            return new IpcResponse(
                requestId,
                Success: false,
                ErrorCode.ERR_WINDOW_NOT_FOUND,
                missing.Detail,
                Dispatched: false,
                PayloadJson: missingJson);
        }

        await entry.DisposeAsync().ConfigureAwait(false);
        ClearPreflightIdentitiesForSession(id);
        bool exitConfirmed = entry.Session.ExitConfirmed;
        var closed = new CloseManagedResult(
            id,
            Closed: exitConfirmed,
            Detail: exitConfirmed
                ? $"托管浏览器会话 '{id}' 已安全关闭并清理临时 Profile。"
                : $"托管浏览器会话 '{id}' 终止等待超时或退出未确认，已释放句柄。");
        string closedJson = FrameCodec.SerializePayload(closed, PhantomWinJsonContext.Default.CloseManagedResult);
        return new IpcResponse(
            requestId,
            Success: exitConfirmed,
            Error: exitConfirmed ? ErrorCode.None : ErrorCode.ERR_TARGET_HUNG,
            ErrorMessage: exitConfirmed ? null : closed.Detail,
            Dispatched: true,
            PayloadJson: closedJson);
    }

    private sealed class ManagedBrowserEntry : IAsyncDisposable
    {
        private readonly IDisposable? _guardSub;
        private int _disposed;

        public ManagedBrowserEntry(
            string sessionId,
            ManagedChromiumSession session,
            SiteAllowlistGuard guard,
            IDisposable? guardSub,
            string primaryTargetId,
            string pageSessionId,
            int? primaryWindowId,
            bool headless = false)
        {
            SessionId = sessionId;
            Session = session;
            Guard = guard;
            _guardSub = guardSub;
            PrimaryTargetId = primaryTargetId;
            PageSessionId = pageSessionId;
            PrimaryWindowId = primaryWindowId;
            Headless = headless;
        }

        public string SessionId { get; }
        public ManagedChromiumSession Session { get; }
        public SiteAllowlistGuard Guard { get; }
        public string PrimaryTargetId { get; }
        public string PageSessionId { get; set; }
        public int? PrimaryWindowId { get; }
        public bool Headless { get; }
        public SemaphoreSlim ActionLock { get; } = new(1, 1);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            try
            {
                _guardSub?.Dispose();
            }
            catch
            {
            }

            try
            {
                await Session.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                ActionLock.Dispose();
            }
        }
    }
}
