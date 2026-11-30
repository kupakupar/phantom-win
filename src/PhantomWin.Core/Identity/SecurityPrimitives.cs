using PhantomWin.Contracts.Identity;

namespace PhantomWin.Core.Identity;

/// <summary>
/// 跨模块共享的安全边界与 UWP 有效窗口态判定原语（Single Source of Truth）。
/// 统一 UIPI fail-closed 完整性校验、ES_PASSWORD 密码框样式位以及 UWP ContentHwnd 穿透判定。
/// </summary>
public static class SecurityPrimitives
{
    /// <summary>Win32 Edit 控件密码框样式位（<c>ES_PASSWORD = 0x0020</c>）。</summary>
    public const uint EsPasswordStyleFlag = 0x0020;

    /// <summary>
    /// UIPI 完整性级别 fail-closed 判定：
    /// 若目标或当前进程完整性未知（<see cref="IntegrityLevel.Unknown"/>），或目标完整性高于当前进程，一律返回 <c>true</c>（阻断）。
    /// </summary>
    public static bool IsIntegrityElevatedOrUnknown(
        IntegrityLevel targetIntegrity,
        IntegrityLevel currentIntegrity)
    {
        return targetIntegrity == IntegrityLevel.Unknown ||
               currentIntegrity == IntegrityLevel.Unknown ||
               targetIntegrity > currentIntegrity;
    }

    /// <summary>判定 Win32 窗口样式位是否置位了 <c>ES_PASSWORD</c>。</summary>
    public static bool HasPasswordWindowStyle(uint windowStyle) =>
        (windowStyle & EsPasswordStyleFlag) != 0;

    /// <summary>
    /// 判定指定类名与窗口样式是否属于带 <c>ES_PASSWORD</c> 样式的 Edit 类密码控件。
    /// </summary>
    public static bool IsEditLikePasswordControl(string? className, uint windowStyle) =>
        !string.IsNullOrEmpty(className) &&
        className.Contains("EDIT", StringComparison.OrdinalIgnoreCase) &&
        HasPasswordWindowStyle(windowStyle);

    /// <summary>
    /// 解析目标窗口（穿透 UWP <see cref="WindowIdentity.ContentHwnd"/>）的有效可见态：
    /// 只要顶层宿主窗口或 UWP 内容子窗口任一处于 <see cref="WindowVisualState.Cloaked"/>，即视为 Cloaked。
    /// </summary>
    public static WindowVisualState ResolveEffectiveVisualState(WindowIdentity target)
    {
        ArgumentNullException.ThrowIfNull(target);

        WindowVisualState hostState = WindowIdentityResolver.GetVisualState(target.Hwnd);
        if (hostState != WindowVisualState.Minimized &&
            hostState != WindowVisualState.Cloaked &&
            target.ContentHwnd != 0 &&
            target.ContentHwnd != target.Hwnd &&
            WindowIdentityResolver.GetVisualState(target.ContentHwnd) == WindowVisualState.Cloaked)
        {
            return WindowVisualState.Cloaked;
        }

        return hostState;
    }

    /// <summary>
    /// 判定目标窗口或其 UWP 内容子窗口（<see cref="WindowIdentity.ContentHwnd"/>）是否启用了防截屏保护（WDA_MONITOR / WDA_EXCLUDEFROMCAPTURE）。
    /// </summary>
    public static bool IsEffectiveCaptureProtected(WindowIdentity target)
    {
        ArgumentNullException.ThrowIfNull(target);

        return WindowIdentityResolver.IsCaptureProtected(target.Hwnd) ||
               (target.ContentHwnd != 0 &&
                target.ContentHwnd != target.Hwnd &&
                WindowIdentityResolver.IsCaptureProtected(target.ContentHwnd));
    }
}
