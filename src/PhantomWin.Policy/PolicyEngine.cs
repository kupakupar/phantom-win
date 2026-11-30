using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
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
    public const string PolicyPathEnvVar = "PHANTOMWIN_POLICY_PATH";

    private readonly string _policyFilePath;
    private readonly object _reloadLock = new();

    private bool _hasLoadedOnce;
    private bool _cachedFileExists;
    private DateTime _cachedCreationUtc = DateTime.MinValue;
    private DateTime _cachedLastWriteUtc = DateTime.MinValue;
    private long _cachedLength = -1;
    private string? _cachedContentHash;
    private CompiledPolicyState _cachedState = CompiledPolicyState.StrictEmpty;

    public PolicyEngine(string? policyFilePath = null)
    {
        _policyFilePath = ResolvePolicyPath(policyFilePath);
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

    public static string ResolvePolicyPath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath.Trim());
        }

        string? envPath = Environment.GetEnvironmentVariable(PolicyPathEnvVar);
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            return Path.GetFullPath(envPath.Trim());
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "PhantomWin", "policy.json");
    }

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
                _cachedContentHash = null;
                _cachedState = CompiledPolicyState.StrictEmpty;
                return _cachedState;
            }

            if (length <= 64 * 1024)
            {
                byte[]? bytes = TryReadPolicyBytes(_policyFilePath);
                string? contentHash = bytes is not null
                    ? Convert.ToHexStringLower(SHA256.HashData(bytes))
                    : null;

                if (_hasLoadedOnce &&
                    _cachedFileExists &&
                    creationUtc == _cachedCreationUtc &&
                    lastWriteUtc == _cachedLastWriteUtc &&
                    length == _cachedLength &&
                    string.Equals(contentHash, _cachedContentHash, StringComparison.Ordinal))
                {
                    return _cachedState;
                }

                _hasLoadedOnce = true;
                _cachedFileExists = true;
                _cachedCreationUtc = creationUtc;
                _cachedLastWriteUtc = lastWriteUtc;
                _cachedLength = length;
                _cachedContentHash = contentHash;
                _cachedState = bytes is not null ? ParsePolicyState(bytes) : CompiledPolicyState.StrictEmpty;
                return _cachedState;
            }

            if (_hasLoadedOnce &&
                _cachedFileExists &&
                creationUtc == _cachedCreationUtc &&
                lastWriteUtc == _cachedLastWriteUtc &&
                length == _cachedLength)
            {
                return _cachedState;
            }

            _hasLoadedOnce = true;
            _cachedFileExists = true;
            _cachedCreationUtc = creationUtc;
            _cachedLastWriteUtc = lastWriteUtc;
            _cachedLength = length;
            _cachedContentHash = null;
            _cachedState = LoadPolicyState(_policyFilePath);
            return _cachedState;
        }
    }

    private static byte[]? TryReadPolicyBytes(string filePath)
    {
        try
        {
            using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var ms = new MemoryStream(stream.Length > 0 && stream.Length <= 65536 ? (int)stream.Length : 0);
            stream.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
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
