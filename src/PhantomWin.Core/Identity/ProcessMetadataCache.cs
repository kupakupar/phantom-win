using System.Collections.Concurrent;
using System.Collections.Frozen;
using PhantomWin.Contracts.Identity;

namespace PhantomWin.Core.Identity;

/// <summary>
/// 基于 (Pid, ProcessStartTimeUtcTicks) 唯一键的进程静态元数据有界缓存（上限 512 项），
/// 避免反复触发跨进程 Toolhelp32 模块枚举、完整性查询与磁盘 PE 版本读取。
/// </summary>
public static class ProcessMetadataCache
{
    public const int MaxEntries = 512;

    private static readonly ConcurrentDictionary<(int Pid, long StartTicks), CachedProcessMetadata> Entries = new();
    private static readonly ConcurrentDictionary<string, bool> ElectronDirCache = new(StringComparer.OrdinalIgnoreCase);

    public static int Count => Entries.Count;

    public static void Clear()
    {
        Entries.Clear();
        ElectronDirCache.Clear();
    }

    public static bool TryGetElectronDir(string dir, out bool isElectron)
    {
        if (!string.IsNullOrEmpty(dir) && ElectronDirCache.TryGetValue(dir, out isElectron))
        {
            return true;
        }

        isElectron = false;
        return false;
    }

    public static void StoreElectronDir(string dir, bool isElectron)
    {
        if (string.IsNullOrEmpty(dir))
        {
            return;
        }

        if (ElectronDirCache.Count >= MaxEntries)
        {
            ElectronDirCache.Clear();
        }

        ElectronDirCache[dir] = isElectron;
    }

    public static bool TryGetExePath(int pid, long startTicks, out string? exePath)
    {
        if (pid > 0 && startTicks > 0 && Entries.TryGetValue((pid, startTicks), out CachedProcessMetadata? entry))
        {
            string? cached = entry.GetExePath();
            if (!string.IsNullOrEmpty(cached))
            {
                exePath = cached;
                return true;
            }
        }

        exePath = null;
        return false;
    }

    public static void StoreExePath(int pid, long startTicks, string? exePath)
    {
        if (pid <= 0 || startTicks <= 0 || string.IsNullOrEmpty(exePath))
        {
            return;
        }

        CachedProcessMetadata entry = GetOrAddEntry(pid, startTicks);
        entry.SetExePath(exePath);
    }

    public static bool TryGetExeVersion(int pid, long startTicks, string? exePath, out string? exeVersion)
    {
        if (pid > 0 &&
            startTicks > 0 &&
            !string.IsNullOrEmpty(exePath) &&
            Entries.TryGetValue((pid, startTicks), out CachedProcessMetadata? entry) &&
            entry.TryGetExeVersion(exePath, includeMissing: false, out exeVersion))
        {
            return true;
        }

        exeVersion = null;
        return false;
    }

    internal static bool TryGetExeVersionOrMissing(int pid, long startTicks, string? exePath, out string? exeVersion)
    {
        if (pid > 0 &&
            startTicks > 0 &&
            !string.IsNullOrEmpty(exePath) &&
            Entries.TryGetValue((pid, startTicks), out CachedProcessMetadata? entry) &&
            entry.TryGetExeVersion(exePath, includeMissing: true, out exeVersion))
        {
            return true;
        }

        exeVersion = null;
        return false;
    }

    public static void StoreExeVersion(int pid, long startTicks, string? exePath, string? exeVersion)
    {
        if (pid <= 0 ||
            startTicks <= 0 ||
            string.IsNullOrEmpty(exePath) ||
            string.IsNullOrWhiteSpace(exeVersion))
        {
            return;
        }

        CachedProcessMetadata entry = GetOrAddEntry(pid, startTicks);
        entry.SetExeVersion(exePath, exeVersion);
    }

    internal static void StoreExeVersionMissing(int pid, long startTicks, string? exePath)
    {
        if (pid <= 0 || startTicks <= 0 || string.IsNullOrEmpty(exePath))
        {
            return;
        }

        CachedProcessMetadata entry = GetOrAddEntry(pid, startTicks);
        entry.SetExeVersion(exePath, version: null);
    }

    public static bool TryGetIntegrityLevel(int pid, long startTicks, out IntegrityLevel integrity)
    {
        if (pid > 0 &&
            startTicks > 0 &&
            Entries.TryGetValue((pid, startTicks), out CachedProcessMetadata? entry))
        {
            IntegrityLevel cached = entry.GetIntegrityLevel();
            if (cached != IntegrityLevel.Unknown)
            {
                integrity = cached;
                return true;
            }
        }

        integrity = IntegrityLevel.Unknown;
        return false;
    }

    public static void StoreIntegrityLevel(int pid, long startTicks, IntegrityLevel integrity)
    {
        if (pid <= 0 || startTicks <= 0 || integrity == IntegrityLevel.Unknown)
        {
            return;
        }

        CachedProcessMetadata entry = GetOrAddEntry(pid, startTicks);
        entry.SetIntegrityLevel(integrity);
    }

    public static bool TryGetModules(int pid, long startTicks, out IReadOnlySet<string> modules)
    {
        if (TryGetModulesResult(pid, startTicks, out modules, out bool enumerated) && enumerated)
        {
            return true;
        }

        modules = FrozenSet<string>.Empty;
        return false;
    }

    /// <summary>
    /// 同时命中正向模块集合与负向无权枚举（如提权/受保护进程 ERROR_ACCESS_DENIED）缓存，避免热枚举反复触发 Toolhelp32 失败重试。
    /// </summary>
    internal static bool TryGetModulesResult(int pid, long startTicks, out IReadOnlySet<string> modules, out bool enumerated)
    {
        if (pid > 0 &&
            startTicks > 0 &&
            Entries.TryGetValue((pid, startTicks), out CachedProcessMetadata? entry) &&
            entry.TryGetModulesResult(out modules, out enumerated))
        {
            return true;
        }

        modules = FrozenSet<string>.Empty;
        enumerated = false;
        return false;
    }

    public static void StoreModules(int pid, long startTicks, IReadOnlyCollection<string> modules, bool modulesEnumerated)
    {
        if (pid <= 0 || startTicks <= 0)
        {
            return;
        }

        if (!modulesEnumerated)
        {
            CachedProcessMetadata failedEntry = GetOrAddEntry(pid, startTicks);
            failedEntry.SetModulesFailure();
            return;
        }

        if (modules is null || modules.Count == 0)
        {
            return;
        }

        CachedProcessMetadata entry = GetOrAddEntry(pid, startTicks);
        entry.SetModules(modules.ToFrozenSet(StringComparer.OrdinalIgnoreCase));
    }

    private static CachedProcessMetadata GetOrAddEntry(int pid, long startTicks)
    {
        var key = (pid, startTicks);
        if (Entries.TryGetValue(key, out CachedProcessMetadata? existing))
        {
            return existing;
        }

        if (Entries.Count >= MaxEntries)
        {
            Entries.Clear();
        }

        return Entries.GetOrAdd(key, static _ => new CachedProcessMetadata());
    }

    private sealed class CachedProcessMetadata
    {
        private readonly Lock _sync = new();
        private string? _exePath;
        private string? _exeVersionPath;
        private string? _exeVersion;
        private bool _exeVersionResolved;
        private IntegrityLevel _integrity = IntegrityLevel.Unknown;
        private IReadOnlySet<string>? _modules;
        private bool _modulesLookupFailed;

        public string? GetExePath()
        {
            lock (_sync)
            {
                return _exePath;
            }
        }

        public void SetExePath(string exePath)
        {
            lock (_sync)
            {
                _exePath = exePath;
            }
        }

        public bool TryGetExeVersion(string exePath, bool includeMissing, out string? version)
        {
            lock (_sync)
            {
                if (_exeVersionResolved &&
                    string.Equals(_exeVersionPath, exePath, StringComparison.OrdinalIgnoreCase) &&
                    (includeMissing || !string.IsNullOrWhiteSpace(_exeVersion)))
                {
                    version = _exeVersion;
                    return true;
                }

                version = null;
                return false;
            }
        }

        public void SetExeVersion(string exePath, string? version)
        {
            lock (_sync)
            {
                _exeVersionPath = exePath;
                _exeVersion = version;
                _exeVersionResolved = true;
            }
        }

        public IntegrityLevel GetIntegrityLevel()
        {
            lock (_sync)
            {
                return _integrity;
            }
        }

        public void SetIntegrityLevel(IntegrityLevel integrity)
        {
            lock (_sync)
            {
                _integrity = integrity;
            }
        }

        public bool TryGetModulesResult(out IReadOnlySet<string> modules, out bool enumerated)
        {
            lock (_sync)
            {
                if (_modules is not null)
                {
                    modules = _modules;
                    enumerated = true;
                    return true;
                }

                if (_modulesLookupFailed)
                {
                    modules = FrozenSet<string>.Empty;
                    enumerated = false;
                    return true;
                }

                modules = FrozenSet<string>.Empty;
                enumerated = false;
                return false;
            }
        }

        public void SetModules(IReadOnlySet<string> modules)
        {
            lock (_sync)
            {
                _modules = modules;
                _modulesLookupFailed = false;
            }
        }

        public void SetModulesFailure()
        {
            lock (_sync)
            {
                if (_modules is null)
                {
                    _modulesLookupFailed = true;
                }
            }
        }
    }
}
