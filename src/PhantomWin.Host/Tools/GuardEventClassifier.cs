using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;

namespace PhantomWin.Host.Tools;

internal readonly record struct GuardClassification(
    IReadOnlyList<GuardEventRecord> RealViolations,
    IReadOnlyList<GuardEventRecord> AppSpawnedEvents,
    IReadOnlyList<GuardEventRecord> Suspects);

/// <summary>
/// 焦点/光标/剪贴板守卫事件分类器（Single Source of Truth）：
/// 统一区分真实外部入侵（Violated）、目标应用自发弹窗（AppSpawned）与疑似干扰（Suspect）。
/// </summary>
internal static class GuardEventClassifier
{
    internal static GuardClassification ClassifyGuardEvents(
        IReadOnlyList<GuardEventRecord> events,
        WindowIdentity target,
        IReadOnlySet<long> preExistingProcessHwnds)
    {
        return ClassifyGuardEvents(
            events,
            target,
            preExistingProcessHwnds,
            WindowIdentityResolver.GetRootWindowHwnd,
            WindowIdentityResolver.IsSameOrDescendantProcess);
    }

    internal static GuardClassification ClassifyGuardEvents(
        IReadOnlyList<GuardEventRecord> events,
        WindowIdentity target,
        IReadOnlySet<long> preExistingProcessHwnds,
        Func<long, long> getRootWindowHwnd,
        Func<int, long, int, bool> isSameOrDescendantProcess)
    {
        if (events.Count == 0)
        {
            return new GuardClassification([], [], []);
        }

        var realViolations = new List<GuardEventRecord>();
        var appSpawnedEvents = new List<GuardEventRecord>();
        var suspects = new List<GuardEventRecord>();
        List<GuardEventRecord>? sentinelEvents = null;

        foreach (GuardEventRecord ev in events)
        {
            if (IsSuspectEvent(ev))
            {
                suspects.Add(ev);
                continue;
            }

            switch (ev.Kind)
            {
                case GuardEventKind.CursorMoved:
                    if (!HasAdjacentHardwareInput(events, ev))
                    {
                        realViolations.Add(ev);
                    }
                    break;

                case GuardEventKind.ClipboardUpdated:
                    realViolations.Add(ev);
                    break;

                case GuardEventKind.SentinelDeactivated:
                    sentinelEvents ??= [];
                    sentinelEvents.Add(ev);
                    break;

                case GuardEventKind.ForegroundChanged:
                case GuardEventKind.FocusChanged:
                    if (IsAppSpawnedWindowEvent(ev, target, preExistingProcessHwnds, getRootWindowHwnd, isSameOrDescendantProcess))
                    {
                        appSpawnedEvents.Add(ev);
                    }
                    else
                    {
                        realViolations.Add(ev);
                    }
                    break;
            }
        }

        if (sentinelEvents is not null)
        {
            if (appSpawnedEvents.Count > 0 && realViolations.Count == 0)
            {
                appSpawnedEvents.AddRange(sentinelEvents);
            }
            else
            {
                realViolations.AddRange(sentinelEvents);
            }
        }

        return new GuardClassification(realViolations, appSpawnedEvents, suspects);
    }

    internal static bool IsAppSpawnedWindowEvent(
        GuardEventRecord ev,
        WindowIdentity target,
        IReadOnlySet<long> preExistingProcessHwnds,
        Func<long, long> getRootWindowHwnd,
        Func<int, long, int, bool> isSameOrDescendantProcess)
    {
        if (ev.Pid <= 0 || ev.Hwnd == 0)
        {
            return false;
        }

        bool belongsToTargetProcess =
            ev.Pid == target.Pid ||
            (target.ContentPid > 0 && ev.Pid == target.ContentPid) ||
            isSameOrDescendantProcess(target.Pid, target.ProcessStartTimeUtcTicks, ev.Pid);

        if (!belongsToTargetProcess)
        {
            return false;
        }

        long rootHwnd = getRootWindowHwnd(ev.Hwnd);
        if (rootHwnd == 0)
        {
            return false;
        }

        return rootHwnd != target.Hwnd &&
               (target.ContentHwnd == 0 || rootHwnd != target.ContentHwnd) &&
               !preExistingProcessHwnds.Contains(rootHwnd);
    }

    internal static List<GuardEventRecord> TagAppSpawnedEvents(IReadOnlyList<GuardEventRecord> events)
    {
        if (events.Count == 0)
        {
            return [];
        }

        var tagged = new List<GuardEventRecord>(events.Count);
        foreach (GuardEventRecord ev in events)
        {
            string baseDetail = ev.Detail ?? string.Empty;
            string detail = baseDetail.Contains("app_spawned_window=true", StringComparison.OrdinalIgnoreCase)
                ? baseDetail
                : (string.IsNullOrEmpty(baseDetail) ? "app_spawned_window=true" : $"{baseDetail};app_spawned_window=true");
            tagged.Add(ev with { Detail = detail });
        }

        return tagged;
    }

    internal static bool HasNewProcessTopLevelHwnd(int pid, int contentPid, IReadOnlySet<long> preExistingHwnds)
    {
        HashSet<long> current = WindowIdentityResolver.EnumerateProcessTopLevelHwnds(pid, contentPid);
        foreach (long hwnd in current)
        {
            if (!preExistingHwnds.Contains(hwnd))
            {
                return true;
            }
        }

        return false;
    }

    internal static GuardVerdict MergeWorstGuard(GuardVerdict current, GuardVerdict incoming) => (current, incoming) switch
    {
        (GuardVerdict.Violated, _) or (_, GuardVerdict.Violated) => GuardVerdict.Violated,
        (GuardVerdict.Unobserved, _) or (_, GuardVerdict.Unobserved) => GuardVerdict.Unobserved,
        (GuardVerdict.Suspect, _) or (_, GuardVerdict.Suspect) => GuardVerdict.Suspect,
        _ => GuardVerdict.Clean
    };

    internal static GuardEventRecord[] CombineSortedEvents(
        IReadOnlyList<GuardEventRecord> violations,
        IReadOnlyList<GuardEventRecord> suspects)
    {
        if (violations.Count == 0 && suspects.Count == 0)
        {
            return [];
        }

        var combined = new List<GuardEventRecord>(violations.Count + suspects.Count);
        combined.AddRange(violations);
        combined.AddRange(suspects);
        combined.Sort(static (a, b) => a.Sequence.CompareTo(b.Sequence));
        return combined.ToArray();
    }

    internal static bool IsSuspectMarker(GuardEventRecord ev) =>
        !string.IsNullOrEmpty(ev.Detail) &&
        ev.Detail.Contains("severity=suspect;", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSuspectEvent(GuardEventRecord ev)
    {
        if (ev.Kind == GuardEventKind.CursorShapeChanged)
        {
            return true;
        }

        return IsSuspectMarker(ev);
    }

    internal static bool HasAdjacentHardwareInput(IReadOnlyList<GuardEventRecord> events, GuardEventRecord cursorEvent)
    {
        foreach (GuardEventRecord other in events)
        {
            if (other.Kind == GuardEventKind.HardwareInputDetected &&
                Math.Abs(other.MonotonicMicroseconds - cursorEvent.MonotonicMicroseconds) <= 50_000)
            {
                return true;
            }
        }

        return false;
    }

    internal static string FormatGuardSummary(IReadOnlyList<GuardEventRecord> events)
    {
        return string.Join(", ", events.Take(3).Select(e =>
            $"{e.Kind}(pid={e.Pid},{e.Detail})"));
    }
}
