using PhantomWin.Adapters.Win32Msg;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Geometry;
using PhantomWin.Core.Identity;
using Xunit;

namespace PhantomWin.Tests.Win32Msg;

[Collection(Win32MsgOffscreenCollection.Name)]
public sealed class V4ExtendedBackgroundActionsTests
{
    private const int IdBtnSubmit = 1001;
    private const int IdTxtInput = 1002;

    [Theory]
    [InlineData(0, -360, 0xFE980000u)]
    [InlineData(0, 240, 0x00F00000u)]
    [InlineData(0x0008, -120, 0xFF880008u)]
    public void PackWheelWParamValue_EncodesSignedWheelDeltaAndKeyState(ushort keyState, int wheelDelta, uint expected)
    {
        uint actual = ExtendedBackgroundInputDispatcher.PackWheelWParamValue(keyState, wheelDelta);
        Assert.Equal(expected, actual);
    }

    [Fact]
    [Trait("Category", "RequiresInteractiveForegroundLock")]
    public async Task DispatchAtFramePoint_HoverRightMiddleDoubleClickWheelAndDrag_KeepForegroundAndCursorUntouched()
    {
        await using OffscreenWin32RawSession session = await OffscreenWin32RawSession.StartAsync("Win32Msg-V4BgActions");
        ChildControlSnapshot inputEdit = session.FindControlById(IdTxtInput);
        ChildControlSnapshot submitBtn = session.FindControlById(IdBtnSubmit);
        FrameGeometry geometry = session.CaptureLiveFrameGeometry(frameId: "frame-v4-1", geometryVersion: 1);

        ScreenPx btnCenter = session.GetControlCenterScreenPx(submitBtn.Hwnd);
        FramePx btnFrame = CoordinateConverter.ScreenToFrame(btnCenter, geometry);
        ScreenPx editCenter = session.GetControlCenterScreenPx(inputEdit.Hwnd);
        FramePx editStartFrame = CoordinateConverter.ScreenToFrame(new ScreenPx(editCenter.X - 20, editCenter.Y), geometry);
        FramePx editEndFrame = CoordinateConverter.ScreenToFrame(new ScreenPx(editCenter.X + 20, editCenter.Y), geometry);

        var dispatcher = new ExtendedBackgroundInputDispatcher();
        var baseline = OffscreenWin32RawSession.CaptureDesktopBaseline();

        Win32MessageDispatchResult hoverRes = dispatcher.DispatchAtFramePoint(
            ActionKind.Hover, WindowFramework.Wpf, submitBtn.Hwnd, geometry, "frame-v4-1", 1, btnFrame, session.Identity);
        Assert.True(hoverRes.Success, hoverRes.Detail);

        Win32MessageDispatchResult rightRes = dispatcher.DispatchAtFramePoint(
            ActionKind.RightClick, WindowFramework.Wpf, submitBtn.Hwnd, geometry, "frame-v4-1", 1, btnFrame, session.Identity);
        Assert.True(rightRes.Success, rightRes.Detail);

        Win32MessageDispatchResult middleRes = dispatcher.DispatchAtFramePoint(
            ActionKind.MiddleClick, WindowFramework.Wpf, submitBtn.Hwnd, geometry, "frame-v4-1", 1, btnFrame, session.Identity);
        Assert.True(middleRes.Success, middleRes.Detail);

        Win32MessageDispatchResult dblRes = dispatcher.DispatchAtFramePoint(
            ActionKind.DoubleClick, WindowFramework.Electron, submitBtn.Hwnd, geometry, "frame-v4-1", 1, btnFrame, session.Identity);
        Assert.True(dblRes.Success, dblRes.Detail);

        Win32MessageDispatchResult wheelRes = dispatcher.DispatchAtFramePoint(
            ActionKind.ScrollWheel, WindowFramework.Electron, inputEdit.Hwnd, geometry, "frame-v4-1", 1, editStartFrame, session.Identity,
            wheelDeltaY: -3, wheelDeltaX: 1);
        Assert.True(wheelRes.Success, wheelRes.Detail);

        Win32MessageDispatchResult dragRes = dispatcher.DispatchAtFramePoint(
            ActionKind.Drag, WindowFramework.Wpf, inputEdit.Hwnd, geometry, "frame-v4-1", 1, editStartFrame, session.Identity,
            endFramePoint: editEndFrame, dragSteps: 4, dragDurationMs: 20);
        Assert.True(dragRes.Success, dragRes.Detail);

        var after = OffscreenWin32RawSession.CaptureDesktopBaseline();
        Assert.Equal(baseline.ForegroundHwnd, after.ForegroundHwnd);
        Assert.Equal(baseline.HCursor, after.HCursor);
        Assert.Equal(baseline.CursorX, after.CursorX);
        Assert.Equal(baseline.CursorY, after.CursorY);
    }

    [Fact]
    public void DispatchAtFramePoint_RejectsPasswordControlAndMissingWheelOrDragArgs()
    {
        using var host = new BackgroundUnshownRawControlsHost();
        WindowIdentity? identity = WindowIdentityResolver.ResolveIdentity(host.RootHwnd, hostEpoch: 1, generation: 1);
        Assert.NotNull(identity);

        ScreenRect extBounds = WindowIdentityResolver.GetExtendedFrameBounds(host.RootHwnd);
        ScreenPx clientOrigin = WindowIdentityResolver.GetClientOrigin(host.RootHwnd);
        DpiInfo dpiInfo = WindowIdentityResolver.GetDpiInfo(host.RootHwnd);

        var geometry = new FrameGeometry(
            FrameId: "frame-v4-pwd",
            WindowRef: new WindowRef("w_v4_pwd"),
            GeometryVersion: 1,
            ExtFrameBounds: extBounds,
            ClientOrigin: clientOrigin,
            ContentSize: new PixelSize(extBounds.Width, extBounds.Height),
            CropOrigin: new FramePx(0, 0),
            Scale: 1.0,
            MonitorDpi: dpiInfo.MonitorDpi,
            SystemDpi: dpiInfo.SystemDpi,
            TargetAwareness: dpiInfo.Awareness);

        ScreenPx pwdOrigin = WindowIdentityResolver.GetClientOrigin(host.PasswordEditHwnd);
        FramePx pwdFrame = CoordinateConverter.ScreenToFrame(new ScreenPx(pwdOrigin.X + 8, pwdOrigin.Y + 8), geometry);

        var dispatcher = new ExtendedBackgroundInputDispatcher();

        Win32MessageDispatchResult pwdRes = dispatcher.DispatchAtFramePoint(
            ActionKind.RightClick, WindowFramework.Wpf, host.PasswordEditHwnd, geometry, "frame-v4-pwd", 1, pwdFrame, identity!);
        Assert.False(pwdRes.Success);
        Assert.False(pwdRes.Dispatched);
        Assert.Equal(ErrorCode.ERR_SENSITIVE_TARGET, pwdRes.Error);

        Win32MessageDispatchResult zeroWheel = dispatcher.DispatchAtFramePoint(
            ActionKind.ScrollWheel, WindowFramework.Wpf, host.PasswordEditHwnd, geometry, "frame-v4-pwd", 1, pwdFrame, identity!,
            wheelDeltaY: 0, wheelDeltaX: 0);
        Assert.False(zeroWheel.Success);
        Assert.Equal(ErrorCode.ERR_INVALID_ARGUMENT, zeroWheel.Error);

        Win32MessageDispatchResult noEndDrag = dispatcher.DispatchAtFramePoint(
            ActionKind.Drag, WindowFramework.Wpf, host.PasswordEditHwnd, geometry, "frame-v4-pwd", 1, pwdFrame, identity!,
            endFramePoint: null);
        Assert.False(noEndDrag.Success);
        Assert.Equal(ErrorCode.ERR_INVALID_ARGUMENT, noEndDrag.Error);
    }
}
