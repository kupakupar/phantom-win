namespace PhantomWin.Contracts.Identity;

/// <summary>
/// 窗口 UI 框架分类的单一权威判定规则（Single Source of Truth）。
/// 供 Core、Policy、Capture、Adapters、Worker 与 Host 统一复用，消除散落的框架枚举模式匹配。
/// </summary>
public static class WindowFrameworkExtensions
{
    /// <summary>
    /// 判定框架是否基于 Chromium 渲染内核（含 Chromium、Electron、WebView2、嵌入式 CEF）。
    /// </summary>
    public static bool IsChromiumEngine(this WindowFramework framework) =>
        framework is WindowFramework.Chromium
            or WindowFramework.Electron
            or WindowFramework.WebView2
            or WindowFramework.Cef;

    /// <summary>
    /// 判定目标是否为非托管的 Chromium 渲染内核窗口（受原生遮挡降帧限制，抓屏帧需降级为 UntrustedOccluded）。
    /// </summary>
    public static bool IsUnmanagedChromiumEngine(this WindowFramework framework, bool isManagedBrowser) =>
        !isManagedBrowser && framework.IsChromiumEngine();

    /// <summary>
    /// 判定目标是否为非托管 Chromium 浏览器/壳层（Chromium/Electron/Cef，不含宿主内嵌 WebView2 控件）。
    /// </summary>
    public static bool IsUnmanagedChromiumShell(this WindowFramework framework, bool isManagedBrowser) =>
        !isManagedBrowser &&
        framework is WindowFramework.Chromium
            or WindowFramework.Electron
            or WindowFramework.Cef;
}

/// <summary>
/// 浏览器可执行文件目录的单一权威清单（Single Source of Truth）。
/// 明确区分“未托管时硬拒绝的独立浏览器清单”与“允许以受控 CDP 模式启动的 Chromium 族浏览器清单”。
/// </summary>
public static class BrowserCatalog
{
    private static readonly HashSet<string> StandaloneBrowserExeSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome.exe",
        "msedge.exe",
        "firefox.exe",
        "brave.exe",
        "opera.exe",
        "vivaldi.exe",
        "arc.exe"
    };

    private static readonly HashSet<string> ManagedChromiumBrowserExeSet = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge.exe",
        "chrome.exe",
        "chromium.exe",
        "brave.exe",
        "opera.exe",
        "vivaldi.exe",
        "arc.exe"
    };

    /// <summary>独立浏览器可执行文件名集合（未托管场景下由硬策略拒绝，并在身份解析时识别为独立浏览器）。</summary>
    public static IReadOnlySet<string> StandaloneBrowserExeNames => StandaloneBrowserExeSet;

    /// <summary>允许通过 <c>launch_managed</c> 启动的 Chromium 族受控浏览器可执行文件名集合。</summary>
    public static IReadOnlySet<string> ManagedChromiumBrowserExeNames => ManagedChromiumBrowserExeSet;

    /// <summary>归一化进程名或完整路径，仅保留去除空白后的文件名部分。</summary>
    public static string NormalizeExeName(string? exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName))
        {
            return string.Empty;
        }

        return Path.GetFileName(exeName.Trim());
    }

    /// <summary>判定进程名（可省略 <c>.exe</c> 后缀）是否属于独立浏览器清单。</summary>
    public static bool IsStandaloneBrowserExe(string? exeName)
    {
        string normalized = NormalizeExeName(exeName);
        if (string.IsNullOrEmpty(normalized))
        {
            return false;
        }

        return StandaloneBrowserExeSet.Contains(normalized) ||
               (!normalized.Contains('.', StringComparison.Ordinal) &&
                StandaloneBrowserExeSet.Contains(normalized + ".exe"));
    }

    /// <summary>判定进程名或路径是否属于允许以受控 CDP 方式启动的 Chromium 族浏览器。</summary>
    public static bool IsManagedChromiumBrowserExe(string? exeName)
    {
        string normalized = NormalizeExeName(exeName);
        return !string.IsNullOrEmpty(normalized) && ManagedChromiumBrowserExeSet.Contains(normalized);
    }
}

/// <summary>
/// PhantomWin 四层执行通道（Tier1–Tier4）的权威名称常量（Single Source of Truth）。
/// </summary>
public static class ExecutionTiers
{
    /// <summary>UiaEngine 内部操作结果使用的简短 Tier1 标识（保持契约兼容）。</summary>
    public const string Tier1Short = "Tier1";

    /// <summary>Tier1 UIA 语义零焦点通道。</summary>
    public const string Tier1Uia = "Tier1-UIA";

    /// <summary>Tier2 Win32 消息后台零焦点通道。</summary>
    public const string Tier2Win32Msg = "Tier2-Win32Msg";

    /// <summary>Tier3 受控 Chromium CDP 通道。</summary>
    public const string Tier3ChromiumCdp = "Tier3-ChromiumCDP";

    /// <summary>Tier4 毫秒级前台焦点租约直投回退通道。</summary>
    public const string Tier4DirectFallback = "Tier4-DirectFallback";
}
