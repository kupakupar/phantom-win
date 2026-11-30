using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Identity;

namespace PhantomWin.Policy;

/// <summary>
/// 不可被 policy.json 覆盖的硬编码安全边界与高风险目标判定。
/// 涵盖跨会话/安全桌面、宿主与凭证桌面、UIPI 提权进程、密码管理器、未托管浏览器、密码框与高危敏感词。
/// </summary>
public static class HardDenyList
{
    private static readonly Lazy<IntegrityLevel> CurrentProcessIntegrity = new(
        () => WindowIdentityResolver.GetIntegrityLevel(Environment.ProcessId));

    private static readonly HashSet<string> SecureOrBlockedDesktops = new(StringComparer.OrdinalIgnoreCase)
    {
        "Winlogon",
        "Screen-saver",
        "Disconnect"
    };

    private static readonly HashSet<string> UnconditionalDeniedExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // 当前宿主与 PhantomWin 自身进程
        "antigravity.exe",
        "phantomwin.host.exe",
        "phantomwin.worker.exe",
        "phantomwin.probe.exe",

        // UAC / 系统凭证桌面 / 任务管理器 / Windows 安全中心
        "consent.exe",
        "credentialuibroker.exe",
        "logonui.exe",
        "lockapp.exe",
        "taskmgr.exe",
        "sechealthui.exe",
        "securityhealthsystray.exe",
        "smartscreen.exe",
        "winlogon.exe",
        "lsass.exe",
        "csrss.exe",

        // 远程桌面客户端
        "mstsc.exe",
        "msrdc.exe",

        // 常见密码管理器
        "1password.exe",
        "bitwarden.exe",
        "keepass.exe",
        "keepassxc.exe",
        "lastpass.exe",
        "dashlane.exe",
        "enpass.exe",
        "roboform.exe",
        "nordpass.exe",
        "protonpass.exe"
    };

    private static readonly HashSet<string> BlockedWindowClassNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Credential Dialog Xaml Host",
        "TaskManagerWindow"
    };

    public static IReadOnlyList<string> DefaultConfirmKeywords { get; } =
    [
        "确认",
        "删除",
        "提交",
        "发送",
        "支付",
        "转账",
        "授权",
        "清空",
        "覆盖",
        "格式化",
        "注销",
        "退出登录",
        "delete",
        "submit",
        "send",
        "pay",
        "transfer",
        "remove",
        "confirm",
        "authorize",
        "reset",
        "format",
        "sign out",
        "logout"
    ];

    /// <summary>判定目标窗口是否命中任何硬黑名单规则。</summary>
    public static bool IsHardBlacklisted(
        string exeName,
        string className,
        int sessionId,
        string desktopName,
        IntegrityLevel integrity,
        WindowFramework framework,
        bool isManagedBrowser)
    {
        return EvaluateHardDeny(
            exeName,
            className,
            sessionId,
            desktopName,
            integrity,
            framework,
            isManagedBrowser) != ErrorCode.None;
    }

    /// <summary>
    /// 评估硬拒绝并返回精确错误码；返回 <see cref="ErrorCode.None"/> 表示未命中硬黑名单。
    /// </summary>
    public static ErrorCode EvaluateHardDeny(
        string exeName,
        string className,
        int sessionId,
        string desktopName,
        IntegrityLevel integrity,
        WindowFramework framework,
        bool isManagedBrowser,
        int? currentSessionId = null,
        string? currentDesktopName = null,
        IntegrityLevel? currentIntegrity = null)
    {
        ErrorCode sessionOrDesktop = CheckSessionAndDesktop(
            sessionId,
            desktopName,
            currentSessionId,
            currentDesktopName);
        if (sessionOrDesktop != ErrorCode.None)
        {
            return sessionOrDesktop;
        }

        ErrorCode uipi = CheckUipiElevation(integrity, currentIntegrity);
        if (uipi != ErrorCode.None)
        {
            return uipi;
        }

        if (IsUnconditionallyDeniedExe(exeName) || IsBlockedWindowClass(className))
        {
            return ErrorCode.ERR_NOT_AUTHORIZED;
        }

        if (!isManagedBrowser && (IsBrowserExe(exeName) || framework == WindowFramework.Chromium))
        {
            return ErrorCode.ERR_NOT_AUTHORIZED;
        }

        return ErrorCode.None;
    }

    /// <summary>判定目标是否位于跨会话或安全/非当前交互桌面。</summary>
    public static bool IsCrossSessionOrUntrustedDesktop(int sessionId, string desktopName)
    {
        return CheckSessionAndDesktop(sessionId, desktopName) != ErrorCode.None;
    }

    /// <summary>判定目标是否位于跨会话或安全/非指定当前交互桌面。</summary>
    public static bool IsCrossSessionOrUntrustedDesktop(
        int sessionId,
        string desktopName,
        int currentSessionId,
        string currentDesktopName)
    {
        return CheckSessionAndDesktop(sessionId, desktopName, currentSessionId, currentDesktopName) != ErrorCode.None;
    }

    /// <summary>校验目标会话与桌面，若跨会话或处于安全桌面则返回 <see cref="ErrorCode.ERR_OTHER_SESSION_OR_DESKTOP"/>。</summary>
    public static ErrorCode CheckSessionAndDesktop(
        int sessionId,
        string desktopName,
        int? currentSessionId = null,
        string? currentDesktopName = null)
    {
        int activeSession = currentSessionId ?? WindowEnumerator.GetCurrentSessionId();
        if (sessionId != activeSession)
        {
            return ErrorCode.ERR_OTHER_SESSION_OR_DESKTOP;
        }

        if (string.IsNullOrWhiteSpace(desktopName))
        {
            return ErrorCode.ERR_OTHER_SESSION_OR_DESKTOP;
        }

        string normalizedTarget = desktopName.Trim();
        if (SecureOrBlockedDesktops.Contains(normalizedTarget))
        {
            return ErrorCode.ERR_OTHER_SESSION_OR_DESKTOP;
        }

        string activeDesktop = currentDesktopName ?? WindowEnumerator.GetCurrentDesktopName();
        if (string.IsNullOrWhiteSpace(activeDesktop))
        {
            return ErrorCode.ERR_OTHER_SESSION_OR_DESKTOP;
        }

        if (!string.Equals(normalizedTarget, activeDesktop.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return ErrorCode.ERR_OTHER_SESSION_OR_DESKTOP;
        }

        return ErrorCode.None;
    }

    /// <summary>判定目标进程完整性级别是否高于当前进程或任一方为 Unknown（UIPI fail-closed）。</summary>
    public static bool IsUipiElevated(IntegrityLevel targetIntegrity)
    {
        return IsUipiElevated(targetIntegrity, CurrentProcessIntegrity.Value);
    }

    /// <summary>判定目标完整性级别相对于指定当前进程完整性级别是否触发 UIPI 提权或未知身份阻断（fail-closed）。</summary>
    public static bool IsUipiElevated(IntegrityLevel targetIntegrity, IntegrityLevel currentIntegrity)
    {
        return SecurityPrimitives.IsIntegrityElevatedOrUnknown(targetIntegrity, currentIntegrity);
    }

    /// <summary>校验 UIPI 提权边界，若命中则返回 <see cref="ErrorCode.ERR_UIPI_ELEVATED"/>。</summary>
    public static ErrorCode CheckUipiElevation(
        IntegrityLevel targetIntegrity,
        IntegrityLevel? currentIntegrity = null)
    {
        IntegrityLevel effectiveCurrent = currentIntegrity ?? CurrentProcessIntegrity.Value;
        return IsUipiElevated(targetIntegrity, effectiveCurrent)
            ? ErrorCode.ERR_UIPI_ELEVATED
            : ErrorCode.None;
    }

    /// <summary>判定目标可执行文件是否属于无条件硬拒绝名单（宿主、UAC/凭证、远程桌面、密码管理器）。</summary>
    public static bool IsUnconditionallyDeniedExe(string? exeName)
    {
        string normalized = BrowserCatalog.NormalizeExeName(exeName);
        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        return UnconditionalDeniedExeNames.Contains(normalized) ||
               (!normalized.Contains('.', StringComparison.Ordinal) &&
                UnconditionalDeniedExeNames.Contains(normalized + ".exe"));
    }

    /// <summary>判定目标可执行文件是否属于受 M1-M2 未托管限制的浏览器进程。</summary>
    public static bool IsBrowserExe(string? exeName)
    {
        return BrowserCatalog.IsStandaloneBrowserExe(exeName);
    }

    /// <summary>判定目标窗口类名是否属于已知凭证/高敏系统窗口类。</summary>
    public static bool IsBlockedWindowClass(string? className)
    {
        return !string.IsNullOrWhiteSpace(className) &&
               BlockedWindowClassNames.Contains(className.Trim());
    }

    /// <summary>无条件阻断密码框目标，返回 <see cref="ErrorCode.ERR_SENSITIVE_TARGET"/>。</summary>
    public static ErrorCode CheckSensitiveTarget(bool isPassword)
    {
        return isPassword ? ErrorCode.ERR_SENSITIVE_TARGET : ErrorCode.None;
    }

    /// <summary>判定元素是否为需无条件拦截的敏感目标（例如密码框）。</summary>
    public static bool IsSensitiveTarget(bool isPassword) => isPassword;

    /// <summary>
    /// 高危敏感词判定：命中默认中英文不可逆词表或策略附加关键词时返回 true（忽略大小写子串匹配）。
    /// </summary>
    public static bool RequiresConfirmation(string elementName, IReadOnlyList<string>? extraKeywords = null)
    {
        if (string.IsNullOrWhiteSpace(elementName))
        {
            return false;
        }

        foreach (string keyword in DefaultConfirmKeywords)
        {
            if (elementName.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (extraKeywords is { Count: > 0 })
        {
            foreach (string extra in extraKeywords)
            {
                if (!string.IsNullOrWhiteSpace(extra) &&
                    elementName.Contains(extra.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
