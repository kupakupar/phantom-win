using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Interfaces;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Guard;

/// <summary>
/// 能力准入表：合并静态探针基线（capabilities.json）与动态学习黑名单（LearnedStore）。
/// 判定优先级：LearnedStore 命中返回 AdmissionState.Rejected（且 GetWindowCapabilities 中标注 Source="learned"）；
/// 未命中时查询静态基线，缺失组合返回 AdmissionState.Unverified。
/// </summary>
public sealed class AdmissionTable : IAdmissionTable
{
    public const string CapabilitiesPathEnvVar = "PHANTOMWIN_CAPABILITIES_PATH";
    private const string StaticFallbackSource = "static";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly LearnedStore _learnedStore;
    private readonly IReadOnlyList<AdmissionEntry> _staticEntries;

    public AdmissionTable()
        : this(capabilitiesPath: null, learnedStore: null)
    {
    }

    public AdmissionTable(LearnedStore learnedStore)
        : this(capabilitiesPath: null, learnedStore: learnedStore)
    {
    }

    public AdmissionTable(string? capabilitiesPath, LearnedStore? learnedStore = null)
    {
        string resolvedPath = ResolveCapabilitiesPath(capabilitiesPath);
        _staticEntries = LoadStaticCapabilities(resolvedPath);
        _learnedStore = learnedStore ?? new LearnedStore();
        CapabilitiesFilePath = resolvedPath;
    }

    public string CapabilitiesFilePath { get; }

    public LearnedStore LearnedStore => _learnedStore;

    public AdmissionState Check(AdmissionKey key)
    {
        ArgumentNullException.ThrowIfNull(key);

        AdmissionKey normalizedQuery = LearnedStore.NormalizeKey(key);
        if (CheckCandidate(normalizedQuery, out AdmissionState directState))
        {
            return directState;
        }

        // M0 静态基线固化了 Occluded 与 Minimized；若窗口当前处于 Visible，其后台无副作用性严格优于 Occluded。
        if (normalizedQuery.WindowState == WindowVisualState.Visible)
        {
            AdmissionKey occludedFallback = normalizedQuery with { WindowState = WindowVisualState.Occluded };
            if (CheckCandidate(occludedFallback, out AdmissionState occludedState))
            {
                return occludedState;
            }
        }

        // M0 探测在 Expand 槽位同步验证了 Expand + Collapse；若静态基线未单列 Collapse 则回退检查 Expand。
        if (normalizedQuery.Action == ActionKind.Collapse)
        {
            AdmissionKey expandFallback = normalizedQuery with { Action = ActionKind.Expand };
            if (CheckCandidate(expandFallback, out AdmissionState expandState))
            {
                return expandState;
            }

            if (normalizedQuery.WindowState == WindowVisualState.Visible)
            {
                AdmissionKey expandOccludedFallback = normalizedQuery with
                {
                    Action = ActionKind.Expand,
                    WindowState = WindowVisualState.Occluded
                };
                if (CheckCandidate(expandOccludedFallback, out AdmissionState expandOccludedState))
                {
                    return expandOccludedState;
                }
            }
        }

        return AdmissionState.Unverified;
    }

    private bool CheckCandidate(AdmissionKey normalizedCandidate, out AdmissionState state)
    {
        if (_learnedStore.IsLearnedUnsafe(normalizedCandidate))
        {
            state = AdmissionState.Rejected;
            return true;
        }

        AdmissionEntry? bestStatic = FindBestStaticMatch(normalizedCandidate);
        if (bestStatic is not null)
        {
            state = bestStatic.State;
            return true;
        }

        state = AdmissionState.Unverified;
        return false;
    }

    public void RecordLearnedUnsafe(AdmissionKey key, string reason)
    {
        ArgumentNullException.ThrowIfNull(key);
        _learnedStore.Record(key, reason);
    }

    public IReadOnlyList<AdmissionEntry> GetWindowCapabilities(
        WindowFramework framework,
        string? exeName,
        string? exeVersion)
    {
        string? normalizedExe = string.IsNullOrWhiteSpace(exeName) ? null : exeName.Trim();
        string? normalizedVer = string.IsNullOrWhiteSpace(exeVersion) ? null : exeVersion.Trim();

        var merged = new Dictionary<CapabilitySlotKey, AdmissionEntry>();

        foreach (AdmissionEntry entry in _staticEntries)
        {
            if (entry.Key.Framework != framework ||
                !LearnedStore.MatchesScope(entry.Key, normalizedExe, normalizedVer))
            {
                continue;
            }

            var slot = new CapabilitySlotKey(
                entry.Key.Framework,
                entry.Key.ControlType,
                entry.Key.Action,
                entry.Key.WindowState,
                entry.Key.ControlSignature ?? string.Empty);
            if (!merged.TryGetValue(slot, out AdmissionEntry? existing) ||
                LearnedStore.GetScopeSpecificity(entry.Key) >= LearnedStore.GetScopeSpecificity(existing.Key))
            {
                merged[slot] = entry;
            }
        }

        IReadOnlyList<AdmissionEntry> learnedMatches = _learnedStore.GetMatchingForWindow(framework, normalizedExe, normalizedVer);
        foreach (AdmissionEntry learned in learnedMatches)
        {
            var slot = new CapabilitySlotKey(
                learned.Key.Framework,
                learned.Key.ControlType,
                learned.Key.Action,
                learned.Key.WindowState,
                learned.Key.ControlSignature ?? string.Empty);
            if (!merged.TryGetValue(slot, out AdmissionEntry? existing) ||
                !string.Equals(existing.Source, LearnedStore.LearnedSourceName, StringComparison.OrdinalIgnoreCase) ||
                LearnedStore.GetScopeSpecificity(learned.Key) >= LearnedStore.GetScopeSpecificity(existing.Key))
            {
                merged[slot] = learned;
            }
        }

        return merged.Values
            .OrderBy(e => e.Key.ControlType, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Key.Action)
            .ThenBy(e => e.Key.WindowState)
            .ThenBy(e => e.Key.ControlSignature ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static string ResolveCapabilitiesPath(string? explicitPath)
    {
        string? candidatePath = !string.IsNullOrWhiteSpace(explicitPath)
            ? explicitPath
            : Environment.GetEnvironmentVariable(CapabilitiesPathEnvVar);

        if (!string.IsNullOrWhiteSpace(candidatePath))
        {
            string fullExplicit = Path.GetFullPath(candidatePath.Trim());
            if (!File.Exists(fullExplicit))
            {
                throw new FileNotFoundException($"找不到指定的 capabilities.json 文件: {fullExplicit}", fullExplicit);
            }

            return fullExplicit;
        }

        string baseCandidate = Path.Combine(AppContext.BaseDirectory, "capabilities.json");
        if (File.Exists(baseCandidate))
        {
            return baseCandidate;
        }

        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            DirectoryInfo? dir = new(start);
            while (dir is not null)
            {
                string sourceCandidate = Path.Combine(dir.FullName, "src", "PhantomWin.Guard", "capabilities.json");
                if (File.Exists(sourceCandidate))
                {
                    return sourceCandidate;
                }

                dir = dir.Parent;
            }
        }

        throw new FileNotFoundException("无法定位 capabilities.json 文件。", baseCandidate);
    }

    private AdmissionEntry? FindBestStaticMatch(AdmissionKey normalizedQuery)
    {
        AdmissionEntry? best = null;
        int bestScore = -1;

        foreach (AdmissionEntry entry in _staticEntries)
        {
            if (!LearnedStore.SameBaseTuple(entry.Key, normalizedQuery))
            {
                continue;
            }

            if (!LearnedStore.MatchesLookupScope(entry.Key, normalizedQuery.ExeName, normalizedQuery.ExeVersion, normalizedQuery.ControlSignature))
            {
                continue;
            }

            int score = LearnedStore.GetScopeSpecificity(entry.Key);
            if (score > bestScore)
            {
                best = entry;
                bestScore = score;
            }
        }

        return best;
    }

    private static IReadOnlyList<AdmissionEntry> LoadStaticCapabilities(string filePath)
    {
        string json = File.ReadAllText(filePath, Encoding.UTF8);
        CapabilityMatrixDocument? doc = JsonSerializer.Deserialize<CapabilityMatrixDocument>(json, JsonOptions);
        if (doc?.Capabilities is null)
        {
            return [];
        }

        var entries = new List<AdmissionEntry>(doc.Capabilities.Count);
        foreach (AdmissionEntry raw in doc.Capabilities)
        {
            if (raw?.Key is null)
            {
                continue;
            }

            string source = string.IsNullOrWhiteSpace(raw.Source)
                ? StaticFallbackSource
                : raw.Source.Trim();

            entries.Add(raw with
            {
                Key = LearnedStore.NormalizeKey(raw.Key),
                Source = source
            });
        }

        return entries;
    }

    private readonly record struct CapabilitySlotKey(
        WindowFramework Framework,
        string ControlType,
        ActionKind Action,
        WindowVisualState WindowState,
        string ControlSignature)
    {
        public bool Equals(CapabilitySlotKey other) =>
            Framework == other.Framework &&
            string.Equals(ControlType, other.ControlType, StringComparison.OrdinalIgnoreCase) &&
            Action == other.Action &&
            WindowState == other.WindowState &&
            string.Equals(ControlSignature, other.ControlSignature, StringComparison.OrdinalIgnoreCase);

        public override int GetHashCode() => HashCode.Combine(
            Framework,
            StringComparer.OrdinalIgnoreCase.GetHashCode(ControlType ?? string.Empty),
            Action,
            WindowState,
            StringComparer.OrdinalIgnoreCase.GetHashCode(ControlSignature ?? string.Empty));
    }
}
