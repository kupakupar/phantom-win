namespace PhantomWin.Contracts.Configuration;

/// <summary>
/// 全系统环境变量名称、布尔开关解析与默认用户数据目录的唯一权威定义（SSOT）。
/// 严禁在其他生产模块中硬编码 "PHANTOMWIN_*" 环境变量字面量或重复拼接 %LOCALAPPDATA%\PhantomWin。
/// </summary>
public static class PhantomWinEnvironment
{
    public const string AppFolderName = "PhantomWin";

    public const string PolicyPathEnvVar = "PHANTOMWIN_POLICY_PATH";
    public const string CapabilitiesPathEnvVar = "PHANTOMWIN_CAPABILITIES_PATH";
    public const string LearnedPathEnvVar = "PHANTOMWIN_LEARNED_PATH";
    /// <summary>
    /// 操作账本（OperationLedger）与审计日志（AuditLogger 的 audit.jsonl）共同使用的目录覆写环境变量。
    /// </summary>
    public const string LedgerDirEnvVar = "PHANTOMWIN_LEDGER_DIR";
    public const string WorkerPathEnvVar = "PHANTOMWIN_WORKER_PATH";
    public const string StrictSiblingWorkerEnvVar = "PHANTOMWIN_STRICT_SIBLING_WORKER";

    public static string GetDefaultLocalAppDataPath(params string[] relativeSegments)
    {
        string localRoot = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return CombineUnderAppFolder(localRoot, relativeSegments);
    }

    public static string GetDefaultRoamingAppDataPath(params string[] relativeSegments)
    {
        string roamingRoot = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return CombineUnderAppFolder(roamingRoot, relativeSegments);
    }

    public static string ResolveConfiguredPath(
        string? explicitPath,
        string envVarName,
        Func<string> defaultPathFactory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(envVarName);
        ArgumentNullException.ThrowIfNull(defaultPathFactory);

        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath.Trim());
        }

        string? envValue = Environment.GetEnvironmentVariable(envVarName);
        if (!string.IsNullOrWhiteSpace(envValue))
        {
            return Path.GetFullPath(envValue.Trim());
        }

        return defaultPathFactory();
    }

    public static bool IsTruthyFlag(string envVarName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(envVarName);
        return IsTruthyValue(Environment.GetEnvironmentVariable(envVarName));
    }

    public static bool IsTruthyValue(string? raw) =>
        string.Equals(raw?.Trim(), "1", StringComparison.Ordinal) ||
        string.Equals(raw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    private static string CombineUnderAppFolder(string specialFolderRoot, string[] relativeSegments)
    {
        string path = Path.Combine(specialFolderRoot, AppFolderName);
        for (int i = 0; i < relativeSegments.Length; i++)
        {
            if (!string.IsNullOrWhiteSpace(relativeSegments[i]))
            {
                path = Path.Combine(path, relativeSegments[i]);
            }
        }

        return path;
    }
}
