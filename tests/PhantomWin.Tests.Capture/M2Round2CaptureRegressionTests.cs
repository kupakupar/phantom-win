using PhantomWin.Capture;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Geometry;
using PhantomWin.Core.Identity;
using Xunit;

namespace PhantomWin.Tests.Capture;

[Collection("CaptureSequential")]
public sealed class M2Round2CaptureRegressionTests
{
    [Fact]
    public async Task FrameGeometryBuilder_InvalidateWindow_PreservesMonotonicGeometryVersion()
    {
        using var win = await OffscreenTestWindow.CreateAsync(title: "M2R2-MonotonicVersion");
        var builder = new FrameGeometryBuilder();
        var wref = new WindowRef("w_m2r2_ver");

        ScreenRect extBounds = WindowIdentityResolver.GetExtendedFrameBounds(win.Hwnd);
        ScreenPx clientOrigin = WindowIdentityResolver.GetClientOrigin(win.Hwnd);
        DpiInfo dpi = WindowIdentityResolver.GetDpiInfo(win.Hwnd);
        var size = new PixelSize(extBounds.Width, extBounds.Height);

        FrameGeometry g1 = builder.BuildFromSnapshot(
            win.Identity,
            wref,
            extBounds,
            clientOrigin,
            dpi,
            size,
            size,
            new FramePx(0, 0),
            scale: 1.0);
        Assert.Equal(1, g1.GeometryVersion);

        builder.InvalidateWindow(win.Identity.Hwnd, win.Identity.Generation);

        Assert.False(builder.TryValidateFrameFreshness(g1, win.Identity, out ErrorCode staleErr, out _));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, staleErr);

        FrameGeometry g2 = builder.BuildFromSnapshot(
            win.Identity,
            wref,
            extBounds,
            clientOrigin,
            dpi,
            size,
            size,
            new FramePx(0, 0),
            scale: 1.0);

        Assert.True(g2.GeometryVersion > g1.GeometryVersion, $"InvalidateWindow 后 GeometryVersion 不得回退重置: v1={g1.GeometryVersion}, v2={g2.GeometryVersion}");
        Assert.True(builder.TryValidateFrameFreshness(g2, win.Identity, out ErrorCode okErr, out _));
        Assert.Equal(ErrorCode.None, okErr);
    }

    [Fact]
    public async Task FrameGeometryBuilder_TryValidateFrameFreshness_RejectsHiddenWindowWithErrUnsupportedBackground()
    {
        using var win = await OffscreenTestWindow.CreateAsync(title: "M2R2-HiddenWindow");
        var builder = new FrameGeometryBuilder();
        var wref = new WindowRef("w_m2r2_hidden");

        ScreenRect extBounds = WindowIdentityResolver.GetExtendedFrameBounds(win.Hwnd);
        ScreenPx clientOrigin = WindowIdentityResolver.GetClientOrigin(win.Hwnd);
        DpiInfo dpi = WindowIdentityResolver.GetDpiInfo(win.Hwnd);
        var size = new PixelSize(extBounds.Width, extBounds.Height);

        FrameGeometry g1 = builder.BuildFromSnapshot(
            win.Identity,
            wref,
            extBounds,
            clientOrigin,
            dpi,
            size,
            size,
            new FramePx(0, 0),
            scale: 1.0);

        Assert.True(builder.TryValidateFrameFreshness(g1, win.Identity, out ErrorCode visibleErr, out _));
        Assert.Equal(ErrorCode.None, visibleErr);

        Assert.True(await win.SetVisibleAsync(false));
        await Task.Delay(30);

        Assert.False(builder.TryValidateFrameFreshness(g1, win.Identity, out ErrorCode hiddenErr, out _));
        Assert.Equal(ErrorCode.ERR_UNSUPPORTED_BACKGROUND, hiddenErr);
    }

    [Fact]
    public void FramePoolOwner_ResolveFrameCropForReadback_FullFrameAndSubThresholdAnamorphic_RejectsOver1PxDrift()
    {
        var extBounds = new ScreenRect(-2400, -2400, -1400, -1400); // 1000x1000
        var partialCrop = new ScreenRect(-2300, -2300, -1900, -1900); // 400x400

        // 1. 生产整帧路径 (cropRegion: null) 遇到 1000x960（旧 0.05 阈值差值仅 0.04，但 Y 轴误差达 40px）必须拒收
        CaptureOperationException fullFrameEx = Assert.Throws<CaptureOperationException>(
            () => FramePoolOwner.ResolveFrameCropForReadback(
                0x1001,
                extBounds,
                latestFrameWidth: 1000,
                latestFrameHeight: 960,
                latestTextureWidth: 1000,
                latestTextureHeight: 960,
                cropRegion: null));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, fullFrameEx.ErrorCode);

        // 2. 局部裁剪路径即使差值极小 (0.003 <= 0.05) 但投影误差 3px (> 1px) 同样必须拒收
        CaptureOperationException smallDriftEx = Assert.Throws<CaptureOperationException>(
            () => FramePoolOwner.ComputeCropBounds(
                extBounds,
                1000,
                997,
                partialCrop));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, smallDriftEx.ErrorCode);

        // 3. Codex P1-1 整帧离散反例：380x690 窗口 / 303x551 纹理在 y=549 处按 RoundAway 产生 2px 偏差 (689 vs 687) -> 必须拒收
        CaptureOperationException discreteFullFrameEx = Assert.Throws<CaptureOperationException>(
            () => FramePoolOwner.ResolveFrameCropForReadback(
                0x1002,
                new ScreenRect(0, 0, 380, 690),
                latestFrameWidth: 303,
                latestFrameHeight: 551,
                latestTextureWidth: 303,
                latestTextureHeight: 551,
                cropRegion: null));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, discreteFullFrameEx.ErrorCode);

        // 4. Codex P1-1 裁剪离散反例：400x405 窗口 / 500x505 纹理 + cropTop=326 叠加舍入误差超 1px -> 必须拒收
        CaptureOperationException discreteCropEx = Assert.Throws<CaptureOperationException>(
            () => FramePoolOwner.ResolveFrameCropForReadback(
                0x1003,
                new ScreenRect(0, 0, 400, 405),
                latestFrameWidth: 500,
                latestFrameHeight: 505,
                latestTextureWidth: 500,
                latestTextureHeight: 505,
                cropRegion: new ScreenRect(0, 326, 400, 405)));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, discreteCropEx.ErrorCode);

        // 5. Codex Round-5 P1-1 负屏幕坐标整帧反例：Top=-2400, 207x313 / 166x250 在 y=249 相对值仅差 1，但带入 -2400 后为 -2090 vs -2088 (2px) -> 必须拒收
        CaptureOperationException negFullFrameEx = Assert.Throws<CaptureOperationException>(
            () => FramePoolOwner.ResolveFrameCropForReadback(
                0x1004,
                new ScreenRect(0, -2400, 207, -2400 + 313),
                latestFrameWidth: 166,
                latestFrameHeight: 250,
                latestTextureWidth: 166,
                latestTextureHeight: 250,
                cropRegion: null));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, negFullFrameEx.ErrorCode);

        // 6. Codex Round-5 P1-1 负屏幕坐标裁剪反例：Top=-2400, 181x455 / 136x341 最底一行裁剪实际映射 -1946 vs -1948 (2px) -> 必须拒收
        CaptureOperationException negCropEx = Assert.Throws<CaptureOperationException>(
            () => FramePoolOwner.ResolveFrameCropForReadback(
                0x1005,
                new ScreenRect(0, -2400, 181, -2400 + 455),
                latestFrameWidth: 136,
                latestFrameHeight: 341,
                latestTextureWidth: 136,
                latestTextureHeight: 341,
                cropRegion: new ScreenRect(0, -2400 + 454, 181, -2400 + 455)));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, negCropEx.ErrorCode);

        // 7. 所有被放行的代表性样本（含正负屏幕坐标与 1.0x/1.5x 裁剪），逐像素循环验证实际 CoordinateConverter.FrameToScreen 与先加原点后舍入的真实双轴及整帧参考均 <= 1px
        AssertAllPixelsWithin1Px(new ScreenRect(-2400, -2400, -1400, -1400), 1000, 999, cropRegion: null);
        AssertAllPixelsWithin1Px(new ScreenRect(-2400, -2400, -1400, -1400), 999, 1000, cropRegion: null);
        AssertAllPixelsWithin1Px(new ScreenRect(-2400, -2400, -1800, -2000), 900, 601, cropRegion: null);
        AssertAllPixelsWithin1Px(new ScreenRect(120, 120, 720, 520), 600, 400, cropRegion: new ScreenRect(221, 243, 421, 419));
        AssertAllPixelsWithin1Px(new ScreenRect(120, 120, 720, 520), 900, 600, cropRegion: new ScreenRect(221, 243, 421, 419));
        AssertAllPixelsWithin1Px(new ScreenRect(-2400, -2400, -1800, -2000), 900, 600, cropRegion: new ScreenRect(-2299, -2277, -2099, -2101));
    }

    private static void AssertAllPixelsWithin1Px(ScreenRect extBounds, int fullW, int fullH, ScreenRect? cropRegion)
    {
        (int resolvedW, int resolvedH, FramePoolOwner.CropBounds crop) = FramePoolOwner.ResolveFrameCropForReadback(
            0x2001,
            extBounds,
            fullW,
            fullH,
            fullW,
            fullH,
            cropRegion);
        Assert.Equal(fullW, resolvedW);
        Assert.Equal(fullH, resolvedH);

        var geometry = new FrameGeometry(
            FrameId: "frame-p11-verify",
            WindowRef: new WindowRef("w_p11_verify"),
            GeometryVersion: 1,
            ExtFrameBounds: extBounds,
            ClientOrigin: new ScreenPx(extBounds.Left, extBounds.Top),
            ContentSize: new PixelSize(crop.Width, crop.Height),
            CropOrigin: crop.CropOrigin,
            Scale: crop.Scale,
            MonitorDpi: 96,
            SystemDpi: 96,
            TargetAwareness: DpiAwarenessKind.PerMonitorV2);

        double trueScaleX = (double)fullW / extBounds.Width;
        double trueScaleY = (double)fullH / extBounds.Height;

        static int RoundAway(double v) => (int)Math.Round(v, MidpointRounding.AwayFromZero);

        for (int dx = 0; dx <= crop.Width; dx++)
        {
            ScreenPx actual = CoordinateConverter.FrameToScreen(new FramePx(dx, 0), geometry);
            int dualAxisX = RoundAway(extBounds.Left + ((crop.SourceX + dx) / trueScaleX));
            int fullFrameX = RoundAway(extBounds.Left + ((crop.SourceX + dx) / geometry.Scale));
            Assert.InRange(Math.Abs(actual.X - dualAxisX), 0, 1);
            Assert.InRange(Math.Abs(actual.X - fullFrameX), 0, 1);
        }

        for (int dy = 0; dy <= crop.Height; dy++)
        {
            ScreenPx actual = CoordinateConverter.FrameToScreen(new FramePx(0, dy), geometry);
            int dualAxisY = RoundAway(extBounds.Top + ((crop.SourceY + dy) / trueScaleY));
            int fullFrameY = RoundAway(extBounds.Top + ((crop.SourceY + dy) / geometry.Scale));
            Assert.InRange(Math.Abs(actual.Y - dualAxisY), 0, 1);
            Assert.InRange(Math.Abs(actual.Y - fullFrameY), 0, 1);
        }
    }

    [Fact]
    public async Task StalenessDetector_And_GeometryBuilder_ContentHwndValidation_RejectsHiddenProtectedClosedOrSwappedContentWindow()
    {
        using var hostWin = await OffscreenTestWindow.CreateAsync(title: "M2R3-DualHost", x: -2400, y: -2400);
        using OffscreenTestWindow? contentWin1 = await OffscreenTestWindow.CreateAsync(title: "M2R3-DualContent", x: -2000, y: -2400);

        WindowIdentity dualIdentity = hostWin.Identity with
        {
            ContentHwnd = contentWin1.Hwnd,
            ContentPid = contentWin1.Identity.Pid
        };

        var detector = new StalenessDetector();
        var builder = new FrameGeometryBuilder();
        var wref = new WindowRef("w_m2r3_dual");

        Assert.True(StalenessDetector.TryValidateLiveWindowIdentity(dualIdentity, out ErrorCode initErr, out _));
        Assert.Equal(ErrorCode.None, initErr);
        detector.ValidateBeforeCapture(dualIdentity);

        ScreenRect ext = WindowIdentityResolver.GetExtendedFrameBounds(hostWin.Hwnd);
        ScreenPx clientOrigin = WindowIdentityResolver.GetClientOrigin(hostWin.Hwnd);
        DpiInfo dpi = WindowIdentityResolver.GetDpiInfo(hostWin.Hwnd);
        var size = new PixelSize(ext.Width, ext.Height);
        FrameGeometry g1 = builder.BuildFromSnapshot(dualIdentity, wref, ext, clientOrigin, dpi, size, size, new FramePx(0, 0), 1.0);
        Assert.True(builder.TryValidateFrameFreshness(g1, dualIdentity, out ErrorCode freshErr, out _));
        Assert.Equal(ErrorCode.None, freshErr);

        // 1. 仅隐藏 ContentHwnd（主窗口保持可见）-> ValidateBeforeCapture & TryValidateFrameFreshness 均拒收
        Assert.True(await contentWin1.SetVisibleAsync(false));
        await Task.Delay(30);
        CaptureOperationException hiddenCapEx = Assert.Throws<CaptureOperationException>(() => detector.ValidateBeforeCapture(dualIdentity));
        Assert.Equal(ErrorCode.ERR_UNSUPPORTED_BACKGROUND, hiddenCapEx.ErrorCode);
        Assert.False(builder.TryValidateFrameFreshness(g1, dualIdentity, out ErrorCode hiddenGeomErr, out _));
        Assert.Equal(ErrorCode.ERR_UNSUPPORTED_BACKGROUND, hiddenGeomErr);
        Assert.True(await contentWin1.SetVisibleAsync(true));
        await Task.Delay(30);

        // 2. 仅给 ContentHwnd 设置防截屏保护 -> 均拒收 ERR_CAPTURE_PROTECTED
        Assert.True(await contentWin1.SetDisplayAffinityAsync(OffscreenTestWindow.WdaExcludeFromCapture));
        CaptureOperationException protCapEx = Assert.Throws<CaptureOperationException>(() => detector.ValidateBeforeCapture(dualIdentity));
        Assert.Equal(ErrorCode.ERR_CAPTURE_PROTECTED, protCapEx.ErrorCode);
        Assert.False(builder.TryValidateFrameFreshness(g1, dualIdentity, out ErrorCode protGeomErr, out _));
        Assert.Equal(ErrorCode.ERR_CAPTURE_PROTECTED, protGeomErr);
        Assert.True(await contentWin1.SetDisplayAffinityAsync(OffscreenTestWindow.WdaNone));

        // 3. 关闭 ContentHwnd（主窗口仍存活可见）-> 拒绝 ERR_STALE_WINDOW
        contentWin1.Dispose();
        await Task.Delay(40);
        Assert.False(StalenessDetector.TryValidateLiveWindowIdentity(dualIdentity, out ErrorCode closedErr, out _));
        Assert.Equal(ErrorCode.ERR_STALE_WINDOW, closedErr);
        Assert.False(builder.TryValidateFrameFreshness(g1, dualIdentity, out ErrorCode closedGeomErr, out _));
        Assert.Equal(ErrorCode.ERR_STALE_WINDOW, closedGeomErr);
    }

    [Fact]
    public void FrameGeometryBuilder_PrunesDeadTrackedHighestVersionsAboveCapacity()
    {
        var builder = new FrameGeometryBuilder();
        var wref = new WindowRef("w_m2r3_cap");
        var ext = new ScreenRect(0, 0, 100, 100);
        var origin = new ScreenPx(0, 0);
        var dpi = new DpiInfo(96, 96, DpiAwarenessKind.PerMonitorV2);
        var size = new PixelSize(100, 100);

        for (int i = 1; i <= 4150; i++)
        {
            long syntheticHwnd = 0x7FFF_0000_0000L + i;
            var id = new WindowIdentity(1, "Default", 1234, 1, syntheticHwnd, 1, 1);
            _ = builder.BuildFromSnapshot(id, wref, ext, origin, dpi, size, size, new FramePx(0, 0), 1.0);
            builder.InvalidateWindow(syntheticHwnd, 1);
        }

        Assert.True(builder.TrackedHighestVersionCountForTest <= 4096, $"实际计数 {builder.TrackedHighestVersionCountForTest} 超出容量上限 4096");
    }
}
