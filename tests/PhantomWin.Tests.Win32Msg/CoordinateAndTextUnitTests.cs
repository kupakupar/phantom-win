using PhantomWin.Adapters.Win32Msg;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Geometry;
using Windows.Win32;
using Xunit;

namespace PhantomWin.Tests.Win32Msg;

public sealed class CoordinateAndTextUnitTests
{
    [Fact]
    public void TryDecomposeCodePoints_PreservesSurrogatePairsAndRejectsMalformedInput()
    {
        const string input = "后台测试🚀𠮷A";
        Assert.True(TextMessageSender.TryDecomposeCodePoints(input, out List<CodePointDeliveryUnit> units));
        Assert.Equal(7, units.Count);

        // '🚀' = U+1F680 -> D83D DE80
        Assert.True(units[4].IsSurrogatePair);
        Assert.Equal(0x1F680, units[4].Scalar.Value);
        Assert.Equal('\uD83D', units[4].HighOrBmpChar);
        Assert.Equal('\uDE80', units[4].LowSurrogate);

        // '𠮷' = U+20BB7 -> D842 DFB7
        Assert.True(units[5].IsSurrogatePair);
        Assert.Equal(0x20BB7, units[5].Scalar.Value);
        Assert.Equal('\uD842', units[5].HighOrBmpChar);
        Assert.Equal('\uDFB7', units[5].LowSurrogate);

        // 孤立代理项与 NUL 必须拒收
        Assert.False(TextMessageSender.TryDecomposeCodePoints("abc\uD83D", out _));
        Assert.False(TextMessageSender.TryDecomposeCodePoints("\uDE80abc", out _));
        Assert.False(TextMessageSender.TryDecomposeCodePoints("a\0b", out _));
    }

    [Fact]
    public void CoreTargetLogicalMapping_FullDpiAwarenessMatrixAndNegativeCoords_RoundTripsWithin1Px()
    {
        DpiAwarenessKind[] awarenessKinds =
        [
            DpiAwarenessKind.Unaware,
            DpiAwarenessKind.SystemAware,
            DpiAwarenessKind.PerMonitorV1,
            DpiAwarenessKind.PerMonitorV2
        ];
        int[] dpis = [96, 120, 144, 192];
        double[] scales = [1.0, 1.25, 1.5, 2.0];

        foreach (DpiAwarenessKind awareness in awarenessKinds)
        {
            foreach (int monitorDpi in dpis)
            {
                foreach (int systemDpi in dpis)
                {
                    foreach (double scale in scales)
                    {
                        var extBounds = new ScreenRect(-2400, -2400, -1880, -2000);
                        var clientOrigin = new ScreenPx(-2393, -2369); // 7px 扩展边框 + 31px 标题栏
                        var geometry = new FrameGeometry(
                            FrameId: "frame-matrix",
                            WindowRef: new WindowRef("w-matrix"),
                            GeometryVersion: 1,
                            ExtFrameBounds: extBounds,
                            ClientOrigin: clientOrigin,
                            ContentSize: new PixelSize(520, 400),
                            CropOrigin: new FramePx(0, 0),
                            Scale: scale,
                            MonitorDpi: monitorDpi,
                            SystemDpi: systemDpi,
                            TargetAwareness: awareness);

                        var framePt = new FramePx(120, 95);
                        TargetLogical logical = CoordinateClickDispatcher.MapFramePointToTargetLogical(framePt, geometry);

                        ScreenPx expectedScreen = CoordinateConverter.FrameToScreen(framePt, geometry);
                        ScreenPx roundTripScreen = CoordinateConverter.TargetLogicalToScreen(logical, geometry);
                        Assert.True(Math.Abs(roundTripScreen.X - expectedScreen.X) <= 1,
                            $"X 往返误差超 1px: awareness={awareness}, mon={monitorDpi}, sys={systemDpi}, scale={scale}");
                        Assert.True(Math.Abs(roundTripScreen.Y - expectedScreen.Y) <= 1,
                            $"Y 往返误差超 1px: awareness={awareness}, mon={monitorDpi}, sys={systemDpi}, scale={scale}");
                    }
                }
            }
        }
    }

    [Fact]
    public void FrameMetadataValidation_RejectsNullOrMismatchedFrameIdOrGeometryVersion_WithErrFrameStale()
    {
        var geometry = new FrameGeometry(
            FrameId: "frame-10",
            WindowRef: new WindowRef("w1"),
            GeometryVersion: 4,
            ExtFrameBounds: new ScreenRect(-2400, -2400, -1880, -2000),
            ClientOrigin: new ScreenPx(-2392, -2369),
            ContentSize: new PixelSize(520, 400),
            CropOrigin: new FramePx(0, 0),
            Scale: 1.0,
            MonitorDpi: 96,
            SystemDpi: 96,
            TargetAwareness: DpiAwarenessKind.PerMonitorV2);

        Assert.False(CoordinateClickDispatcher.TryValidateFrameMetadata(null, "frame-10", 4, out ErrorCode errNull, out _));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, errNull);

        Assert.False(CoordinateClickDispatcher.TryValidateFrameMetadata(geometry, "frame-9", 4, out ErrorCode errId, out _));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, errId);

        Assert.False(CoordinateClickDispatcher.TryValidateFrameMetadata(geometry, "frame-10", 3, out ErrorCode errVer, out _));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, errVer);

        Assert.False(CoordinateClickDispatcher.TryValidateFrameMetadata(geometry, "", 4, out ErrorCode errEmptyId, out _));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, errEmptyId);

        Assert.True(CoordinateClickDispatcher.TryValidateFrameMetadata(geometry, "frame-10", 4, out ErrorCode errOk, out _));
        Assert.Equal(ErrorCode.None, errOk);
    }

    [Fact]
    public void CursorSafetyProbe_BlocksCurrentForegroundWindowWithoutSendingOrMutatingForeground()
    {
        long currentFg = ((IntPtr)PInvoke.GetForegroundWindow()).ToInt64();
        if (currentFg == 0)
        {
            return;
        }

        CursorSafetyReport report = CursorSafetyProbe.ProbeBeforeDispatch(currentFg, currentFg);
        Assert.False(report.IsSafe);
        Assert.True(report.TargetIsForegroundThread);
    }

    [Fact]
    public void CursorSafetyProbe_EvaluatePreAndPostDispatch_DetectsAllPollutionAndUnsafeStates()
    {
        CursorSafetyReport safePre = CursorSafetyProbe.EvaluatePreDispatchSafety(
            baselineForegroundHwnd: 0x1000,
            fgTid: 100,
            targetTid: 200,
            targetIsForegroundThread: false,
            physicalCursorInsideTarget: false,
            foregroundHasCapture: false,
            targetHasCapture: false,
            targetInMenuMode: false,
            hasCursorInfo: true,
            baselineHCursor: 0xABCD,
            hasCursorPos: true,
            cursorX: 500,
            cursorY: 500,
            targetClassHCursor: 0xEF01);
        Assert.True(safePre.IsSafe);

        // 1. 投递前阻断分支：目标即前台线程、鼠标位于目标区、抓捕冲突、菜单模式
        Assert.False(CursorSafetyProbe.EvaluatePreDispatchSafety(
            0x1000, 100, 100, true, false, false, false, false, true, 0xABCD, true, 500, 500, 0xEF01).IsSafe);
        Assert.False(CursorSafetyProbe.EvaluatePreDispatchSafety(
            0x1000, 100, 200, false, true, false, false, false, true, 0xABCD, true, 500, 500, 0xEF01).IsSafe);
        Assert.False(CursorSafetyProbe.EvaluatePreDispatchSafety(
            0x1000, 100, 200, false, false, true, false, false, true, 0xABCD, true, 500, 500, 0xEF01).IsSafe);
        Assert.False(CursorSafetyProbe.EvaluatePreDispatchSafety(
            0x1000, 100, 200, false, false, false, true, false, true, 0xABCD, true, 500, 500, 0xEF01).IsSafe);
        Assert.False(CursorSafetyProbe.EvaluatePreDispatchSafety(
            0x1000, 100, 200, false, false, false, false, true, true, 0xABCD, true, 500, 500, 0xEF01).IsSafe);

        // 2. 投递后污染检出：全局 hCursor 变更、前台变更、光标位移
        CursorSafetyReport cleanPost = CursorSafetyProbe.EvaluatePostDispatchSafety(
            safePre, 0x1000, true, 0xABCD, true, 500, 500);
        Assert.True(cleanPost.IsSafe);
        Assert.False(cleanPost.HCursorChanged);
        Assert.False(cleanPost.ForegroundChanged);
        Assert.False(cleanPost.CursorMoved);

        CursorSafetyReport hCursorPolluted = CursorSafetyProbe.EvaluatePostDispatchSafety(
            safePre, 0x1000, true, 0x9999, true, 500, 500);
        Assert.False(hCursorPolluted.IsSafe);
        Assert.True(hCursorPolluted.HCursorChanged);

        CursorSafetyReport fgPolluted = CursorSafetyProbe.EvaluatePostDispatchSafety(
            safePre, 0x2000, true, 0xABCD, true, 500, 500);
        Assert.False(fgPolluted.IsSafe);
        Assert.True(fgPolluted.ForegroundChanged);

        CursorSafetyReport movedPolluted = CursorSafetyProbe.EvaluatePostDispatchSafety(
            safePre, 0x1000, true, 0xABCD, true, 505, 500);
        Assert.False(movedPolluted.IsSafe);
        Assert.True(movedPolluted.CursorMoved);
    }
}
