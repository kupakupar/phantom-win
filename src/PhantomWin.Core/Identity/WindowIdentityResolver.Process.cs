using System.Diagnostics;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Identity;
using Windows.Win32;
using Windows.Win32.Security;
using Windows.Win32.System.Diagnostics.ToolHelp;
using Windows.Win32.System.Threading;

namespace PhantomWin.Core.Identity;

public static unsafe partial class WindowIdentityResolver
{
    private static readonly Lock ParentMapSync = new();
    private static Dictionary<int, int>? _cachedParentByPid;
    private static long _cachedParentSnapshotTimestamp;
    private static long _cachedParentSnapshotUtcTicks;

    public static IntegrityLevel GetIntegrityLevel(int pid) =>
        GetIntegrityLevel(pid, knownStartTicks: 0);

    internal static IntegrityLevel GetIntegrityLevel(int pid, long knownStartTicks)
    {
        if (pid <= 0)
        {
            return IntegrityLevel.Unknown;
        }

        long startTicks = knownStartTicks > 0 ? knownStartTicks : GetProcessStartTimeUtcTicks(pid);
        if (startTicks > 0 && ProcessMetadataCache.TryGetIntegrityLevel(pid, startTicks, out IntegrityLevel cachedIntegrity))
        {
            return cachedIntegrity;
        }

        using var hProcess = PInvoke.OpenProcess_SafeHandle(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            (uint)pid);
        if (hProcess.IsInvalid)
        {
            return IntegrityLevel.Unknown;
        }

        if (!PInvoke.OpenProcessToken(hProcess, TOKEN_ACCESS_MASK.TOKEN_QUERY, out var hToken))
        {
            return IntegrityLevel.Unknown;
        }

        using (hToken)
        {
            PInvoke.GetTokenInformation(hToken, TOKEN_INFORMATION_CLASS.TokenIntegrityLevel, null, 0, out uint needed);
            if (needed == 0 || needed > 4096)
            {
                return IntegrityLevel.Unknown;
            }

            byte[] buffer = new byte[needed];
            fixed (byte* pBuffer = buffer)
            {
                if (!PInvoke.GetTokenInformation(
                        hToken,
                        TOKEN_INFORMATION_CLASS.TokenIntegrityLevel,
                        pBuffer,
                        needed,
                        out _))
                {
                    return IntegrityLevel.Unknown;
                }

                var label = (TOKEN_MANDATORY_LABEL*)pBuffer;
                byte* subAuthorityCountPtr = PInvoke.GetSidSubAuthorityCount(label->Label.Sid);
                if (subAuthorityCountPtr == null || *subAuthorityCountPtr == 0)
                {
                    return IntegrityLevel.Unknown;
                }

                uint* ridPtr = PInvoke.GetSidSubAuthority(label->Label.Sid, (uint)(*subAuthorityCountPtr - 1));
                IntegrityLevel resolved = ridPtr == null ? IntegrityLevel.Unknown : MapIntegrityRid(*ridPtr);
                if (startTicks > 0 && resolved != IntegrityLevel.Unknown)
                {
                    ProcessMetadataCache.StoreIntegrityLevel(pid, startTicks, resolved);
                }

                return resolved;
            }
        }
    }

    internal static IntegrityLevel MapIntegrityRid(uint rid) => rid switch
    {
        < 0x1000 => IntegrityLevel.Untrusted,
        < 0x2000 => IntegrityLevel.Low,
        < 0x2100 => IntegrityLevel.Medium,
        < 0x3000 => IntegrityLevel.MediumPlus,
        < 0x4000 => IntegrityLevel.High,
        < 0x5000 => IntegrityLevel.System,
        _ => IntegrityLevel.Protected
    };

    public static string? GetProcessImagePath(int pid) =>
        GetProcessImagePath(pid, knownStartTicks: 0);

    internal static string? GetProcessImagePath(int pid, long knownStartTicks)
    {
        if (pid <= 0)
        {
            return null;
        }

        long startTicks = knownStartTicks > 0 ? knownStartTicks : GetProcessStartTimeUtcTicks(pid);
        if (startTicks > 0 && ProcessMetadataCache.TryGetExePath(pid, startTicks, out string? cachedPath))
        {
            return cachedPath;
        }

        using var hProcess = PInvoke.OpenProcess_SafeHandle(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            (uint)pid);
        if (hProcess.IsInvalid)
        {
            return null;
        }

        Span<char> buffer = stackalloc char[1024];
        uint size = (uint)buffer.Length;
        string? resolved = PInvoke.QueryFullProcessImageName(hProcess, 0, buffer, ref size) && size > 0
            ? new string(buffer[..(int)size])
            : null;

        if (startTicks > 0 && !string.IsNullOrEmpty(resolved))
        {
            ProcessMetadataCache.StoreExePath(pid, startTicks, resolved);
        }

        return resolved;
    }

    public static long GetProcessStartTimeUtcTicks(int pid)
    {
        using var hProcess = PInvoke.OpenProcess_SafeHandle(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            (uint)pid);
        if (hProcess.IsInvalid)
        {
            return 0;
        }

        if (!PInvoke.GetProcessTimes(
                hProcess,
                out var creationTime,
                out _,
                out _,
                out _))
        {
            return 0;
        }

        long fileTime = ((long)(uint)creationTime.dwHighDateTime << 32) | (uint)creationTime.dwLowDateTime;
        return fileTime > 0 ? DateTime.FromFileTimeUtc(fileTime).Ticks : 0;
    }

    /// <summary>
    /// 只读枚举属于指定主进程（或可选 UWP 内容子进程）的所有有效顶层窗口 HWND 集合。
    /// </summary>
    public static HashSet<long> EnumerateProcessTopLevelHwnds(int pid, int contentPid = 0)
    {
        var hwnds = new HashSet<long>();
        if (pid <= 0 && contentPid <= 0)
        {
            return hwnds;
        }

        PInvoke.EnumWindows((h, _) =>
        {
            long rawHwnd = (long)(nint)h;
            if (!IsWindowValid(rawHwnd))
            {
                return true;
            }

            int wndPid = GetWindowProcessId(rawHwnd);
            if (wndPid > 0 && (wndPid == pid || (contentPid > 0 && wndPid == contentPid)))
            {
                hwnds.Add(rawHwnd);
            }

            return true;
        }, 0);

        return hwnds;
    }

    public static bool IsSameOrDescendantProcess(int ancestorPid, long ancestorStartTimeUtcTicks, int candidatePid)
    {
        if (ancestorPid <= 0 || candidatePid <= 0 || ancestorStartTimeUtcTicks <= 0)
        {
            return false;
        }

        if (candidatePid == ancestorPid)
        {
            long sameStartTicks = GetProcessStartTimeUtcTicks(candidatePid);
            return sameStartTicks > 0 && sameStartTicks == ancestorStartTimeUtcTicks;
        }

        long candidateStartTicks = GetProcessStartTimeUtcTicks(candidatePid);
        if (candidateStartTicks <= 0 || candidateStartTicks < ancestorStartTimeUtcTicks)
        {
            return false;
        }

        Dictionary<int, int>? parentByPid = GetOrRefreshParentByPid(candidatePid, candidateStartTicks);
        if (parentByPid is null)
        {
            return false;
        }

        int current = candidatePid;
        long childStartTicks = candidateStartTicks;
        var visited = new HashSet<int> { current };
        for (int depth = 0; depth < 16; depth++)
        {
            if (!parentByPid.TryGetValue(current, out int parentPid) || parentPid <= 0)
            {
                return false;
            }

            long parentStartTicks = GetProcessStartTimeUtcTicks(parentPid);
            if (parentStartTicks <= 0 || parentStartTicks > childStartTicks)
            {
                return false;
            }

            if (parentPid == ancestorPid)
            {
                return parentStartTicks == ancestorStartTimeUtcTicks;
            }

            if (!visited.Add(parentPid))
            {
                return false;
            }

            current = parentPid;
            childStartTicks = parentStartTicks;
        }

        return false;
    }

    private static Dictionary<int, int>? GetOrRefreshParentByPid(int candidatePid, long candidateStartTicks)
    {
        long nowTimestamp = Stopwatch.GetTimestamp();
        long maxAgeTicks = Stopwatch.Frequency / 40; // 25ms TTL：在高频 WinEvent 回调下复用快照，同时按候选进程启动时间拦截 PID 复用
        lock (ParentMapSync)
        {
            if (_cachedParentByPid is not null &&
                (nowTimestamp - _cachedParentSnapshotTimestamp) <= maxAgeTicks &&
                _cachedParentSnapshotUtcTicks >= candidateStartTicks &&
                _cachedParentByPid.ContainsKey(candidatePid))
            {
                return _cachedParentByPid;
            }
        }

        long capturedUtcTicks = DateTime.UtcNow.Ticks;
        var fresh = new Dictionary<int, int>();
        using var snapshot = PInvoke.CreateToolhelp32Snapshot_SafeHandle(
            CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPPROCESS,
            0);
        if (snapshot.IsInvalid)
        {
            return null;
        }

        var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
        if (PInvoke.Process32FirstW(snapshot, ref entry))
        {
            do
            {
                int pid = checked((int)entry.th32ProcessID);
                int parentPid = checked((int)entry.th32ParentProcessID);
                fresh[pid] = parentPid;
            }
            while (PInvoke.Process32NextW(snapshot, ref entry));
        }

        lock (ParentMapSync)
        {
            _cachedParentByPid = fresh;
            _cachedParentSnapshotTimestamp = Stopwatch.GetTimestamp();
            _cachedParentSnapshotUtcTicks = capturedUtcTicks;
            return fresh;
        }
    }
}
