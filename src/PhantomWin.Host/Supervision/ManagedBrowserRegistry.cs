using System.Collections.Concurrent;
using System.IO;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Identity;

namespace PhantomWin.Host.Supervision;

public sealed record ManagedBrowserRecord(
    string SessionId,
    int BrowserPid,
    long BrowserProcessStartTimeUtcTicks,
    string ExecutablePath,
    string ProfileDirectory,
    string TransportMode,
    int? LoopbackPort,
    IReadOnlyList<string> AllowedOrigins,
    IReadOnlyList<string> AllowedHostPatterns,
    string? InitialUrl,
    DateTimeOffset LaunchedAtUtc,
    WindowRef? AssociatedWindowRef = null,
    long AssociatedHwnd = 0)
{
    public string ExeName => string.IsNullOrWhiteSpace(ExecutablePath)
        ? string.Empty
        : Path.GetFileName(ExecutablePath);
}

/// <summary>
/// Host 侧托管浏览器会话注册表：
/// 通过 PID + 进程启动时间防复用校验区分显式受管浏览器与普通非托管浏览器，
/// 供 <see cref="PhantomWin.Host.Registry.WindowRegistry"/>、<c>HardDenyList</c> 与 <c>Tier3-ChromiumCDP</c> 协同裁决。
/// </summary>
public sealed class ManagedBrowserRegistry
{
    private readonly ConcurrentDictionary<string, ManagedBrowserRecord> _sessions = new(StringComparer.Ordinal);
    private readonly Func<int, long> _getProcessStartTimeUtcTicks;
    private readonly Func<int, long, int, bool> _isSameOrDescendantProcess;

    public ManagedBrowserRegistry(
        Func<int, long>? getProcessStartTimeUtcTicks = null,
        Func<int, long, int, bool>? isSameOrDescendantProcess = null)
    {
        _getProcessStartTimeUtcTicks = getProcessStartTimeUtcTicks ?? WindowIdentityResolver.GetProcessStartTimeUtcTicks;
        _isSameOrDescendantProcess = isSameOrDescendantProcess ?? WindowIdentityResolver.IsSameOrDescendantProcess;
    }

    public int ActiveCount
    {
        get
        {
            PruneDeadSessions();
            return _sessions.Count;
        }
    }

    public void Register(ManagedBrowserRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.SessionId);
        if (record.BrowserPid <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(record), "BrowserPid 必须大于 0。");
        }

        if (record.BrowserProcessStartTimeUtcTicks <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(record), "BrowserProcessStartTimeUtcTicks 必须大于 0（防 PID 复用强绑定）。");
        }

        _sessions[record.SessionId] = record;
    }

    public bool TryGet(string sessionId, out ManagedBrowserRecord? record)
    {
        record = null;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return false;
        }

        if (!_sessions.TryGetValue(sessionId.Trim(), out ManagedBrowserRecord? candidate))
        {
            return false;
        }

        if (!IsRecordAlive(candidate))
        {
            _sessions.TryRemove(candidate.SessionId, out _);
            return false;
        }

        record = candidate;
        return true;
    }

    public bool Unregister(string sessionId) =>
        !string.IsNullOrWhiteSpace(sessionId) &&
        _sessions.TryRemove(sessionId.Trim(), out _);

    public void Clear() => _sessions.Clear();

    public void AssociateWindow(string sessionId, WindowRef windowRef, long hwnd)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        if (_sessions.TryGetValue(sessionId, out ManagedBrowserRecord? current))
        {
            _sessions[sessionId] = current with
            {
                AssociatedWindowRef = windowRef,
                AssociatedHwnd = hwnd
            };
        }
    }

    public IReadOnlyList<ManagedBrowserRecord> ListActive()
    {
        PruneDeadSessions();
        return _sessions.Values
            .OrderBy(r => r.LaunchedAtUtc)
            .ToArray();
    }

    /// <summary>
    /// 供 <see cref="WindowEnumerator"/> 使用的委托：仅当进程 PID（或其受管后代进程）与已登记托管会话启动时间基线校验通过时返回 true。
    /// </summary>
    public bool IsManagedBrowserProcess(long hwnd, int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        foreach (ManagedBrowserRecord record in _sessions.Values)
        {
            if (!IsRecordAlive(record))
            {
                _sessions.TryRemove(record.SessionId, out _);
                continue;
            }

            if (hwnd != 0 && record.AssociatedHwnd != 0 && record.AssociatedHwnd != hwnd)
            {
                continue;
            }

            if (record.BrowserPid == pid ||
                _isSameOrDescendantProcess(record.BrowserPid, record.BrowserProcessStartTimeUtcTicks, pid))
            {
                return true;
            }
        }

        return false;
    }

    public bool TryResolveSessionForWindow(WindowIdentity identity, out ManagedBrowserRecord? record)
    {
        ArgumentNullException.ThrowIfNull(identity);
        record = null;

        int effectivePid = identity.ContentPid > 0 ? identity.ContentPid : identity.Pid;
        if (effectivePid <= 0 || identity.ProcessStartTimeUtcTicks <= 0)
        {
            return false;
        }

        foreach (ManagedBrowserRecord candidate in _sessions.Values)
        {
            if (!IsRecordAlive(candidate))
            {
                _sessions.TryRemove(candidate.SessionId, out _);
                continue;
            }

            if (identity.Hwnd != 0 && candidate.AssociatedHwnd != 0 && candidate.AssociatedHwnd != identity.Hwnd)
            {
                continue;
            }

            bool matched =
                (candidate.BrowserPid == effectivePid &&
                 identity.ProcessStartTimeUtcTicks == candidate.BrowserProcessStartTimeUtcTicks) ||
                _isSameOrDescendantProcess(candidate.BrowserPid, candidate.BrowserProcessStartTimeUtcTicks, effectivePid) ||
                (identity.Pid > 0 && identity.Pid != effectivePid &&
                 _isSameOrDescendantProcess(candidate.BrowserPid, candidate.BrowserProcessStartTimeUtcTicks, identity.Pid));

            if (!matched)
            {
                continue;
            }

            record = candidate;
            return true;
        }

        return false;
    }

    private void PruneDeadSessions()
    {
        foreach (ManagedBrowserRecord record in _sessions.Values)
        {
            if (!IsRecordAlive(record))
            {
                _sessions.TryRemove(record.SessionId, out _);
            }
        }
    }

    private bool IsRecordAlive(ManagedBrowserRecord record)
    {
        if (record.BrowserPid <= 0 || record.BrowserProcessStartTimeUtcTicks <= 0)
        {
            return false;
        }

        long liveTicks = _getProcessStartTimeUtcTicks(record.BrowserPid);
        return liveTicks > 0 && liveTicks == record.BrowserProcessStartTimeUtcTicks;
    }
}
