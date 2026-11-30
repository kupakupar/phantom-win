using System.Collections.Concurrent;
using System.Diagnostics;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;

namespace PhantomWin.Probe.Witness;

internal sealed class ProcessNameResolver
{
    private const int MaxCacheEntries = 512;
    private static readonly long CacheTtlTicks = Stopwatch.Frequency; // 1 second TTL against PID reuse
    private readonly ConcurrentDictionary<int, (string? Name, long CachedAtTicks)> _cache = new();

    public string? Resolve(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }

        long now = Stopwatch.GetTimestamp();
        if (_cache.TryGetValue(pid, out var cached) && (now - cached.CachedAtTicks) < CacheTtlTicks)
        {
            return cached.Name;
        }

        string? name = QueryProcessName(pid);

        if (_cache.Count >= MaxCacheEntries)
        {
            _cache.Clear();
        }

        _cache[pid] = (name, now);
        return name;
    }

    private static unsafe string? QueryProcessName(int pid)
    {
        HANDLE handle = PInvoke.OpenProcess(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            (uint)pid);

        if (!handle.IsNull)
        {
            try
            {
                Span<char> stackBuffer = stackalloc char[512];
                uint len = (uint)stackBuffer.Length;
                fixed (char* ptr = stackBuffer)
                {
                    if (PInvoke.QueryFullProcessImageName(handle, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, new PWSTR(ptr), &len))
                    {
                        return Path.GetFileNameWithoutExtension(stackBuffer[..(int)len]).ToString();
                    }
                }

                char[] largeBuffer = new char[2048];
                len = (uint)largeBuffer.Length;
                fixed (char* ptr = largeBuffer)
                {
                    if (PInvoke.QueryFullProcessImageName(handle, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, new PWSTR(ptr), &len))
                    {
                        return Path.GetFileNameWithoutExtension(largeBuffer.AsSpan(0, (int)len)).ToString();
                    }
                }
            }
            finally
            {
                PInvoke.CloseHandle(handle);
            }
        }

        // Fallback for protected processes (e.g. System / PPL) where OpenProcess is denied.
        try
        {
            using Process process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch
        {
            return null;
        }
    }
}
