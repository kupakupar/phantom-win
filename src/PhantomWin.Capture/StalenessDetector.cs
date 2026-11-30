using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;

namespace PhantomWin.Capture;

/// <summary>
/// <see cref="StalenessDetector.Evaluate"/> 的判定输入快照。
/// </summary>
public sealed record FrameStalenessInput(
    bool IsWindowValid,
    bool IsMinimized,
    bool IsCaptureProtected,
    bool HasEverReceivedFrame,
    bool NewFrameArrived,
    bool FirstFrameTimedOut,
    bool DirtyRegionsSupported,
    int DirtyRegionsCount,
    bool HasNonEmptyDirtyRegion,
    bool IsHungWindow,
    bool WindowResizedSinceLastFrame,
    bool ResizeWaitTimedOut,
    TimeSpan TimeSinceLastFrame,
    bool ExpectingVisualChange,
    WindowFramework Framework,
    bool IsManagedBrowser);

/// <summary>
/// <see cref="StalenessDetector.Evaluate"/> 的结构化判定输出。
/// </summary>
public sealed record StalenessEvaluation(
    FrameFreshnessStatus Status,
    FrameTrust Trust,
    ErrorCode Error,
    string Reason);

/// <summary>
/// 抓屏状态与过期检测器：
/// 1. 严格区分“无新帧(DirtyRegion 未变)”与“冻结/首帧超时”；
/// 2. 精确映射 ERR_WINDOW_MINIMIZED、ERR_CAPTURE_PROTECTED、ERR_CAPTURE_TIMEOUT、ERR_STALE_WINDOW；
/// 3. 对非托管 Chromium/Electron/WebView2 强制标记 <see cref="FrameTrust.UntrustedOccluded"/>；
/// 4. 绝不自动降级为 GDI 窗口重绘兜底。
/// </summary>
public sealed class StalenessDetector
{
    private readonly TimeSpan _freezeStalenessThreshold;

    public StalenessDetector(TimeSpan? freezeStalenessThreshold = null)
    {
        _freezeStalenessThreshold = freezeStalenessThreshold ?? TimeSpan.FromSeconds(5);
    }

    public static bool IsMinimized(long hwnd) =>
        hwnd != 0 && PInvoke.IsIconic(new HWND((nint)hwnd));

    public static bool IsHungWindow(long hwnd) =>
        hwnd != 0 && PInvoke.IsHungAppWindow(new HWND((nint)hwnd));

    public static unsafe bool IsWindowVisibleAndUncloaked(long hwnd)
    {
        if (!WindowIdentityResolver.IsWindowValid(hwnd))
        {
            return false;
        }

        var handle = new HWND((nint)hwnd);
        if (!PInvoke.IsWindowVisible(handle))
        {
            return false;
        }

        uint cloaked = 0;
        if (PInvoke.DwmGetWindowAttribute(
                handle,
                DWMWINDOWATTRIBUTE.DWMWA_CLOAKED,
                &cloaked,
                sizeof(uint)).Succeeded &&
            cloaked != 0)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// 抓屏前核验目标身份与可见/保护状态；任一不满足即抛出规范 <see cref="CaptureOperationException"/>。
    /// </summary>
    public void ValidateBeforeCapture(WindowIdentity target)
    {
        ArgumentNullException.ThrowIfNull(target);

        if (!TryValidateLiveWindowIdentity(target, out ErrorCode error, out string? reason))
        {
            throw new CaptureOperationException(error, reason!, dispatched: false);
        }

        if (IsMinimized(target.Hwnd))
        {
            throw new CaptureOperationException(
                ErrorCode.ERR_WINDOW_MINIMIZED,
                "目标窗口处于最小化状态，视觉抓屏拒绝执行。",
                dispatched: false);
        }

        if (SecurityPrimitives.IsEffectiveCaptureProtected(target))
        {
            throw new CaptureOperationException(
                ErrorCode.ERR_CAPTURE_PROTECTED,
                "目标窗口设置了 WDA_EXCLUDEFROMCAPTURE 或 WDA_MONITOR 显示保护，禁止抓屏。",
                dispatched: false);
        }

        if (!IsWindowVisibleAndUncloaked(target.Hwnd) ||
            (target.ContentHwnd != 0 && !IsWindowVisibleAndUncloaked(target.ContentHwnd)))
        {
            throw new CaptureOperationException(
                ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                "目标窗口处于隐藏 (!IsWindowVisible) 或 DWM Cloaked 状态，禁止视觉抓屏或复用旧帧。",
                dispatched: false);
        }
    }

    /// <summary>
    /// 在 WGC 捕获失败或超时时，按实时窗口状态映射最终规范错误码（绝不降级 GDI 窗口重绘）。
    /// </summary>
    public CaptureOperationException MapFailureException(
        WindowIdentity target,
        bool timedOut,
        string fallbackDetail,
        Exception? innerException = null)
    {
        if (!TryValidateLiveWindowIdentity(target, out ErrorCode identityError, out string? identityReason))
        {
            return new CaptureOperationException(identityError, identityReason!, dispatched: true, innerException);
        }

        if (IsMinimized(target.Hwnd))
        {
            return new CaptureOperationException(
                ErrorCode.ERR_WINDOW_MINIMIZED,
                "目标窗口在抓屏期间最小化。",
                dispatched: true,
                innerException);
        }

        if (SecurityPrimitives.IsEffectiveCaptureProtected(target))
        {
            return new CaptureOperationException(
                ErrorCode.ERR_CAPTURE_PROTECTED,
                "目标窗口启用了画面保护 (WDA_EXCLUDEFROMCAPTURE / WDA_MONITOR)。",
                dispatched: true,
                innerException);
        }

        if (!IsWindowVisibleAndUncloaked(target.Hwnd) ||
            (target.ContentHwnd != 0 && !IsWindowVisibleAndUncloaked(target.ContentHwnd)))
        {
            return new CaptureOperationException(
                ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                "目标窗口处于隐藏或 DWM Cloaked 状态。",
                dispatched: true,
                innerException);
        }

        if (timedOut)
        {
            return new CaptureOperationException(
                ErrorCode.ERR_CAPTURE_TIMEOUT,
                fallbackDetail,
                dispatched: true,
                innerException);
        }

        return new CaptureOperationException(
            ErrorCode.ERR_INTERNAL,
            fallbackDetail,
            dispatched: true,
            innerException);
    }

    /// <summary>
    /// 基于 WGC 帧到达、DirtyRegion 与窗口卡顿状态判定当前帧状态与信任级别。
    /// </summary>
    public StalenessEvaluation Evaluate(FrameStalenessInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!input.IsWindowValid)
        {
            return new StalenessEvaluation(
                FrameFreshnessStatus.InvalidTarget,
                FrameTrust.Frozen,
                ErrorCode.ERR_STALE_WINDOW,
                "目标窗口已关闭或身份失效。");
        }

        if (input.IsMinimized)
        {
            return new StalenessEvaluation(
                FrameFreshnessStatus.InvalidTarget,
                FrameTrust.Frozen,
                ErrorCode.ERR_WINDOW_MINIMIZED,
                "目标窗口已最小化。");
        }

        if (input.IsCaptureProtected)
        {
            return new StalenessEvaluation(
                FrameFreshnessStatus.InvalidTarget,
                FrameTrust.Frozen,
                ErrorCode.ERR_CAPTURE_PROTECTED,
                "目标窗口启用了捕获保护属性。");
        }

        bool forceUntrustedChromium = IsUnmanagedChromiumFamily(input.Framework, input.IsManagedBrowser);

        if (!input.HasEverReceivedFrame && input.FirstFrameTimedOut)
        {
            return new StalenessEvaluation(
                FrameFreshnessStatus.FirstFrameTimeout,
                forceUntrustedChromium ? FrameTrust.UntrustedOccluded : FrameTrust.Frozen,
                ErrorCode.ERR_CAPTURE_TIMEOUT,
                "WGC 冷启动首帧超时且窗口未受保护或最小化。");
        }

        if (input.WindowResizedSinceLastFrame && input.ResizeWaitTimedOut && !input.NewFrameArrived)
        {
            return new StalenessEvaluation(
                FrameFreshnessStatus.Frozen,
                forceUntrustedChromium ? FrameTrust.UntrustedOccluded : FrameTrust.Frozen,
                ErrorCode.ERR_CAPTURE_TIMEOUT,
                "窗口尺寸变更后等待新尺寸帧超时。");
        }

        if (input.IsHungWindow ||
            (!input.NewFrameArrived && input.ExpectingVisualChange && input.TimeSinceLastFrame >= _freezeStalenessThreshold))
        {
            return new StalenessEvaluation(
                FrameFreshnessStatus.Frozen,
                forceUntrustedChromium ? FrameTrust.UntrustedOccluded : FrameTrust.Frozen,
                ErrorCode.None,
                input.IsHungWindow
                    ? "目标窗口无响应 (IsHungAppWindow)，缓存帧标记为 Frozen。"
                    : "期望画面更新但超过冻结阈值无新帧到达，标记为 Frozen。");
        }

        bool dirtyUnchanged =
            !input.NewFrameArrived ||
            (input.DirtyRegionsSupported && (!input.HasNonEmptyDirtyRegion || input.DirtyRegionsCount == 0));

        if (dirtyUnchanged)
        {
            return new StalenessEvaluation(
                FrameFreshnessStatus.NoNewFrameDirtyUnchanged,
                forceUntrustedChromium ? FrameTrust.UntrustedOccluded : FrameTrust.Trusted,
                ErrorCode.None,
                forceUntrustedChromium
                    ? "画面未变 (DirtyRegion 未变)，非托管 Chromium 族窗口强制标记 UntrustedOccluded。"
                    : "画面静止无新脏区域 (DirtyRegion 未变)，复用会话最新帧，状态可信。");
        }

        return new StalenessEvaluation(
            FrameFreshnessStatus.FreshFrame,
            forceUntrustedChromium ? FrameTrust.UntrustedOccluded : FrameTrust.Trusted,
            ErrorCode.None,
            forceUntrustedChromium
                ? "捕获到新帧，非托管 Chromium 族窗口强制标记 UntrustedOccluded。"
                : "捕获到包含更新区域的新帧。");
    }

    public static bool IsUnmanagedChromiumFamily(WindowFramework framework, bool isManagedBrowser) =>
        framework.IsUnmanagedChromiumEngine(isManagedBrowser);

    internal static bool TryValidateLiveWindowIdentity(
        WindowIdentity target,
        out ErrorCode error,
        out string? reason) =>
        WindowIdentityResolver.TryValidateLiveWindowIdentity(target, out error, out reason);
}
