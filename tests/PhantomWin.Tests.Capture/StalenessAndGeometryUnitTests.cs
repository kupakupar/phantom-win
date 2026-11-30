using System.Xml.Linq;
using PhantomWin.Capture;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using Xunit;

namespace PhantomWin.Tests.Capture;

public sealed class StalenessAndGeometryUnitTests
{
    [Fact]
    public void StalenessDetector_DistinguishesNoNewFrameDirtyUnchanged_FromFrozenAndFirstFrameTimeout()
    {
        var detector = new StalenessDetector(TimeSpan.FromSeconds(5));

        // 1. 已建立会话，画面静止无新帧（DirtyRegion 未变），即使距离上一帧超过 5s 且未期望画面更新，也不误判为冻结
        StalenessEvaluation staticUnchanged = detector.Evaluate(new FrameStalenessInput(
            IsWindowValid: true,
            IsMinimized: false,
            IsCaptureProtected: false,
            HasEverReceivedFrame: true,
            NewFrameArrived: false,
            FirstFrameTimedOut: false,
            DirtyRegionsSupported: true,
            DirtyRegionsCount: 0,
            HasNonEmptyDirtyRegion: false,
            IsHungWindow: false,
            WindowResizedSinceLastFrame: false,
            ResizeWaitTimedOut: false,
            TimeSinceLastFrame: TimeSpan.FromSeconds(12),
            ExpectingVisualChange: false,
            Framework: WindowFramework.Wpf,
            IsManagedBrowser: false));

        Assert.Equal(FrameFreshnessStatus.NoNewFrameDirtyUnchanged, staticUnchanged.Status);
        Assert.Equal(FrameTrust.Trusted, staticUnchanged.Trust);
        Assert.Equal(ErrorCode.None, staticUnchanged.Error);

        // 2. 新帧到达但 DirtyRegions 为空，同样归类为 NoNewFrameDirtyUnchanged（不误标 Frozen）
        StalenessEvaluation emptyDirtyFrame = detector.Evaluate(new FrameStalenessInput(
            IsWindowValid: true,
            IsMinimized: false,
            IsCaptureProtected: false,
            HasEverReceivedFrame: true,
            NewFrameArrived: true,
            FirstFrameTimedOut: false,
            DirtyRegionsSupported: true,
            DirtyRegionsCount: 0,
            HasNonEmptyDirtyRegion: false,
            IsHungWindow: false,
            WindowResizedSinceLastFrame: false,
            ResizeWaitTimedOut: false,
            TimeSinceLastFrame: TimeSpan.FromMilliseconds(20),
            ExpectingVisualChange: false,
            Framework: WindowFramework.Wpf,
            IsManagedBrowser: false));

        Assert.Equal(FrameFreshnessStatus.NoNewFrameDirtyUnchanged, emptyDirtyFrame.Status);
        Assert.Equal(FrameTrust.Trusted, emptyDirtyFrame.Trust);
        Assert.Equal(ErrorCode.None, emptyDirtyFrame.Error);

        // 3. 目标窗口卡死 (IsHungWindow) -> 明确判定 Frozen
        StalenessEvaluation hung = detector.Evaluate(new FrameStalenessInput(
            IsWindowValid: true,
            IsMinimized: false,
            IsCaptureProtected: false,
            HasEverReceivedFrame: true,
            NewFrameArrived: false,
            FirstFrameTimedOut: false,
            DirtyRegionsSupported: true,
            DirtyRegionsCount: 0,
            HasNonEmptyDirtyRegion: false,
            IsHungWindow: true,
            WindowResizedSinceLastFrame: false,
            ResizeWaitTimedOut: false,
            TimeSinceLastFrame: TimeSpan.FromSeconds(6),
            ExpectingVisualChange: false,
            Framework: WindowFramework.Wpf,
            IsManagedBrowser: false));

        Assert.Equal(FrameFreshnessStatus.Frozen, hung.Status);
        Assert.Equal(FrameTrust.Frozen, hung.Trust);
        Assert.Equal(ErrorCode.None, hung.Error);

        // 4. 冷启动首帧超时 -> FirstFrameTimeout + ERR_CAPTURE_TIMEOUT
        StalenessEvaluation firstTimeout = detector.Evaluate(new FrameStalenessInput(
            IsWindowValid: true,
            IsMinimized: false,
            IsCaptureProtected: false,
            HasEverReceivedFrame: false,
            NewFrameArrived: false,
            FirstFrameTimedOut: true,
            DirtyRegionsSupported: true,
            DirtyRegionsCount: 0,
            HasNonEmptyDirtyRegion: false,
            IsHungWindow: false,
            WindowResizedSinceLastFrame: false,
            ResizeWaitTimedOut: false,
            TimeSinceLastFrame: TimeSpan.Zero,
            ExpectingVisualChange: true,
            Framework: WindowFramework.Wpf,
            IsManagedBrowser: false));

        Assert.Equal(FrameFreshnessStatus.FirstFrameTimeout, firstTimeout.Status);
        Assert.Equal(ErrorCode.ERR_CAPTURE_TIMEOUT, firstTimeout.Error);
    }

    [Theory]
    [InlineData(WindowFramework.Chromium, false, FrameTrust.UntrustedOccluded)]
    [InlineData(WindowFramework.Electron, false, FrameTrust.UntrustedOccluded)]
    [InlineData(WindowFramework.WebView2, false, FrameTrust.UntrustedOccluded)]
    [InlineData(WindowFramework.Cef, false, FrameTrust.UntrustedOccluded)]
    [InlineData(WindowFramework.Chromium, true, FrameTrust.Trusted)]
    [InlineData(WindowFramework.Wpf, false, FrameTrust.Trusted)]
    public void StalenessDetector_EnforcesUntrustedOccluded_ForUnmanagedChromiumFamily(
        WindowFramework framework,
        bool isManagedBrowser,
        FrameTrust expectedTrust)
    {
        var detector = new StalenessDetector();
        StalenessEvaluation eval = detector.Evaluate(new FrameStalenessInput(
            IsWindowValid: true,
            IsMinimized: false,
            IsCaptureProtected: false,
            HasEverReceivedFrame: true,
            NewFrameArrived: true,
            FirstFrameTimedOut: false,
            DirtyRegionsSupported: true,
            DirtyRegionsCount: 1,
            HasNonEmptyDirtyRegion: true,
            IsHungWindow: false,
            WindowResizedSinceLastFrame: false,
            ResizeWaitTimedOut: false,
            TimeSinceLastFrame: TimeSpan.FromMilliseconds(16),
            ExpectingVisualChange: false,
            Framework: framework,
            IsManagedBrowser: isManagedBrowser));

        Assert.Equal(expectedTrust, eval.Trust);
        Assert.Equal(ErrorCode.None, eval.Error);
    }

    [Fact]
    public void FrameGeometryBuilder_IncrementsGeometryVersion_OnMoveResizeDpiAndMonitorSwitch()
    {
        var time = new ManualTimeProvider();
        var builder = new FrameGeometryBuilder(workerEpoch: 3, frameFreshnessTtl: TimeSpan.FromSeconds(30), timeProvider: time);
        var identity = new WindowIdentity(1, "Default", 1234, 999999, 0x12345, Generation: 1, HostEpoch: 1);
        var winRef = new WindowRef("w3-1");

        var bounds1 = new ScreenRect(100, 100, 620, 500);
        var origin1 = new ScreenPx(107, 130);
        var dpi1 = new DpiInfo(96, 96, DpiAwarenessKind.PerMonitorV2);

        FrameGeometry g1 = builder.BuildFromSnapshot(
            identity, winRef, bounds1, origin1, dpi1,
            new PixelSize(520, 400), new PixelSize(520, 400), new FramePx(0, 0), 1.0);
        Assert.Equal(1, g1.GeometryVersion);

        // 无几何变化再次构建 -> 版本不变
        FrameGeometry g1Same = builder.BuildFromSnapshot(
            identity, winRef, bounds1, origin1, dpi1,
            new PixelSize(520, 400), new PixelSize(520, 400), new FramePx(0, 0), 1.0);
        Assert.Equal(1, g1Same.GeometryVersion);

        // 1. 窗口移动 -> 版本递增到 2，且旧帧校验返回 ERR_FRAME_STALE
        var boundsMoved = new ScreenRect(200, 140, 720, 540);
        var originMoved = new ScreenPx(207, 170);
        Assert.False(builder.TryValidateFrameFreshnessAgainstSnapshot(
            g1, identity, boundsMoved, originMoved, dpi1, out ErrorCode staleErr, out _));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, staleErr);
        Assert.Equal(2, builder.GetCurrentVersion(identity.Hwnd, identity.Generation));

        FrameGeometry g2 = builder.BuildFromSnapshot(
            identity, winRef, boundsMoved, originMoved, dpi1,
            new PixelSize(520, 400), new PixelSize(520, 400), new FramePx(0, 0), 1.0);
        Assert.Equal(2, g2.GeometryVersion);

        // 2. 窗口缩放 -> 版本严格递增
        var boundsResized = new ScreenRect(200, 140, 840, 640);
        FrameGeometry g3 = builder.BuildFromSnapshot(
            identity, winRef, boundsResized, originMoved, dpi1,
            new PixelSize(640, 500), new PixelSize(640, 500), new FramePx(0, 0), 1.0);
        Assert.Equal(3, g3.GeometryVersion);

        // 3. 换屏导致 MonitorDpi 变化 (96 -> 144) -> 版本严格递增
        var dpiScaled = new DpiInfo(144, 96, DpiAwarenessKind.PerMonitorV2);
        FrameGeometry g4 = builder.BuildFromSnapshot(
            identity, winRef, boundsResized, originMoved, dpiScaled,
            new PixelSize(640, 500), new PixelSize(640, 500), new FramePx(0, 0), 1.0);
        Assert.Equal(4, g4.GeometryVersion);

        // 4. 超过 TTL -> 旧帧过期 (ERR_FRAME_STALE)
        time.Advance(TimeSpan.FromSeconds(31));
        Assert.False(builder.TryValidateFrameFreshnessAgainstSnapshot(
            g4, identity, boundsResized, originMoved, dpiScaled, out ErrorCode ttlErr, out _));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, ttlErr);

        // 5. 主动失效窗口 -> TTL 内的新签发帧也必须立即淘汰 (ERR_FRAME_STALE)
        FrameGeometry g5 = builder.BuildFromSnapshot(
            identity, winRef, boundsResized, originMoved, dpiScaled,
            new PixelSize(640, 500), new PixelSize(640, 500), new FramePx(0, 0), 1.0);
        Assert.True(builder.TryValidateFrameFreshnessAgainstSnapshot(
            g5, identity, boundsResized, originMoved, dpiScaled, out _, out _));

        builder.InvalidateWindow(identity.Hwnd, 0);
        Assert.False(builder.TryValidateFrameFreshnessAgainstSnapshot(
            g5, identity, boundsResized, originMoved, dpiScaled, out ErrorCode invErr, out _));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, invErr);
    }

    [Fact]
    public void CaptureProject_EnforcesArchitectureDependencyRules_AndZeroBannedApis()
    {
        string repoRoot = CaptureTestPaths.FindRepoRoot();
        string captureCsproj = Path.Combine(repoRoot, "src", "PhantomWin.Capture", "PhantomWin.Capture.csproj");
        string nativeMethodsTxt = Path.Combine(repoRoot, "src", "PhantomWin.Capture", "NativeMethods.txt");

        XDocument doc = XDocument.Load(captureCsproj);
        Assert.Equal("net10.0-windows10.0.26100.0", doc.Descendants("TargetFramework").First().Value.Trim());

        string[] projRefs = doc.Descendants("ProjectReference")
            .Select(e => Path.GetFileNameWithoutExtension((e.Attribute("Include")?.Value ?? string.Empty).Replace('\\', '/')))
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        Assert.Equal(["PhantomWin.Contracts", "PhantomWin.Core"], projRefs);

        string[] lines = File.ReadAllLines(nativeMethodsTxt);
        string[] forbiddenApis =
        [
            "SetForegroundWindow", "SetFocus", "SetActiveWindow", "BringWindowToTop",
            "SwitchToThisWindow", "AttachThreadInput", "SendInput", "SetCursorPos",
            "mouse_event", "keybd_event", "OpenClipboard", "SetClipboardData",
            "ShowWindow", "ShowWindowAsync", "SetWindowPos", "SetWindowLongPtr",
            "SetWindowLong", "PrintWindow"
        ];

        foreach (string line in lines)
        {
            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
            {
                continue;
            }

            foreach (string banned in forbiddenApis)
            {
                Assert.False(
                    trimmed.Equals(banned, StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals(banned + "A", StringComparison.OrdinalIgnoreCase) ||
                    trimmed.Equals(banned + "W", StringComparison.OrdinalIgnoreCase),
                    $"PhantomWin.Capture/NativeMethods.txt 禁止出现 {trimmed}");
            }
        }

        // 确认所有 Capture 源码不含 PrintWindow 自动降级或 WM_ACTIVATE / WM_SETFOCUS
        foreach (string csFile in Directory.GetFiles(Path.Combine(repoRoot, "src", "PhantomWin.Capture"), "*.cs"))
        {
            string code = File.ReadAllText(csFile);
            Assert.DoesNotContain("PrintWindow", code, StringComparison.Ordinal);
            Assert.DoesNotContain("WM_ACTIVATE", code, StringComparison.Ordinal);
            Assert.DoesNotContain("WM_SETFOCUS", code, StringComparison.Ordinal);
            Assert.DoesNotContain("RequestAccessAsync", code, StringComparison.Ordinal);
        }
    }
}
