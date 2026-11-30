using System.Collections.Frozen;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Interfaces;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Guard;

/// <summary>
/// 两级熔断器：
/// 1. 窗口级冻结：单次后台入侵或同窗口连续 >= 2 次写失败即冻结该窗口；入侵同时触发学习表自动降级。
/// 2. 全局只读冻结：全局异常累计 >= 3 次触发全局只读模式，仅允许只读观测与状态查询工具。
/// </summary>
public sealed class CircuitBreaker
{
    public static readonly TimeSpan DefaultCooldown = TimeSpan.FromMinutes(5);
    public const int DefaultConsecutiveFailureThreshold = 2;
    public const int DefaultGlobalAnomalyThreshold = 3;

    private static readonly FrozenSet<string> ReadOnlyTools = new[]
    {
        "list_windows",
        "inspect_window_profile",
        "observe",
        "wait_for",
        "operation_status"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly IAdmissionTable? _admissionTable;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _cooldown;
    private readonly int _consecutiveFailureThreshold;
    private readonly int _globalAnomalyThreshold;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, WindowBreakerState> _windows = new(StringComparer.Ordinal);

    private int _globalAnomalyCount;
    private bool _globalFrozen;
    private DateTimeOffset _globalFrozenAtUtc;
    private string? _globalFreezeReason;

    public CircuitBreaker(
        IAdmissionTable? admissionTable = null,
        TimeProvider? timeProvider = null,
        TimeSpan? cooldown = null,
        int consecutiveFailureThreshold = DefaultConsecutiveFailureThreshold,
        int globalAnomalyThreshold = DefaultGlobalAnomalyThreshold)
    {
        if (cooldown is { } span && span < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(cooldown), "冷静期不能为负数。");
        }

        if (consecutiveFailureThreshold <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(consecutiveFailureThreshold), "连续失败阈值必须大于 0。");
        }

        if (globalAnomalyThreshold <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(globalAnomalyThreshold), "全局异常阈值必须大于 0。");
        }

        _admissionTable = admissionTable;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cooldown = cooldown ?? DefaultCooldown;
        _consecutiveFailureThreshold = consecutiveFailureThreshold;
        _globalAnomalyThreshold = globalAnomalyThreshold;
    }

    public bool IsGlobalFrozen
    {
        get
        {
            lock (_sync)
            {
                RefreshGlobalStateLocked(_timeProvider.GetUtcNow());
                return _globalFrozen;
            }
        }
    }

    public int GlobalAnomalyCount
    {
        get
        {
            lock (_sync)
            {
                RefreshGlobalStateLocked(_timeProvider.GetUtcNow());
                return _globalAnomalyCount;
            }
        }
    }

    public string? GlobalFreezeReason
    {
        get
        {
            lock (_sync)
            {
                RefreshGlobalStateLocked(_timeProvider.GetUtcNow());
                return _globalFrozen ? _globalFreezeReason : null;
            }
        }
    }

    public static bool IsReadOnlyTool(string toolName) =>
        !string.IsNullOrWhiteSpace(toolName) && ReadOnlyTools.Contains(toolName);

    /// <summary>
    /// 关闭已有受管浏览器会话属于安全停机与孤儿清理操作；即使全局熔断生效，也必须允许显式 <c>close</c>。
    /// </summary>
    public static bool IsManagedBrowserCloseAllowed() => true;

    public bool IsWindowFrozen(WindowRef windowRef)
    {
        if (string.IsNullOrWhiteSpace(windowRef.Value))
        {
            return false;
        }

        lock (_sync)
        {
            if (!_windows.TryGetValue(windowRef.Value, out WindowBreakerState? state))
            {
                return false;
            }

            RefreshWindowStateLocked(state, _timeProvider.GetUtcNow());
            return state.IsFrozen;
        }
    }

    public int GetConsecutiveFailures(WindowRef windowRef)
    {
        if (string.IsNullOrWhiteSpace(windowRef.Value))
        {
            return 0;
        }

        lock (_sync)
        {
            if (!_windows.TryGetValue(windowRef.Value, out WindowBreakerState? state))
            {
                return 0;
            }

            RefreshWindowStateLocked(state, _timeProvider.GetUtcNow());
            return state.ConsecutiveFailures;
        }
    }

    public ErrorCode CheckWriteAllowed(WindowRef windowRef)
    {
        lock (_sync)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            RefreshGlobalStateLocked(now);
            if (_globalFrozen)
            {
                return ErrorCode.ERR_WRITES_FROZEN;
            }

            if (!string.IsNullOrWhiteSpace(windowRef.Value) &&
                _windows.TryGetValue(windowRef.Value, out WindowBreakerState? state))
            {
                RefreshWindowStateLocked(state, now);
                if (state.IsFrozen)
                {
                    return ErrorCode.ERR_WRITES_FROZEN;
                }
            }

            return ErrorCode.None;
        }
    }

    public bool IsToolAllowed(string toolName, WindowRef? windowRef, out ErrorCode errorCode)
    {
        if (IsReadOnlyTool(toolName))
        {
            errorCode = ErrorCode.None;
            return true;
        }

        lock (_sync)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            RefreshGlobalStateLocked(now);
            if (_globalFrozen)
            {
                errorCode = ErrorCode.ERR_WRITES_FROZEN;
                return false;
            }

            if (windowRef is { Value: { Length: > 0 } key } &&
                _windows.TryGetValue(key, out WindowBreakerState? state))
            {
                RefreshWindowStateLocked(state, now);
                if (state.IsFrozen)
                {
                    errorCode = ErrorCode.ERR_WRITES_FROZEN;
                    return false;
                }
            }

            errorCode = ErrorCode.None;
            return true;
        }
    }

    /// <summary>
    /// 记录一次焦点/前台/弹窗/光标/捕获入侵：立即冻结目标窗口，自动降级准入组合，并计入全局异常。
    /// </summary>
    public void RecordIntrusion(WindowRef windowRef, AdmissionKey? admissionKey, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowRef.Value);
        string effectiveReason = string.IsNullOrWhiteSpace(reason) ? "Guard intrusion detected." : reason;

        lock (_sync)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            WindowBreakerState state = GetOrCreateWindowStateLocked(windowRef.Value, now);
            state.IsFrozen = true;
            state.FrozenByIntrusion = true;
            state.FrozenAtUtc = now;
            state.FreezeReason = effectiveReason;

            IncrementGlobalAnomalyLocked(now, effectiveReason);
        }

        if (admissionKey is not null)
        {
            _admissionTable?.RecordLearnedUnsafe(admissionKey, effectiveReason);
        }
    }

    /// <summary>
    /// 记录一次写操作失败；同窗口连续达到阈值时冻结该窗口并计入一次全局异常。
    /// </summary>
    public void RecordWriteFailure(WindowRef windowRef, string? reason = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowRef.Value);
        string effectiveReason = string.IsNullOrWhiteSpace(reason) ? "Consecutive write failures." : reason;

        lock (_sync)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            WindowBreakerState state = GetOrCreateWindowStateLocked(windowRef.Value, now);
            state.ConsecutiveFailures++;

            if (!state.IsFrozen && state.ConsecutiveFailures >= _consecutiveFailureThreshold)
            {
                state.IsFrozen = true;
                state.FrozenByIntrusion = false;
                state.FrozenAtUtc = now;
                state.FreezeReason = effectiveReason;
                IncrementGlobalAnomalyLocked(now, effectiveReason);
            }
        }
    }

    /// <summary>
    /// 正常写成功仅重置连续普通失败计数，不会自动解冻已被入侵冻结的窗口。
    /// </summary>
    public void RecordWriteSuccess(WindowRef windowRef)
    {
        if (string.IsNullOrWhiteSpace(windowRef.Value))
        {
            return;
        }

        lock (_sync)
        {
            if (!_windows.TryGetValue(windowRef.Value, out WindowBreakerState? state))
            {
                return;
            }

            RefreshWindowStateLocked(state, _timeProvider.GetUtcNow());
            state.ConsecutiveFailures = 0;
        }
    }

    /// <summary>
    /// 记录一次不绑定特定窗口或独立触发的全局异常，累计达到阈值后触发全局只读冻结。
    /// </summary>
    public void RecordGlobalAnomaly(string reason)
    {
        string effectiveReason = string.IsNullOrWhiteSpace(reason) ? "Global guard anomaly." : reason;

        lock (_sync)
        {
            IncrementGlobalAnomalyLocked(_timeProvider.GetUtcNow(), effectiveReason);
        }
    }

    public bool UnfreezeWindow(WindowRef windowRef)
    {
        if (string.IsNullOrWhiteSpace(windowRef.Value))
        {
            return false;
        }

        lock (_sync)
        {
            if (!_windows.TryGetValue(windowRef.Value, out WindowBreakerState? state))
            {
                return false;
            }

            bool wasFrozen = state.IsFrozen;
            state.Reset();
            return wasFrozen;
        }
    }

    public void UnfreezeAll()
    {
        lock (_sync)
        {
            _globalFrozen = false;
            _globalAnomalyCount = 0;
            _globalFrozenAtUtc = default;
            _globalFreezeReason = null;
            _windows.Clear();
        }
    }

    private WindowBreakerState GetOrCreateWindowStateLocked(string windowKey, DateTimeOffset now)
    {
        if (!_windows.TryGetValue(windowKey, out WindowBreakerState? state))
        {
            state = new WindowBreakerState();
            _windows[windowKey] = state;
            return state;
        }

        RefreshWindowStateLocked(state, now);
        return state;
    }

    private void RefreshWindowStateLocked(WindowBreakerState state, DateTimeOffset now)
    {
        if (state.IsFrozen && IsCooldownElapsed(state.FrozenAtUtc, now))
        {
            state.Reset();
        }
    }

    private void RefreshGlobalStateLocked(DateTimeOffset now)
    {
        if (_globalFrozen && IsCooldownElapsed(_globalFrozenAtUtc, now))
        {
            _globalFrozen = false;
            _globalAnomalyCount = 0;
            _globalFrozenAtUtc = default;
            _globalFreezeReason = null;
        }
    }

    private bool IsCooldownElapsed(DateTimeOffset frozenAtUtc, DateTimeOffset now) =>
        _cooldown > TimeSpan.Zero && (now - frozenAtUtc) >= _cooldown;

    private void IncrementGlobalAnomalyLocked(DateTimeOffset now, string reason)
    {
        RefreshGlobalStateLocked(now);
        _globalAnomalyCount++;

        if (!_globalFrozen && _globalAnomalyCount >= _globalAnomalyThreshold)
        {
            _globalFrozen = true;
            _globalFrozenAtUtc = now;
            _globalFreezeReason = reason;
        }
    }

    private sealed class WindowBreakerState
    {
        public int ConsecutiveFailures { get; set; }
        public bool IsFrozen { get; set; }
        public bool FrozenByIntrusion { get; set; }
        public DateTimeOffset FrozenAtUtc { get; set; }
        public string? FreezeReason { get; set; }

        public void Reset()
        {
            ConsecutiveFailures = 0;
            IsFrozen = false;
            FrozenByIntrusion = false;
            FrozenAtUtc = default;
            FreezeReason = null;
        }
    }
}
