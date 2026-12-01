using PhantomWin.Adapters.Win32Msg;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Geometry;
using PhantomWin.Core.Identity;
using Xunit;

namespace PhantomWin.Tests.Win32Msg;

[Collection(Win32MsgOffscreenCollection.Name)]
public sealed class V2ExtendedClickTests
{
    private const int IdBtnSubmit = 1001;
    private const int IdLblCount = 1007;

    [Fact]
    [Trait("Category", "RequiresInteractiveForegroundLock")]
    public async Task ClickAtFramePointExtended_AcceptsWpfAndElectron_AndKeepsForegroundAndCursorUntouched()
    {
        await using OffscreenWin32RawSession session = await OffscreenWin32RawSession.StartAsync("Win32Msg-V2Extended");
        ChildControlSnapshot submitBtn = session.FindControlById(IdBtnSubmit);
        FrameGeometry geometry = session.CaptureLiveFrameGeometry(frameId: "frame-v2-1", geometryVersion: 1);
        ScreenPx btnCenterScreen = session.GetControlCenterScreenPx(submitBtn.Hwnd);
        FramePx btnCenterFrame = CoordinateConverter.ScreenToFrame(btnCenterScreen, geometry);

        var dispatcher = new CoordinateClickDispatcher();
        var baseline = OffscreenWin32RawSession.CaptureDesktopBaseline();

        Win32MessageDispatchResult wpfClick = dispatcher.ClickAtFramePointExtended(
            WindowFramework.Wpf,
            submitBtn.Hwnd,
            geometry,
            expectedFrameId: "frame-v2-1",
            expectedGeometryVersion: 1,
            btnCenterFrame,
            expectedWindowIdentity: session.Identity);

        Assert.True(wpfClick.Success, wpfClick.Detail);
        Assert.Equal(ErrorCode.None, wpfClick.Error);
        Assert.True(wpfClick.Dispatched);
        Assert.True(wpfClick.Confirmed);
        Assert.Equal("count:1", session.ReadControlTextById(IdLblCount));

        Win32MessageDispatchResult electronClick = dispatcher.ClickAtFramePointExtended(
            WindowFramework.Electron,
            submitBtn.Hwnd,
            geometry,
            expectedFrameId: "frame-v2-1",
            expectedGeometryVersion: 1,
            btnCenterFrame,
            expectedWindowIdentity: session.Identity);

        Assert.True(electronClick.Success, electronClick.Detail);
        Assert.Equal(ErrorCode.None, electronClick.Error);
        Assert.Equal("count:2", session.ReadControlTextById(IdLblCount));

        var after = OffscreenWin32RawSession.CaptureDesktopBaseline();
        Assert.Equal(baseline.ForegroundHwnd, after.ForegroundHwnd);
        Assert.Equal(baseline.HCursor, after.HCursor);
        Assert.Equal(baseline.CursorX, after.CursorX);
        Assert.Equal(baseline.CursorY, after.CursorY);
    }

    [Fact]
    public async Task ClickAtFramePointExtended_RejectsStaleFrameMismatchedIdentityAndInvalidHwnd()
    {
        await using OffscreenWin32RawSession session = await OffscreenWin32RawSession.StartAsync("Win32Msg-V2Reject");
        ChildControlSnapshot submitBtn = session.FindControlById(IdBtnSubmit);
        FrameGeometry geometry = session.CaptureLiveFrameGeometry(frameId: "frame-v2-2", geometryVersion: 3);
        ScreenPx btnCenterScreen = session.GetControlCenterScreenPx(submitBtn.Hwnd);
        FramePx btnCenterFrame = CoordinateConverter.ScreenToFrame(btnCenterScreen, geometry);

        var dispatcher = new CoordinateClickDispatcher();

        Win32MessageDispatchResult staleFrame = dispatcher.ClickAtFramePointExtended(
            WindowFramework.Wpf,
            submitBtn.Hwnd,
            geometry,
            expectedFrameId: "frame-v2-wrong",
            expectedGeometryVersion: 3,
            btnCenterFrame,
            expectedWindowIdentity: session.Identity);
        Assert.False(staleFrame.Success);
        Assert.False(staleFrame.Dispatched);
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, staleFrame.Error);

        Win32MessageDispatchResult wrongIdentity = dispatcher.ClickAtFramePointExtended(
            WindowFramework.Wpf,
            submitBtn.Hwnd,
            geometry,
            expectedFrameId: "frame-v2-2",
            expectedGeometryVersion: 3,
            btnCenterFrame,
            expectedWindowIdentity: session.Identity with { Pid = session.Identity.Pid + 999999 });
        Assert.False(wrongIdentity.Success);
        Assert.False(wrongIdentity.Dispatched);
        Assert.Equal(ErrorCode.ERR_STALE_WINDOW, wrongIdentity.Error);

        Win32MessageDispatchResult invalidTarget = dispatcher.ClickAtFramePointExtended(
            WindowFramework.Wpf,
            targetHwnd: 0,
            geometry,
            expectedFrameId: "frame-v2-2",
            expectedGeometryVersion: 3,
            btnCenterFrame,
            expectedWindowIdentity: session.Identity);
        Assert.False(invalidTarget.Success);
        Assert.False(invalidTarget.Dispatched);
        Assert.Equal(ErrorCode.ERR_STALE_TARGET, invalidTarget.Error);
        Assert.Equal("count:0", session.ReadControlTextById(IdLblCount));
    }

    [Fact]
    public void ClickAtFramePointExtended_BlocksPasswordEditAndDisabledButtonWithoutDispatch()
    {
        using var host = new BackgroundUnshownRawControlsHost();

        WindowIdentity? identity = WindowIdentityResolver.ResolveIdentity(host.RootHwnd, hostEpoch: 1, generation: 1);
        Assert.NotNull(identity);

        ScreenRect extBounds = WindowIdentityResolver.GetExtendedFrameBounds(host.RootHwnd);
        ScreenPx clientOrigin = WindowIdentityResolver.GetClientOrigin(host.RootHwnd);
        DpiInfo dpiInfo = WindowIdentityResolver.GetDpiInfo(host.RootHwnd);

        var geometry = new FrameGeometry(
            FrameId: "frame-pwd-disabled",
            WindowRef: new WindowRef("w_pwd_disabled"),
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

        ScreenPx btnOrigin = WindowIdentityResolver.GetClientOrigin(host.DisabledButtonHwnd);
        FramePx btnFrame = CoordinateConverter.ScreenToFrame(new ScreenPx(btnOrigin.X + 8, btnOrigin.Y + 8), geometry);

        var dispatcher = new CoordinateClickDispatcher();

        Win32MessageDispatchResult pwdRes = dispatcher.ClickAtFramePointExtended(
            WindowFramework.Wpf,
            host.PasswordEditHwnd,
            geometry,
            expectedFrameId: "frame-pwd-disabled",
            expectedGeometryVersion: 1,
            pwdFrame,
            expectedWindowIdentity: identity!);
        Assert.False(pwdRes.Success);
        Assert.False(pwdRes.Dispatched);
        Assert.Equal(ErrorCode.ERR_SENSITIVE_TARGET, pwdRes.Error);

        Win32MessageDispatchResult disabledRes = dispatcher.ClickAtFramePointExtended(
            WindowFramework.Wpf,
            host.DisabledButtonHwnd,
            geometry,
            expectedFrameId: "frame-pwd-disabled",
            expectedGeometryVersion: 1,
            btnFrame,
            expectedWindowIdentity: identity!);
        Assert.False(disabledRes.Success);
        Assert.False(disabledRes.Dispatched);
        Assert.Equal(ErrorCode.ERR_ELEMENT_DISABLED, disabledRes.Error);
    }
}
