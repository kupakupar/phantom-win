using System.IO;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Interfaces;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using PhantomWin.Policy;

namespace PhantomWin.Host.Registry;

/// <summary>
/// 授权预检用的轻量窗口摘要，避免高频 observe/act 热路径反复解析磁盘 PE 版本或排序全量能力矩阵。
/// </summary>
public sealed record AuthorizedWindowInfo(
    WindowRef WindowRef,
    WindowIdentity Identity,
    string ExeName,
    string ExePath,
    string? ExeVersion,
    string ClassName,
    WindowFramework Framework,
    IntegrityLevel Integrity,
    WindowVisualState State,
    bool IsManagedBrowser,
    AuthorizationScope AuthorizedScope,
    bool AllowCapture,
    bool AllowUnverified,
    IReadOnlyList<string> ConfirmKeywords,
    bool AllowBackgroundClick = false);

/// <summary>
/// 维护活跃窗口不透明 <see cref="WindowRef"/> 映射、HWND 重用检测、实时窗口身份校验与档案构建。
/// 对外绝不在 <see cref="WindowSummary"/> 暴露底层 HWND。
/// </summary>
public sealed class WindowRegistry : IWindowRegistry
{
    private readonly int _hostEpoch;
    private readonly bool _useDefaultEnumerator;
    private readonly Func<int, Func<long, long>?, IReadOnlyList<EnumeratedWindow>> _enumerateWindows;
    private readonly Func<long, int, long, EnumeratedWindow?> _inspectWindow;
    private readonly Func<long, bool> _isWindowValid;
    private readonly Func<long, int, long, WindowIdentity?> _resolveLiveIdentity;
    private readonly Func<long, int, bool>? _isManagedBrowserPredicate;

    private readonly object _gate = new();
    private readonly Dictionary<string, RegisteredWindow> _entriesByRef = new(StringComparer.Ordinal);
    private readonly Dictionary<long, string> _activeRefByHwnd = new();
    private readonly Dictionary<long, long> _generationByHwnd = new();
    private long _nextRefSequence;

    public WindowRegistry(int hostEpoch = 1, Func<long, int, bool>? isManagedBrowserPredicate = null)
        : this(
            hostEpoch,
            (epoch, genProvider) => WindowEnumerator.EnumerateVisibleOrManagedWindows(epoch, genProvider, isManagedBrowserPredicate),
            (hwnd, epoch, gen) => WindowEnumerator.InspectWindow(hwnd, epoch, gen, isManagedBrowserPredicate),
            WindowIdentityResolver.IsWindowValid,
            WindowIdentityResolver.ResolveIdentity,
            isManagedBrowserPredicate,
            useDefaultEnumerator: true)
    {
    }

    public WindowRegistry(
        int hostEpoch,
        Func<int, Func<long, long>?, IReadOnlyList<EnumeratedWindow>> enumerateWindows,
        Func<long, int, long, EnumeratedWindow?> inspectWindow,
        Func<long, bool> isWindowValid,
        Func<long, int, long, WindowIdentity?> resolveLiveIdentity,
        Func<long, int, bool>? isManagedBrowserPredicate = null)
        : this(
            hostEpoch,
            enumerateWindows,
            inspectWindow,
            isWindowValid,
            resolveLiveIdentity,
            isManagedBrowserPredicate,
            useDefaultEnumerator: false)
    {
    }

    private WindowRegistry(
        int hostEpoch,
        Func<int, Func<long, long>?, IReadOnlyList<EnumeratedWindow>> enumerateWindows,
        Func<long, int, long, EnumeratedWindow?> inspectWindow,
        Func<long, bool> isWindowValid,
        Func<long, int, long, WindowIdentity?> resolveLiveIdentity,
        Func<long, int, bool>? isManagedBrowserPredicate,
        bool useDefaultEnumerator)
    {
        if (hostEpoch <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(hostEpoch), "HostEpoch 必须为正整数。");
        }

        _hostEpoch = hostEpoch;
        _useDefaultEnumerator = useDefaultEnumerator;
        _enumerateWindows = enumerateWindows ?? throw new ArgumentNullException(nameof(enumerateWindows));
        _inspectWindow = inspectWindow ?? throw new ArgumentNullException(nameof(inspectWindow));
        _isWindowValid = isWindowValid ?? throw new ArgumentNullException(nameof(isWindowValid));
        _resolveLiveIdentity = resolveLiveIdentity ?? throw new ArgumentNullException(nameof(resolveLiveIdentity));
        _isManagedBrowserPredicate = isManagedBrowserPredicate;
    }

    public int HostEpoch => _hostEpoch;

    /// <summary>使用当前枚举器或指定窗口快照列表刷新活跃窗口映射。</summary>
    public IReadOnlyList<WindowRef> RefreshWindows(IEnumerable<EnumeratedWindow>? snapshots = null)
    {
        IReadOnlyList<EnumeratedWindow> enumerated = snapshots is not null
            ? snapshots as IReadOnlyList<EnumeratedWindow> ?? snapshots.ToList()
            : _enumerateWindows(_hostEpoch, GetNextOrCurrentGenerationHint);

        var activeRefs = new List<WindowRef>(enumerated.Count);
        var seenHwnds = new HashSet<long>();

        lock (_gate)
        {
            foreach (EnumeratedWindow item in enumerated)
            {
                if (item.Identity.Hwnd == 0)
                {
                    continue;
                }

                seenHwnds.Add(item.Identity.Hwnd);
                RegisteredWindow registered = UpsertLocked(item);
                activeRefs.Add(registered.WindowRef);
            }

            // 清理已关闭或句柄不再有效的残留活跃映射，保留 _entriesByRef 以便区分 ERR_STALE_WINDOW 与 ERR_WINDOW_NOT_FOUND。
            List<long>? disappearedHwnds = null;
            foreach (long trackedHwnd in _activeRefByHwnd.Keys)
            {
                if (!seenHwnds.Contains(trackedHwnd))
                {
                    disappearedHwnds ??= [];
                    disappearedHwnds.Add(trackedHwnd);
                }
            }

            if (disappearedHwnds is not null)
            {
                foreach (long hwnd in disappearedHwnds)
                {
                    if (_activeRefByHwnd.TryGetValue(hwnd, out string? refKey) &&
                        _entriesByRef.TryGetValue(refKey, out RegisteredWindow? existing) &&
                        !_isWindowValid(hwnd))
                    {
                        existing.IsAlive = false;
                        _activeRefByHwnd.Remove(hwnd);
                    }
                }
            }
        }

        return activeRefs;
    }

    public bool TryFindActiveWindowByPid(int pid, long processStartTimeUtcTicks, out WindowRef windowRef, out long hwnd) =>
        TryFindActiveWindowByPid(pid, processStartTimeUtcTicks, expectedWindowBounds: null, out windowRef, out hwnd, out _);

    public bool TryFindActiveWindowByPid(
        int pid,
        long processStartTimeUtcTicks,
        ScreenRect? expectedWindowBounds,
        out WindowRef windowRef,
        out long hwnd,
        out bool ambiguous)
    {
        windowRef = default;
        hwnd = 0;
        ambiguous = false;
        if (pid <= 0 || processStartTimeUtcTicks <= 0)
        {
            return false;
        }

        var candidates = new List<RegisteredWindow>();
        lock (_gate)
        {
            foreach (string refKey in _activeRefByHwnd.Values)
            {
                if (!_entriesByRef.TryGetValue(refKey, out RegisteredWindow? entry) || !entry.IsAlive)
                {
                    continue;
                }

                WindowIdentity id = entry.Snapshot.Identity;
                int effectivePid = id.ContentPid > 0 ? id.ContentPid : id.Pid;
                bool matchedPid;
                if (effectivePid == pid)
                {
                    matchedPid = id.ProcessStartTimeUtcTicks > 0 &&
                                 id.ProcessStartTimeUtcTicks == processStartTimeUtcTicks;
                }
                else
                {
                    matchedPid = WindowIdentityResolver.IsSameOrDescendantProcess(
                        pid,
                        processStartTimeUtcTicks,
                        effectivePid);
                }

                if (!matchedPid)
                {
                    continue;
                }

                candidates.Add(entry);
            }
        }

        if (candidates.Count == 0)
        {
            return false;
        }

        if (expectedWindowBounds is { IsEmpty: false } eb)
        {
            var boundsMatched = new List<RegisteredWindow>();
            foreach (RegisteredWindow entry in candidates)
            {
                ScreenRect rect = entry.Snapshot.ExtendedFrameBounds;
                bool matched = WindowIdentityResolver.IsWindowValid(entry.Snapshot.Identity.Hwnd)
                    ? WindowIdentityResolver.MatchesChromiumWindowBounds(entry.Snapshot.Identity.Hwnd, eb, tolerancePx: 16.0)
                    : WindowIdentityResolver.MatchesChromiumDipBounds(eb, rect, entry.Snapshot.MonitorDpi, tolerancePx: 16.0);
                if (matched)
                {
                    boundsMatched.Add(entry);
                }
            }

            if (boundsMatched.Count > 1)
            {
                ambiguous = true;
                return false;
            }

            if (boundsMatched.Count == 1)
            {
                windowRef = boundsMatched[0].WindowRef;
                hwnd = boundsMatched[0].Snapshot.Identity.Hwnd;
                return true;
            }

            return false;
        }

        if (candidates.Count > 1)
        {
            ambiguous = true;
            return false;
        }

        windowRef = candidates[0].WindowRef;
        hwnd = candidates[0].Snapshot.Identity.Hwnd;
        return true;
    }

    public IReadOnlyList<WindowSummary> ListWindows(string? filter, bool includeUnauthorized, IPolicyEngine policy) =>
        ListWindows(filter, includeUnauthorized, policy, includeProfile: false, admissions: null);

    public IReadOnlyList<WindowSummary> ListWindows(
        string? filter,
        bool includeUnauthorized,
        IPolicyEngine policy,
        bool includeProfile,
        IAdmissionTable? admissions = null)
    {
        ArgumentNullException.ThrowIfNull(policy);

        using IDisposable? policyBatch = (policy as PolicyEngine)?.BeginEvaluationBatch();

        IReadOnlyList<EnumeratedWindow> liveWindows = _useDefaultEnumerator && !includeUnauthorized
            ? WindowEnumerator.EnumerateVisibleOrManagedWindows(
                _hostEpoch,
                GetNextOrCurrentGenerationHint,
                _isManagedBrowserPredicate,
                (exePath, exeName, hwnd, pid) =>
                    (_isManagedBrowserPredicate is not null && _isManagedBrowserPredicate(hwnd, pid)) ||
                    policy.GetScope(exePath, exeName, out _, out _, out _) != AuthorizationScope.Denied)
            : _enumerateWindows(_hostEpoch, GetNextOrCurrentGenerationHint);

        var summaries = new List<WindowSummary>();
        var seenHwnds = new HashSet<long>();
        string? normalizedFilter = string.IsNullOrWhiteSpace(filter) ? null : filter.Trim();

        lock (_gate)
        {
            foreach (EnumeratedWindow item in liveWindows)
            {
                if (item.Identity.Hwnd == 0)
                {
                    continue;
                }

                seenHwnds.Add(item.Identity.Hwnd);

                // 硬黑名单窗口（跨会话/安全桌面/UIPI 提权/宿主/凭证桌面/密码管理器/未托管浏览器）绝不出现在列表中。
                bool hardBlacklisted = policy.IsHardBlacklisted(
                    item.ExeName,
                    item.ClassName,
                    item.Identity.SessionId,
                    item.Identity.DesktopName,
                    item.Integrity,
                    item.Framework,
                    item.IsManagedBrowser);

                if (hardBlacklisted)
                {
                    InvalidateHwndLocked(item.Identity.Hwnd);
                    continue;
                }

                AuthorizationScope scope = policy.GetScope(
                    item.ExePath,
                    item.ExeName,
                    out bool allowCapture,
                    out bool allowUnverified,
                    out _);
                bool authorized = scope != AuthorizationScope.Denied;

                if (!includeUnauthorized && !authorized)
                {
                    continue;
                }

                // 未授权窗口隐藏标题，且过滤器不得匹配被脱敏的未授权标题，防止标题侧信道泄露。
                string? exposedTitle = authorized ? item.Title : null;
                if (normalizedFilter is not null &&
                    !MatchesFilter(item.ExeName, exposedTitle, normalizedFilter))
                {
                    continue;
                }

                RegisteredWindow registered = UpsertLocked(item);
                if (includeProfile && authorized)
                {
                    bool allowBackgroundClick = policy.IsBackgroundClickAllowed(item.ExePath, item.ExeName);
                    int learnedCount = 0;
                    if (admissions is not null)
                    {
                        IReadOnlyList<AdmissionEntry> caps = admissions.GetWindowCapabilities(
                            item.Framework,
                            item.ExeName,
                            item.ExeVersion);
                        foreach (AdmissionEntry cap in caps)
                        {
                            if (cap.State == AdmissionState.Rejected &&
                                string.Equals(cap.Source, "learned", StringComparison.OrdinalIgnoreCase))
                            {
                                learnedCount++;
                            }
                        }
                    }

                    summaries.Add(new WindowSummary(
                        WindowRef: registered.WindowRef,
                        ExeName: item.ExeName,
                        Title: exposedTitle,
                        State: item.State,
                        Authorized: true,
                        IsManagedBrowser: item.IsManagedBrowser,
                        Framework: item.Framework,
                        AuthorizedScope: scope,
                        AllowCapture: allowCapture,
                        AllowBackgroundClick: allowBackgroundClick,
                        AllowUnverified: allowUnverified,
                        LearnedUnsafeCount: learnedCount));
                }
                else
                {
                    summaries.Add(new WindowSummary(
                        WindowRef: registered.WindowRef,
                        ExeName: item.ExeName,
                        Title: exposedTitle,
                        State: item.State,
                        Authorized: authorized,
                        IsManagedBrowser: item.IsManagedBrowser));
                }
            }

            List<long>? disappearedHwnds = null;
            foreach (long trackedHwnd in _activeRefByHwnd.Keys)
            {
                if (!seenHwnds.Contains(trackedHwnd))
                {
                    disappearedHwnds ??= [];
                    disappearedHwnds.Add(trackedHwnd);
                }
            }

            if (disappearedHwnds is not null)
            {
                foreach (long hwnd in disappearedHwnds)
                {
                    if (!_isWindowValid(hwnd))
                    {
                        InvalidateHwndLocked(hwnd);
                    }
                }
            }
        }

        return summaries;
    }

    /// <summary>
    /// 发现并注册指定进程（或其派生的子进程）新创建的顶层已授权窗口（HWND 不在 <paramref name="preExistingHwnds"/> 中）。
    /// </summary>
    public IReadOnlyList<WindowSummary> DiscoverNewAuthorizedWindowsForProcess(
        int pid,
        int contentPid,
        long processStartTimeUtcTicks,
        IReadOnlySet<long> preExistingHwnds,
        IPolicyEngine policy)
    {
        ArgumentNullException.ThrowIfNull(preExistingHwnds);
        ArgumentNullException.ThrowIfNull(policy);

        if (pid <= 0 && contentPid <= 0)
        {
            return [];
        }

        using IDisposable? policyBatch = (policy as PolicyEngine)?.BeginEvaluationBatch();

        IReadOnlyList<EnumeratedWindow> candidates = _useDefaultEnumerator
            ? WindowEnumerator.EnumerateVisibleOrManagedWindows(
                _hostEpoch,
                GetNextOrCurrentGenerationHint,
                _isManagedBrowserPredicate,
                (_, _, hwnd, effectivePid) =>
                    !preExistingHwnds.Contains(hwnd) &&
                    effectivePid > 0 &&
                    (effectivePid == pid ||
                     (contentPid > 0 && effectivePid == contentPid) ||
                     WindowIdentityResolver.IsSameOrDescendantProcess(pid, processStartTimeUtcTicks, effectivePid)))
            : _enumerateWindows(_hostEpoch, GetNextOrCurrentGenerationHint);

        var spawned = new List<WindowSummary>();
        lock (_gate)
        {
            foreach (EnumeratedWindow item in candidates)
            {
                long hwnd = item.Identity.Hwnd;
                if (hwnd == 0 || preExistingHwnds.Contains(hwnd))
                {
                    continue;
                }

                int effectivePid = item.Identity.ContentPid > 0 ? item.Identity.ContentPid : item.Identity.Pid;
                bool belongsToTarget = effectivePid == pid ||
                                       item.Identity.Pid == pid ||
                                       (contentPid > 0 && (effectivePid == contentPid || item.Identity.Pid == contentPid)) ||
                                       WindowIdentityResolver.IsSameOrDescendantProcess(pid, processStartTimeUtcTicks, effectivePid);
                if (!belongsToTarget)
                {
                    continue;
                }

                if (policy.IsHardBlacklisted(
                        item.ExeName,
                        item.ClassName,
                        item.Identity.SessionId,
                        item.Identity.DesktopName,
                        item.Integrity,
                        item.Framework,
                        item.IsManagedBrowser))
                {
                    continue;
                }

                AuthorizationScope scope = policy.GetScope(
                    item.ExePath,
                    item.ExeName,
                    out _,
                    out _,
                    out _);
                if (scope == AuthorizationScope.Denied)
                {
                    continue;
                }

                RegisteredWindow registered = UpsertLocked(item);
                spawned.Add(new WindowSummary(
                    WindowRef: registered.WindowRef,
                    ExeName: item.ExeName,
                    Title: item.Title,
                    State: item.State,
                    Authorized: true,
                    IsManagedBrowser: item.IsManagedBrowser,
                    Framework: item.Framework,
                    AuthorizedScope: scope));
            }
        }

        return spawned;
    }

    public bool TryResolve(WindowRef windowRef, out WindowIdentity? identity, out ErrorCode error)
    {
        identity = null;
        error = ErrorCode.None;

        if (string.IsNullOrWhiteSpace(windowRef.Value))
        {
            error = ErrorCode.ERR_WINDOW_NOT_FOUND;
            return false;
        }

        WindowIdentity expected;
        long expectedContentStartTicks;
        lock (_gate)
        {
            if (!_entriesByRef.TryGetValue(windowRef.Value, out RegisteredWindow? entry))
            {
                error = ErrorCode.ERR_WINDOW_NOT_FOUND;
                return false;
            }

            if (!entry.IsAlive)
            {
                error = ErrorCode.ERR_STALE_WINDOW;
                return false;
            }

            expected = entry.Snapshot.Identity;
            expectedContentStartTicks = entry.ContentProcessStartTimeUtcTicks;
            if (expected.HostEpoch != _hostEpoch)
            {
                MarkStaleLocked(entry);
                error = ErrorCode.ERR_STALE_WINDOW;
                return false;
            }
        }

        if (!_isWindowValid(expected.Hwnd))
        {
            MarkStaleByRef(windowRef.Value);
            error = ErrorCode.ERR_STALE_WINDOW;
            return false;
        }

        WindowIdentity? live = _resolveLiveIdentity(expected.Hwnd, _hostEpoch, expected.Generation);
        if (live is null || !IsIdentityConsistent(expected, live, _hostEpoch))
        {
            MarkStaleByRef(windowRef.Value);
            error = ErrorCode.ERR_STALE_WINDOW;
            return false;
        }

        if (expected.ContentPid > 0 && expectedContentStartTicks > 0)
        {
            long liveContentStartTicks = WindowIdentityResolver.GetProcessStartTimeUtcTicks(live.ContentPid);
            if (liveContentStartTicks <= 0 || liveContentStartTicks != expectedContentStartTicks)
            {
                MarkStaleByRef(windowRef.Value);
                error = ErrorCode.ERR_STALE_WINDOW;
                return false;
            }

            if (live.ContentHwnd != 0 && WindowIdentityResolver.GetWindowProcessId(live.ContentHwnd) != live.ContentPid)
            {
                MarkStaleByRef(windowRef.Value);
                error = ErrorCode.ERR_STALE_WINDOW;
                return false;
            }
        }

        lock (_gate)
        {
            if (!_entriesByRef.TryGetValue(windowRef.Value, out RegisteredWindow? entry) || !entry.IsAlive)
            {
                error = ErrorCode.ERR_STALE_WINDOW;
                return false;
            }

            if (entry.Snapshot.Identity != live)
            {
                entry.Snapshot = entry.Snapshot with { Identity = live };
            }
        }

        identity = live;
        error = ErrorCode.None;
        return true;
    }

    /// <summary>
    /// 高频热路径授权与状态核验：复用已登记窗口的静态进程元数据，仅实时核验句柄身份、最新视觉状态与当前策略规则。
    /// </summary>
    public bool TryResolveAuthorized(
        WindowRef windowRef,
        IPolicyEngine policy,
        out WindowIdentity? identity,
        out AuthorizedWindowInfo? info,
        out ErrorCode error)
    {
        ArgumentNullException.ThrowIfNull(policy);

        info = null;
        if (!TryResolve(windowRef, out identity, out error) || identity is null)
        {
            return false;
        }

        EnumeratedWindow snapshot;
        lock (_gate)
        {
            if (!_entriesByRef.TryGetValue(windowRef.Value, out RegisteredWindow? entry) || !entry.IsAlive)
            {
                identity = null;
                error = ErrorCode.ERR_STALE_WINDOW;
                return false;
            }

            snapshot = entry.Snapshot;
        }

        WindowVisualState liveState = WindowIdentityResolver.GetVisualState(identity.Hwnd);
        int effectivePid = identity.ContentPid > 0 ? identity.ContentPid : identity.Pid;
        bool isManagedBrowser = _isManagedBrowserPredicate is not null
            ? _isManagedBrowserPredicate(identity.Hwnd, effectivePid)
            : snapshot.IsManagedBrowser;

        using IDisposable? policyBatch = (policy as PolicyEngine)?.BeginEvaluationBatch();

        bool hardBlacklisted = policy.IsHardBlacklisted(
            snapshot.ExeName,
            snapshot.ClassName,
            identity.SessionId,
            identity.DesktopName,
            snapshot.Integrity,
            snapshot.Framework,
            isManagedBrowser);

        AuthorizationScope scope;
        bool allowCapture;
        bool allowBackgroundClick;
        bool allowUnverified;
        IReadOnlyList<string> confirmKeywords;

        if (hardBlacklisted)
        {
            scope = AuthorizationScope.Denied;
            allowCapture = false;
            allowBackgroundClick = false;
            allowUnverified = false;
            confirmKeywords = [];
        }
        else
        {
            scope = policy.GetScope(
                snapshot.ExePath,
                snapshot.ExeName,
                out allowCapture,
                out allowUnverified,
                out confirmKeywords);
            allowBackgroundClick = scope != AuthorizationScope.Denied &&
                                   policy.IsBackgroundClickAllowed(snapshot.ExePath, snapshot.ExeName);
        }

        info = new AuthorizedWindowInfo(
            WindowRef: windowRef,
            Identity: identity,
            ExeName: snapshot.ExeName,
            ExePath: snapshot.ExePath,
            ExeVersion: snapshot.ExeVersion,
            ClassName: snapshot.ClassName,
            Framework: snapshot.Framework,
            Integrity: snapshot.Integrity,
            State: liveState,
            IsManagedBrowser: isManagedBrowser,
            AuthorizedScope: scope,
            AllowCapture: allowCapture,
            AllowUnverified: allowUnverified,
            ConfirmKeywords: confirmKeywords,
            AllowBackgroundClick: allowBackgroundClick);

        error = ErrorCode.None;
        return true;
    }

    public WindowProfile? InspectProfile(WindowRef windowRef, IPolicyEngine policy, IAdmissionTable admissions)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(admissions);

        if (!TryResolve(windowRef, out WindowIdentity? liveIdentity, out _) || liveIdentity is null)
        {
            return null;
        }

        EnumeratedWindow? inspected = _inspectWindow(liveIdentity.Hwnd, _hostEpoch, liveIdentity.Generation);
        EnumeratedWindow snapshot;

        lock (_gate)
        {
            if (!_entriesByRef.TryGetValue(windowRef.Value, out RegisteredWindow? entry) || !entry.IsAlive)
            {
                return null;
            }

            if (inspected is not null && IsIdentityConsistent(liveIdentity, inspected.Identity, _hostEpoch))
            {
                entry.Snapshot = inspected with { Identity = liveIdentity };
            }

            snapshot = entry.Snapshot;
        }

        int effectiveProfilePid = snapshot.Identity.ContentPid > 0 ? snapshot.Identity.ContentPid : snapshot.Identity.Pid;
        bool isManagedBrowser = _isManagedBrowserPredicate is not null
            ? _isManagedBrowserPredicate(snapshot.Identity.Hwnd, effectiveProfilePid)
            : snapshot.IsManagedBrowser;

        using IDisposable? policyBatch = (policy as PolicyEngine)?.BeginEvaluationBatch();

        bool hardBlacklisted = policy.IsHardBlacklisted(
            snapshot.ExeName,
            snapshot.ClassName,
            snapshot.Identity.SessionId,
            snapshot.Identity.DesktopName,
            snapshot.Integrity,
            snapshot.Framework,
            isManagedBrowser);

        AuthorizationScope scope;
        bool allowCapture;
        bool allowBackgroundClick;
        bool allowUnverified;
        if (hardBlacklisted)
        {
            scope = AuthorizationScope.Denied;
            allowCapture = false;
            allowBackgroundClick = false;
            allowUnverified = false;
        }
        else
        {
            scope = policy.GetScope(
                snapshot.ExePath,
                snapshot.ExeName,
                out allowCapture,
                out allowUnverified,
                out _);
            allowBackgroundClick = scope != AuthorizationScope.Denied &&
                                   policy.IsBackgroundClickAllowed(snapshot.ExePath, snapshot.ExeName);
        }

        IReadOnlyList<AdmissionEntry> capabilities = admissions.GetWindowCapabilities(
            snapshot.Framework,
            snapshot.ExeName,
            snapshot.ExeVersion);

        var admittedActions = new List<AdmissionKey>();
        var learnedUnsafe = new List<AdmissionKey>();
        foreach (AdmissionEntry capability in capabilities)
        {
            if (capability.State == AdmissionState.Admitted)
            {
                admittedActions.Add(capability.Key);
            }
            else if (capability.State == AdmissionState.Rejected &&
                     string.Equals(capability.Source, "learned", StringComparison.OrdinalIgnoreCase))
            {
                learnedUnsafe.Add(capability.Key);
            }
        }

        string safeTitle = scope == AuthorizationScope.Denied ? string.Empty : snapshot.Title;

        return new WindowProfile(
            WindowRef: windowRef,
            Identity: snapshot.Identity,
            ExeName: snapshot.ExeName,
            ExePath: snapshot.ExePath,
            ExeVersion: snapshot.ExeVersion,
            Title: safeTitle,
            ClassName: snapshot.ClassName,
            Framework: snapshot.Framework,
            Integrity: snapshot.Integrity,
            MonitorDpi: snapshot.MonitorDpi,
            Awareness: snapshot.Awareness,
            State: snapshot.State,
            CaptureProtected: snapshot.CaptureProtected,
            AuthorizedScope: scope,
            AllowCapture: allowCapture,
            AllowUnverified: allowUnverified,
            AdmittedActions: admittedActions,
            LearnedUnsafe: learnedUnsafe,
            IsManagedBrowser: isManagedBrowser,
            AllowBackgroundClick: allowBackgroundClick);
    }

    private long GetNextOrCurrentGenerationHint(long hwnd)
    {
        lock (_gate)
        {
            if (_activeRefByHwnd.TryGetValue(hwnd, out string? refKey) &&
                _entriesByRef.TryGetValue(refKey, out RegisteredWindow? entry) &&
                entry.IsAlive)
            {
                return entry.Snapshot.Identity.Generation;
            }

            return _generationByHwnd.TryGetValue(hwnd, out long prevGen) ? prevGen + 1 : 1;
        }
    }

    private RegisteredWindow UpsertLocked(EnumeratedWindow item)
    {
        long hwnd = item.Identity.Hwnd;

        long itemContentStartTicks = item.Identity.ContentPid > 0
            ? WindowIdentityResolver.GetProcessStartTimeUtcTicks(item.Identity.ContentPid)
            : 0L;

        if (_activeRefByHwnd.TryGetValue(hwnd, out string? existingRefKey) &&
            _entriesByRef.TryGetValue(existingRefKey, out RegisteredWindow? existing))
        {
            bool contentStartConsistent =
                existing.ContentProcessStartTimeUtcTicks == itemContentStartTicks ||
                existing.ContentProcessStartTimeUtcTicks == 0 ||
                itemContentStartTicks == 0;

            bool sameInstance =
                existing.IsAlive &&
                existing.Snapshot.Identity.HostEpoch == _hostEpoch &&
                existing.Snapshot.Identity.SessionId == item.Identity.SessionId &&
                string.Equals(existing.Snapshot.Identity.DesktopName, item.Identity.DesktopName, StringComparison.OrdinalIgnoreCase) &&
                existing.Snapshot.Identity.Pid == item.Identity.Pid &&
                existing.Snapshot.Identity.ProcessStartTimeUtcTicks == item.Identity.ProcessStartTimeUtcTicks &&
                existing.Snapshot.Identity.ContentPid == item.Identity.ContentPid &&
                existing.Snapshot.Identity.ContentHwnd == item.Identity.ContentHwnd &&
                contentStartConsistent &&
                (item.Identity.Generation <= 0 || item.Identity.Generation == existing.Snapshot.Identity.Generation);

            if (sameInstance)
            {
                WindowIdentity updatedIdentity = item.Identity with
                {
                    Generation = existing.Snapshot.Identity.Generation,
                    HostEpoch = _hostEpoch
                };
                existing.Snapshot = item with { Identity = updatedIdentity };
                if (existing.ContentProcessStartTimeUtcTicks == 0 && itemContentStartTicks > 0)
                {
                    existing.ContentProcessStartTimeUtcTicks = itemContentStartTicks;
                }
                return existing;
            }

            // 检测到句柄被新进程/新实例/新 UWP 内容进程重用：标记旧 WindowRef 失效，递增 Generation 并分配新 WindowRef。
            existing.IsAlive = false;
        }

        long prevGen = _generationByHwnd.TryGetValue(hwnd, out long recordedGen) ? recordedGen : 0;
        long nextGen = Math.Max(prevGen + 1, item.Identity.Generation > 0 ? item.Identity.Generation : 1);
        _generationByHwnd[hwnd] = nextGen;

        var newRef = new WindowRef($"w_{++_nextRefSequence}");
        WindowIdentity normalizedIdentity = item.Identity with
        {
            Generation = nextGen,
            HostEpoch = _hostEpoch
        };
        var registered = new RegisteredWindow(
            newRef,
            item with { Identity = normalizedIdentity },
            itemContentStartTicks);
        _entriesByRef[newRef.Value] = registered;
        _activeRefByHwnd[hwnd] = newRef.Value;
        return registered;
    }

    private void InvalidateHwndLocked(long hwnd)
    {
        if (_activeRefByHwnd.TryGetValue(hwnd, out string? refKey))
        {
            if (_entriesByRef.TryGetValue(refKey, out RegisteredWindow? existing))
            {
                existing.IsAlive = false;
            }

            _activeRefByHwnd.Remove(hwnd);
        }
    }

    private void MarkStaleByRef(string refKey)
    {
        lock (_gate)
        {
            if (_entriesByRef.TryGetValue(refKey, out RegisteredWindow? entry))
            {
                MarkStaleLocked(entry);
            }
        }
    }

    private void MarkStaleLocked(RegisteredWindow entry)
    {
        entry.IsAlive = false;
        long hwnd = entry.Snapshot.Identity.Hwnd;
        if (_activeRefByHwnd.TryGetValue(hwnd, out string? activeRefKey) &&
            string.Equals(activeRefKey, entry.WindowRef.Value, StringComparison.Ordinal))
        {
            _activeRefByHwnd.Remove(hwnd);
        }
    }

    private static bool IsIdentityConsistent(WindowIdentity expected, WindowIdentity live, int hostEpoch)
    {
        return live.Hwnd == expected.Hwnd &&
               live.SessionId == expected.SessionId &&
               string.Equals(live.DesktopName, expected.DesktopName, StringComparison.OrdinalIgnoreCase) &&
               live.Pid == expected.Pid &&
               live.ProcessStartTimeUtcTicks == expected.ProcessStartTimeUtcTicks &&
               live.ContentPid == expected.ContentPid &&
               live.ContentHwnd == expected.ContentHwnd &&
               live.Generation == expected.Generation &&
               live.HostEpoch == expected.HostEpoch &&
               live.HostEpoch == hostEpoch;
    }

    private static bool MatchesFilter(string exeName, string? title, string filter)
    {
        if (exeName.Contains(filter, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return !string.IsNullOrEmpty(title) &&
               title.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class RegisteredWindow(WindowRef windowRef, EnumeratedWindow snapshot, long contentStartTicks)
    {
        public WindowRef WindowRef { get; } = windowRef;
        public EnumeratedWindow Snapshot { get; set; } = snapshot;
        public long ContentProcessStartTimeUtcTicks { get; set; } = contentStartTicks;
        public bool IsAlive { get; set; } = true;
    }
}
