using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using PhantomWin.Contracts.Configuration;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Interfaces;

namespace PhantomWin.Policy;

/// <summary>policy.json 持久化根文档。</summary>
public sealed record PolicyDocument
{
    public string SchemaVersion { get; set; } = "1.0";
    /// <summary>策略模式：strict（默认拒绝与严格门禁）或 permissive（个人直通模式，默认放行非高危桌面应用）。</summary>
    public string Mode { get; set; } = "strict";
    /// <summary>是否允许在后台通道不适用或失败时执行毫秒级瞬时聚焦与还原回退。</summary>
    public bool AllowFocusFallback { get; set; }
    /// <summary>是否关闭默认高危关键词二次确认弹窗（显式配置 confirmKeywords 时仍生效）。</summary>
    public bool DisableConfirmPrompts { get; set; }
    /// <summary>是否关闭焦点守卫自动熔断与自动拉黑（仍保留审计记录）。</summary>
    public bool DisableGuardFreeze { get; set; }
    public IReadOnlyList<PolicyRule> Rules { get; set; } = [];
}

/// <summary>单条应用授权策略规则。</summary>
public sealed record PolicyRule
{
    public string? ExeName { get; set; }
    public string? ExePathPattern { get; set; }
    public string? ExePath { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter<AuthorizationScope>))]
    public AuthorizationScope Scope { get; set; } = AuthorizationScope.Denied;

    public bool AllowCapture { get; set; }
    public bool AllowBackgroundClick { get; set; }
    public bool AllowUnverified { get; set; }
    public IReadOnlyList<string> ConfirmKeywords { get; set; } = [];
    public bool Enabled { get; set; } = true;
    public int Priority { get; set; }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    ReadCommentHandling = JsonCommentHandling.Skip,
    AllowTrailingCommas = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(PolicyDocument))]
[JsonSerializable(typeof(PolicyRule))]
public sealed partial class PolicyJsonContext : JsonSerializerContext
{
}

/// <summary>
/// 默认拒绝（Default-Deny）应用白名单策略引擎。
/// 支持按 <c>LastWriteTimeUtc</c> 自动轻量热重载，多条规则冲突时按显式优先级与最严格合并原则裁决。
/// </summary>
public sealed class PolicyEngine : IPolicyEngine
{
    public const string PolicyPathEnvVar = PhantomWinEnvironment.PolicyPathEnvVar;

    private readonly string _policyFilePath;
    private readonly object _reloadLock = new();

    private bool _hasLoadedOnce;
    private bool _cachedFileExists;
    private DateTime _cachedCreationUtc = DateTime.MinValue;
    private DateTime _cachedLastWriteUtc = DateTime.MinValue;
    private long _cachedLength = -1;
    private bool _hasCachedContentHash;
    private readonly byte[] _cachedContentHash = new byte[32];
    private byte[]? _readScratchBuffer;
    private CompiledPolicyState _cachedState = CompiledPolicyState.StrictEmpty;
    private readonly AsyncLocal<BatchHolder?> _activeBatch = new();

    public PolicyEngine(string? policyFilePath = null)
    {
        _policyFilePath = ResolvePolicyPath(policyFilePath);
    }

    /// <summary>
    /// 在单次请求或批量窗口枚举热路径开始时刷新一次策略快照并在当前异步调用作用域内复用，
    /// 将单次 <c>list_windows</c>/<c>act</c> 内 10~40 次重复磁盘读盘与 SHA-256 压缩为 1 次；
    /// 作用域释放后即失效，不会泄露到后台尾窗任务，也不干扰并发请求或单次直调热重载语义。
    /// </summary>
    public IDisposable BeginEvaluationBatch()
    {
        BatchHolder? previous = _activeBatch.Value;
        if (previous is not null && previous.IsActive)
        {
            return NoopDisposable.Instance;
        }

        CompiledPolicyState snapshot = RefreshActiveState();
        var holder = new BatchHolder(snapshot);
        _activeBatch.Value = holder;
        return new PolicyEvaluationBatchScope(this, holder, previous);
    }

    private sealed class BatchHolder(CompiledPolicyState state)
    {
        public CompiledPolicyState State { get; } = state;
        public volatile bool IsActive = true;
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class PolicyEvaluationBatchScope(PolicyEngine owner, BatchHolder holder, BatchHolder? previous) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                holder.IsActive = false;
                owner._activeBatch.Value = previous;
            }
        }
    }

    public string PolicyFilePath => _policyFilePath;

    public bool IsPermissiveMode => GetActiveStateWithHotReload().IsPermissiveMode;

    public bool IsFocusFallbackAllowed
    {
        get
        {
            CompiledPolicyState s = GetActiveStateWithHotReload();
            return s.AllowFocusFallback || s.IsPermissiveMode;
        }
    }

    public bool IsConfirmPromptsDisabled
    {
        get
        {
            CompiledPolicyState s = GetActiveStateWithHotReload();
            return s.DisableConfirmPrompts || s.IsPermissiveMode;
        }
    }

    public bool IsGuardFreezeDisabled
    {
        get
        {
            CompiledPolicyState s = GetActiveStateWithHotReload();
            return s.DisableGuardFreeze || s.IsPermissiveMode;
        }
    }

    public static string ResolvePolicyPath(string? explicitPath = null) =>
        PhantomWinEnvironment.ResolveConfiguredPath(
            explicitPath,
            PolicyPathEnvVar,
            static () => PhantomWinEnvironment.GetDefaultRoamingAppDataPath("policy.json"));

    public bool IsHardBlacklisted(
        string exeName,
        string className,
        int sessionId,
        string desktopName,
        IntegrityLevel integrity,
        WindowFramework framework,
        bool isManagedBrowser)
    {
        return HardDenyList.IsHardBlacklisted(
            exeName,
            className,
            sessionId,
            desktopName,
            integrity,
            framework,
            isManagedBrowser);
    }

    public AuthorizationScope GetScope(
        string exePath,
        string exeName,
        out bool allowCapture,
        out bool allowUnverified,
        out IReadOnlyList<string> confirmKeywords) =>
        GetScopeWithMatchDetails(
            exePath,
            exeName,
            out allowCapture,
            out allowUnverified,
            out confirmKeywords,
            out _);

    public AuthorizationScope GetScopeWithMatchDetails(
        string exePath,
        string exeName,
        out bool allowCapture,
        out bool allowUnverified,
        out IReadOnlyList<string> confirmKeywords,
        out bool matchedExplicitPathRule) =>
        GetScopeWithExtendedDetails(
            exePath,
            exeName,
            out allowCapture,
            out _,
            out allowUnverified,
            out confirmKeywords,
            out matchedExplicitPathRule);

    public bool IsBackgroundClickAllowed(string exePath, string exeName)
    {
        AuthorizationScope scope = GetScopeWithExtendedDetails(
            exePath,
            exeName,
            out _,
            out bool allowBackgroundClick,
            out _,
            out _,
            out _);
        return scope != AuthorizationScope.Denied && allowBackgroundClick;
    }

    public AuthorizationScope GetScopeWithExtendedDetails(
        string exePath,
        string exeName,
        out bool allowCapture,
        out bool allowBackgroundClick,
        out bool allowUnverified,
        out IReadOnlyList<string> confirmKeywords,
        out bool matchedExplicitPathRule)
    {
        allowCapture = false;
        allowBackgroundClick = false;
        allowUnverified = false;
        confirmKeywords = [];
        matchedExplicitPathRule = false;

        string normalizedExeName = NormalizeExeName(exeName, exePath);
        if (HardDenyList.IsUnconditionallyDeniedExe(normalizedExeName))
        {
            return AuthorizationScope.Denied;
        }

        CompiledPolicyState state = GetActiveStateWithHotReload();
        IReadOnlyList<CompiledRule> rules = state.Rules;
        if (rules.Count == 0)
        {
            if (state.IsPermissiveMode)
            {
                allowCapture = true;
                allowBackgroundClick = true;
                allowUnverified = true;
                confirmKeywords = [];
                matchedExplicitPathRule = false;
                return AuthorizationScope.ReadWrite;
            }

            return AuthorizationScope.Denied;
        }

        string normalizedExePath = NormalizePath(exePath);
        List<CompiledRule>? matched = null;

        foreach (CompiledRule compiled in rules)
        {
            if (compiled.Matches(normalizedExeName, normalizedExePath))
            {
                matched ??= [];
                matched.Add(compiled);
            }
        }

        if (matched is null || matched.Count == 0)
        {
            if (state.IsPermissiveMode)
            {
                allowCapture = true;
                allowBackgroundClick = true;
                allowUnverified = true;
                confirmKeywords = [];
                matchedExplicitPathRule = false;
                return AuthorizationScope.ReadWrite;
            }

            return AuthorizationScope.Denied;
        }

        int highestPriority = matched.Max(r => r.Rule.Priority);
        AuthorizationScope effectiveScope = AuthorizationScope.ReadWrite;
        bool effectiveCapture = true;
        bool effectiveBackgroundClick = true;
        bool effectiveUnverified = true;
        bool allHighestRulesBindPath = true;
        List<string>? mergedKeywords = null;
        HashSet<string>? seenKeywords = null;

        foreach (CompiledRule item in matched)
        {
            if (item.Rule.Priority != highestPriority)
            {
                continue;
            }

            allHighestRulesBindPath &= item.HasExplicitPathConstraint;
            PolicyRule r = item.Rule;
            if (r.Scope < effectiveScope)
            {
                effectiveScope = r.Scope;
            }

            effectiveCapture &= r.AllowCapture;
            effectiveBackgroundClick &= r.AllowBackgroundClick;
            effectiveUnverified &= r.AllowUnverified;

            if (r.ConfirmKeywords is { Count: > 0 })
            {
                foreach (string rawKw in r.ConfirmKeywords)
                {
                    if (string.IsNullOrWhiteSpace(rawKw))
                    {
                        continue;
                    }

                    string trimmedKw = rawKw.Trim();
                    seenKeywords ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (seenKeywords.Add(trimmedKw))
                    {
                        mergedKeywords ??= [];
                        mergedKeywords.Add(trimmedKw);
                    }
                }
            }
        }

        if (effectiveScope == AuthorizationScope.Denied)
        {
            allowCapture = false;
            allowBackgroundClick = false;
            allowUnverified = false;
            confirmKeywords = mergedKeywords is null ? [] : mergedKeywords;
            matchedExplicitPathRule = false;
            return AuthorizationScope.Denied;
        }

        allowCapture = effectiveCapture;
        allowBackgroundClick = effectiveBackgroundClick;
        allowUnverified = effectiveUnverified;
        confirmKeywords = mergedKeywords is null ? [] : mergedKeywords;
        matchedExplicitPathRule = allHighestRulesBindPath;
        return effectiveScope;
    }

    public bool RequiresConfirmation(string elementName, IReadOnlyList<string> extraKeywords)
    {
        if (IsConfirmPromptsDisabled)
        {
            if (extraKeywords is null || extraKeywords.Count == 0 || string.IsNullOrWhiteSpace(elementName))
            {
                return false;
            }

            foreach (string kw in extraKeywords)
            {
                if (!string.IsNullOrWhiteSpace(kw) &&
                    elementName.Contains(kw.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        return HardDenyList.RequiresConfirmation(elementName, extraKeywords);
    }

    private CompiledPolicyState GetActiveStateWithHotReload()
    {
        BatchHolder? holder = _activeBatch.Value;
        if (holder is not null && holder.IsActive)
        {
            return holder.State;
        }

        return RefreshActiveState();
    }

    private CompiledPolicyState RefreshActiveState()
    {
        lock (_reloadLock)
        {
            var fileInfo = new FileInfo(_policyFilePath);
            bool exists = fileInfo.Exists;
            DateTime creationUtc = exists ? fileInfo.CreationTimeUtc : DateTime.MinValue;
            DateTime lastWriteUtc = exists ? fileInfo.LastWriteTimeUtc : DateTime.MinValue;
            long length = exists ? fileInfo.Length : -1L;

            if (!exists)
            {
                if (_hasLoadedOnce && !_cachedFileExists)
                {
                    return _cachedState;
                }

                _hasLoadedOnce = true;
                _cachedFileExists = false;
                _cachedCreationUtc = DateTime.MinValue;
                _cachedLastWriteUtc = DateTime.MinValue;
                _cachedLength = -1;
                _hasCachedContentHash = false;
                _cachedState = CompiledPolicyState.StrictEmpty;
                return _cachedState;
            }

            bool metadataUnchanged =
                _hasLoadedOnce &&
                _cachedFileExists &&
                creationUtc == _cachedCreationUtc &&
                lastWriteUtc == _cachedLastWriteUtc &&
                length == _cachedLength;

            if (length <= 64 * 1024)
            {
                int bytesRead = TryReadPolicyBytesLocked(_policyFilePath, (int)Math.Max(0, length));
                if (bytesRead >= 0)
                {
                    ReadOnlySpan<byte> payload = _readScratchBuffer.AsSpan(0, bytesRead);
                    Span<byte> currentHash = stackalloc byte[32];
                    SHA256.HashData(payload, currentHash);

                    if (metadataUnchanged &&
                        _hasCachedContentHash &&
                        currentHash.SequenceEqual(_cachedContentHash))
                    {
                        return _cachedState;
                    }

                    _hasLoadedOnce = true;
                    _cachedFileExists = true;
                    _cachedCreationUtc = creationUtc;
                    _cachedLastWriteUtc = lastWriteUtc;
                    _cachedLength = length;
                    currentHash.CopyTo(_cachedContentHash);
                    _hasCachedContentHash = true;
                    _cachedState = ParsePolicyState(payload);
                    return _cachedState;
                }

                if (metadataUnchanged && !_hasCachedContentHash)
                {
                    return _cachedState;
                }

                _hasLoadedOnce = true;
                _cachedFileExists = true;
                _cachedCreationUtc = creationUtc;
                _cachedLastWriteUtc = lastWriteUtc;
                _cachedLength = length;
                _hasCachedContentHash = false;
                _cachedState = CompiledPolicyState.StrictEmpty;
                return _cachedState;
            }

            if (metadataUnchanged)
            {
                return _cachedState;
            }

            _hasLoadedOnce = true;
            _cachedFileExists = true;
            _cachedCreationUtc = creationUtc;
            _cachedLastWriteUtc = lastWriteUtc;
            _cachedLength = length;
            _hasCachedContentHash = false;
            _cachedState = LoadPolicyState(_policyFilePath);
            return _cachedState;
        }
    }

    private int TryReadPolicyBytesLocked(string filePath, int expectedLength)
    {
        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            long streamLen = stream.Length;
            if (streamLen > 64 * 1024)
            {
                return -1;
            }

            int capacity = Math.Max(Math.Max(expectedLength, (int)streamLen), 256);
            if (_readScratchBuffer is null || _readScratchBuffer.Length < capacity)
            {
                _readScratchBuffer = new byte[Math.Min(65536, Math.Max(capacity, 4096))];
            }

            int total = 0;
            while (total < _readScratchBuffer.Length)
            {
                int n = stream.Read(_readScratchBuffer, total, _readScratchBuffer.Length - total);
                if (n <= 0)
                {
                    break;
                }

                total += n;
            }

            return total;
        }
        catch
        {
            return -1;
        }
    }

    private static CompiledPolicyState ParsePolicyState(ReadOnlySpan<byte> utf8Bytes)
    {
        try
        {
            if (utf8Bytes.Length == 0)
            {
                return CompiledPolicyState.StrictEmpty;
            }

            PolicyDocument? doc = JsonSerializer.Deserialize(utf8Bytes, PolicyJsonContext.Default.PolicyDocument);
            return BuildPolicyState(doc);
        }
        catch
        {
            return CompiledPolicyState.StrictEmpty;
        }
    }

    private static CompiledPolicyState LoadPolicyState(string filePath)
    {
        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);

            if (stream.Length == 0)
            {
                return CompiledPolicyState.StrictEmpty;
            }

            PolicyDocument? doc = JsonSerializer.Deserialize(stream, PolicyJsonContext.Default.PolicyDocument);
            return BuildPolicyState(doc);
        }
        catch
        {
            // 文件损坏或不可读时 fail-closed 返回空规则集（默认拒绝）。
            return CompiledPolicyState.StrictEmpty;
        }
    }

    private static CompiledPolicyState BuildPolicyState(PolicyDocument? doc)
    {
        if (doc is null)
        {
            return CompiledPolicyState.StrictEmpty;
        }

        bool isPermissive = string.Equals(doc.Mode?.Trim(), "permissive", StringComparison.OrdinalIgnoreCase);
        var compiled = new List<CompiledRule>(doc.Rules?.Count ?? 0);
        if (doc.Rules is not null)
        {
            foreach (PolicyRule? rule in doc.Rules)
            {
                if (rule is null || !rule.Enabled)
                {
                    continue;
                }

                CompiledRule? entry = CompiledRule.TryCreate(rule);
                if (entry is not null)
                {
                    compiled.Add(entry);
                }
            }
        }

        return new CompiledPolicyState(
            compiled,
            isPermissive,
            doc.AllowFocusFallback,
            doc.DisableConfirmPrompts,
            doc.DisableGuardFreeze);
    }

    private sealed record CompiledPolicyState(
        IReadOnlyList<CompiledRule> Rules,
        bool IsPermissiveMode,
        bool AllowFocusFallback,
        bool DisableConfirmPrompts,
        bool DisableGuardFreeze)
    {
        public static CompiledPolicyState StrictEmpty { get; } = new([], false, false, false, false);
    }

    private static string NormalizeExeName(string? exeName, string? exePath)
    {
        if (!string.IsNullOrWhiteSpace(exeName))
        {
            return Path.GetFileName(exeName.Trim());
        }

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            return Path.GetFileName(exePath.Trim());
        }

        return string.Empty;
    }

    private static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return path.Trim().Replace('/', '\\');
    }

    private static Regex BuildWildcardRegex(string normalizedPattern)
    {
        var sb = new StringBuilder(normalizedPattern.Length * 2 + 4);
        sb.Append('^');
        for (int i = 0; i < normalizedPattern.Length; i++)
        {
            char c = normalizedPattern[i];
            switch (c)
            {
                case '*':
                    if (i + 1 < normalizedPattern.Length && normalizedPattern[i + 1] == '*')
                    {
                        i++;
                    }
                    sb.Append(".*");
                    break;
                case '?':
                    sb.Append('.');
                    break;
                default:
                    sb.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }

        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private sealed class CompiledRule
    {
        private readonly string? _expectedExeName;
        private readonly Regex? _pathRegex;

        private CompiledRule(PolicyRule rule, string? expectedExeName, Regex? pathRegex, bool hasExplicitPathConstraint)
        {
            Rule = rule;
            _expectedExeName = expectedExeName;
            _pathRegex = pathRegex;
            HasExplicitPathConstraint = hasExplicitPathConstraint;
        }

        public PolicyRule Rule { get; }
        public bool HasExplicitPathConstraint { get; }

        public static CompiledRule? TryCreate(PolicyRule rule)
        {
            string? expectedExe = !string.IsNullOrWhiteSpace(rule.ExeName)
                ? Path.GetFileName(rule.ExeName.Trim())
                : null;

            string? rawPattern = !string.IsNullOrWhiteSpace(rule.ExePathPattern)
                ? rule.ExePathPattern
                : rule.ExePath;

            Regex? pathRegex = !string.IsNullOrWhiteSpace(rawPattern)
                ? BuildWildcardRegex(NormalizePath(rawPattern))
                : null;

            if (expectedExe is null && pathRegex is null)
            {
                return null;
            }

            string normalizedRawPattern = rawPattern is null ? string.Empty : NormalizePath(rawPattern);
            bool bindsDirectoryPath = !string.IsNullOrWhiteSpace(normalizedRawPattern) &&
                                      (normalizedRawPattern.Contains('\\', StringComparison.Ordinal) ||
                                       normalizedRawPattern.Contains('/', StringComparison.Ordinal)) &&
                                      !normalizedRawPattern.StartsWith("*\\", StringComparison.Ordinal);

            return new CompiledRule(rule, expectedExe, pathRegex, bindsDirectoryPath);
        }

        public bool Matches(string normalizedExeName, string normalizedExePath)
        {
            if (_expectedExeName is not null)
            {
                if (string.IsNullOrEmpty(normalizedExeName) ||
                    !string.Equals(normalizedExeName, _expectedExeName, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            if (_pathRegex is not null)
            {
                if (string.IsNullOrEmpty(normalizedExePath) || !_pathRegex.IsMatch(normalizedExePath))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
