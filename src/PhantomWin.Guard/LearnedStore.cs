using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Guard;

/// <summary>
/// 持久化存储已学习的非安全组合（默认位于 %LOCALAPPDATA%\PhantomWin\learned.json）。
/// 支持损坏兜底恢复、跨进程互斥体合并写入、临时文件原子替换以及版本隔离。
/// </summary>
public sealed class LearnedStore
{
    public const string LearnedPathEnvVar = "PHANTOMWIN_LEARNED_PATH";
    public const string LearnedSourceName = "learned";
    private const string SchemaVersion = "1.0";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _filePath;
    private readonly string _mutexName;
    private readonly TimeProvider _timeProvider;
    private readonly int _mutexTimeoutMs;
    private readonly Lock _sync = new();
    private readonly List<AdmissionEntry> _entries = [];
    private DateTime _loadedLastWriteUtc = DateTime.MinValue;
    private long _loadedLength = -1;
    private string? _loadedContentHash;

    public LearnedStore(string? filePath = null, TimeProvider? timeProvider = null, int mutexTimeoutMs = 5000)
    {
        _filePath = string.IsNullOrWhiteSpace(filePath)
            ? GetDefaultFilePath()
            : Path.GetFullPath(filePath);
        _mutexName = BuildCrossProcessMutexName(_filePath);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _mutexTimeoutMs = mutexTimeoutMs > 0 ? mutexTimeoutMs : 5000;
        LoadFromDiskLocked(mergeExisting: false);
    }

    public string FilePath => _filePath;

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _entries.Count;
            }
        }
    }

    public static string GetDefaultFilePath()
    {
        string? envPath = Environment.GetEnvironmentVariable(LearnedPathEnvVar);
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            return Path.GetFullPath(envPath.Trim());
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PhantomWin",
            "learned.json");
    }

    public void Record(AdmissionKey key, string reason)
    {
        ArgumentNullException.ThrowIfNull(key);
        AdmissionKey normalizedKey = NormalizeKey(key);
        string? notes = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        DateTimeOffset now = _timeProvider.GetUtcNow();

        var entry = new AdmissionEntry(
            Key: normalizedKey,
            State: AdmissionState.Rejected,
            Source: LearnedSourceName,
            UpdatedAtUtc: now,
            Notes: notes);

        WithCrossProcessMutex(() =>
        {
            lock (_sync)
            {
                RefreshIfFileChangedLocked(mergeExisting: true);
                UpsertLocked(entry);
                SaveToDiskLocked();
            }
        });
    }

    public bool TryMatch(AdmissionKey query, out AdmissionEntry? matchedEntry)
    {
        ArgumentNullException.ThrowIfNull(query);
        AdmissionKey normalizedQuery = NormalizeKey(query);

        lock (_sync)
        {
            RefreshIfFileChangedLocked(mergeExisting: true);
            matchedEntry = FindBestMatchLocked(normalizedQuery);
            return matchedEntry is not null;
        }
    }

    public bool IsLearnedUnsafe(AdmissionKey query) => TryMatch(query, out _);

    public IReadOnlyList<AdmissionEntry> GetAll()
    {
        lock (_sync)
        {
            RefreshIfFileChangedLocked(mergeExisting: true);
            return _entries.ToArray();
        }
    }

    public IReadOnlyList<AdmissionEntry> GetMatchingForWindow(
        WindowFramework framework,
        string? exeName,
        string? exeVersion)
    {
        string? normalizedExe = NormalizeOptional(exeName);
        string? normalizedVer = NormalizeOptional(exeVersion);

        lock (_sync)
        {
            RefreshIfFileChangedLocked(mergeExisting: true);
            var matched = new List<AdmissionEntry>();
            foreach (AdmissionEntry entry in _entries)
            {
                if (entry.Key.Framework == framework &&
                    MatchesScope(entry.Key, normalizedExe, normalizedVer))
                {
                    matched.Add(entry);
                }
            }

            return matched;
        }
    }

    public bool Remove(AdmissionKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        AdmissionKey normalizedKey = NormalizeKey(key);

        bool removed = false;
        WithCrossProcessMutex(() =>
        {
            lock (_sync)
            {
                RefreshIfFileChangedLocked(mergeExisting: false);
                int index = FindExactIndexLocked(normalizedKey);
                if (index < 0)
                {
                    return;
                }

                _entries.RemoveAt(index);
                SaveToDiskLocked();
                removed = true;
            }
        });

        return removed;
    }

    public void Clear()
    {
        WithCrossProcessMutex(() =>
        {
            lock (_sync)
            {
                if (_entries.Count == 0 && !File.Exists(_filePath))
                {
                    return;
                }

                _entries.Clear();
                SaveToDiskLocked();
            }
        });
    }

    internal static AdmissionKey NormalizeKey(AdmissionKey key) => new(
        Framework: key.Framework,
        ControlType: key.ControlType?.Trim() ?? string.Empty,
        Action: key.Action,
        WindowState: key.WindowState,
        ExeName: NormalizeOptional(key.ExeName),
        ExeVersion: NormalizeOptional(key.ExeVersion),
        ControlSignature: NormalizeOptional(key.ControlSignature));

    internal static bool MatchesScope(AdmissionKey entryKey, string? queryExeName, string? queryExeVersion)
    {
        string? entryExe = NormalizeOptional(entryKey.ExeName);
        string? entryVer = NormalizeOptional(entryKey.ExeVersion);

        if (entryExe is not null)
        {
            if (queryExeName is null ||
                !string.Equals(entryExe, queryExeName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // 若记录携带了特定 ExeVersion，则仅当查询传入相同版本时才匹配；升级到新版本或未知版本均不误伤。
        if (entryVer is not null)
        {
            if (queryExeVersion is null ||
                !string.Equals(entryVer, queryExeVersion, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool MatchesLookupScope(
        AdmissionKey entryKey,
        string? queryExeName,
        string? queryExeVersion,
        string? queryControlSignature)
    {
        if (!MatchesScope(entryKey, queryExeName, queryExeVersion))
        {
            return false;
        }

        string? entrySig = NormalizeOptional(entryKey.ControlSignature);
        if (entrySig is not null)
        {
            string? normalizedQuerySig = NormalizeOptional(queryControlSignature);
            if (normalizedQuerySig is null ||
                !string.Equals(entrySig, normalizedQuerySig, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    internal static int GetScopeSpecificity(AdmissionKey key)
    {
        int score = 0;
        if (NormalizeOptional(key.ExeName) is not null)
        {
            score += 1;
        }

        if (NormalizeOptional(key.ExeVersion) is not null)
        {
            score += 2;
        }

        if (NormalizeOptional(key.ControlSignature) is not null)
        {
            score += 4;
        }

        return score;
    }

    internal static bool SameBaseTuple(AdmissionKey a, AdmissionKey b) =>
        a.Framework == b.Framework &&
        string.Equals(a.ControlType, b.ControlType, StringComparison.OrdinalIgnoreCase) &&
        a.Action == b.Action &&
        a.WindowState == b.WindowState;

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private int FindExactIndexLocked(AdmissionKey normalizedKey)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            AdmissionKey candidate = _entries[i].Key;
            if (SameBaseTuple(candidate, normalizedKey) &&
                string.Equals(candidate.ExeName, normalizedKey.ExeName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidate.ExeVersion, normalizedKey.ExeVersion, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(candidate.ControlSignature, normalizedKey.ControlSignature, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private AdmissionEntry? FindBestMatchLocked(AdmissionKey query)
    {
        AdmissionEntry? best = null;
        int bestScore = -1;

        foreach (AdmissionEntry entry in _entries)
        {
            if (!SameBaseTuple(entry.Key, query))
            {
                continue;
            }

            if (!MatchesLookupScope(entry.Key, query.ExeName, query.ExeVersion, query.ControlSignature))
            {
                continue;
            }

            int score = GetScopeSpecificity(entry.Key);
            if (score > bestScore ||
                (score == bestScore && best is not null && entry.UpdatedAtUtc > best.UpdatedAtUtc))
            {
                best = entry;
                bestScore = score;
            }
        }

        return best;
    }

    private void RefreshIfFileChangedLocked(bool mergeExisting)
    {
        var fi = new FileInfo(_filePath);
        if (!fi.Exists)
        {
            return;
        }

        if (fi.LastWriteTimeUtc == _loadedLastWriteUtc && fi.Length == _loadedLength)
        {
            if (fi.Length <= 256 * 1024 && TryComputeFileHash(_filePath, out string? currentHash) &&
                string.Equals(currentHash, _loadedContentHash, StringComparison.Ordinal))
            {
                return;
            }

            if (fi.Length > 256 * 1024)
            {
                return;
            }
        }

        LoadFromDiskLocked(mergeExisting);
    }

    private void LoadFromDiskLocked(bool mergeExisting)
    {
        if (!File.Exists(_filePath))
        {
            _loadedLastWriteUtc = DateTime.MinValue;
            _loadedLength = -1;
            _loadedContentHash = null;
            return;
        }

        try
        {
            var fi = new FileInfo(_filePath);
            byte[] bytes = File.ReadAllBytes(_filePath);
            string json = Encoding.UTF8.GetString(bytes);
            _loadedLastWriteUtc = fi.LastWriteTimeUtc;
            _loadedLength = bytes.LongLength;
            _loadedContentHash = bytes.Length <= 256 * 1024
                ? Convert.ToHexStringLower(SHA256.HashData(bytes))
                : null;

            if (string.IsNullOrWhiteSpace(json))
            {
                if (!mergeExisting)
                {
                    _entries.Clear();
                }

                return;
            }

            LearnedStoreDocument? doc = JsonSerializer.Deserialize<LearnedStoreDocument>(json, JsonOptions);
            if (doc?.Entries is null)
            {
                return;
            }

            if (!mergeExisting)
            {
                _entries.Clear();
            }

            foreach (AdmissionEntry raw in doc.Entries)
            {
                if (raw?.Key is null)
                {
                    continue;
                }

                AdmissionEntry normalized = new(
                    Key: NormalizeKey(raw.Key),
                    State: AdmissionState.Rejected,
                    Source: LearnedSourceName,
                    UpdatedAtUtc: raw.UpdatedAtUtc,
                    Notes: raw.Notes);

                UpsertLocked(normalized);
            }
        }
        catch (Exception ex)
        {
            // 持久化学习库损坏或暂时不可读时不阻断 Host 启动，仅向 stderr 告警。
            _ = Console.Error.WriteLineAsync($"[LearnedStore] 忽略读取失败 '{_filePath}': {ex.Message}");
        }
    }

    private void UpsertLocked(AdmissionEntry entry)
    {
        int idx = FindExactIndexLocked(entry.Key);
        if (idx >= 0)
        {
            if (entry.UpdatedAtUtc >= _entries[idx].UpdatedAtUtc)
            {
                _entries[idx] = entry;
            }
        }
        else
        {
            _entries.Add(entry);
        }
    }

    private void SaveToDiskLocked()
    {
        string? directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var doc = new LearnedStoreDocument(SchemaVersion, _entries.ToArray());
        string json = JsonSerializer.Serialize(doc, JsonOptions);
        string tempPath = Path.Combine(
            directory ?? Path.GetTempPath(),
            $"{Path.GetFileName(_filePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            byte[] utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(json);
            File.WriteAllBytes(tempPath, utf8);
            File.Move(tempPath, _filePath, overwrite: true);
            var fi = new FileInfo(_filePath);
            if (fi.Exists)
            {
                _loadedLastWriteUtc = fi.LastWriteTimeUtc;
                _loadedLength = fi.Length;
                _loadedContentHash = utf8.Length <= 256 * 1024
                    ? Convert.ToHexStringLower(SHA256.HashData(utf8))
                    : null;
            }
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                }
            }
        }
    }

    private static bool TryComputeFileHash(string path, out string? hexHash)
    {
        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            hexHash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            return true;
        }
        catch
        {
            hexHash = null;
            return false;
        }
    }

    private void WithCrossProcessMutex(Action action)
    {
        using var mutex = new Mutex(initiallyOwned: false, name: _mutexName);
        bool acquired = false;
        try
        {
            try
            {
                acquired = mutex.WaitOne(_mutexTimeoutMs);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                _ = Console.Error.WriteLineAsync($"[LearnedStore] 获取跨进程互斥锁超时 ({_mutexTimeoutMs}ms)，跳过本次写盘以避免覆盖他人更新: '{_filePath}'");
                return;
            }

            action();
        }
        finally
        {
            if (acquired)
            {
                try
                {
                    mutex.ReleaseMutex();
                }
                catch
                {
                }
            }
        }
    }

    private static string BuildCrossProcessMutexName(string filePath)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(filePath.ToUpperInvariant()));
        return $"Local\\PhantomWin_Learned_{Convert.ToHexStringLower(hash.AsSpan(0, 16))}";
    }

    private sealed record LearnedStoreDocument(
        string SchemaVersion,
        IReadOnlyList<AdmissionEntry> Entries);
}
