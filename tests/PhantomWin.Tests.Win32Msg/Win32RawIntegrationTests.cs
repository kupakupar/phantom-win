using PhantomWin.Adapters.Win32Msg;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Geometry;
using Xunit;
using Xunit.Abstractions;

namespace PhantomWin.Tests.Win32Msg;

[Collection(Win32MsgOffscreenCollection.Name)]
public sealed class Win32RawIntegrationTests(ITestOutputHelper output)
{
    private const int IdBtnSubmit = 1001;
    private const int IdEditInput = 1002;
    private const int IdCmbOptions = 1004;
    private const int IdLstItems = 1005;
    private const int IdLblCount = 1007;

    [Fact]
    public async Task OffscreenWin32Raw_AllowlistRejectsNonEditButtonControls_AndWrongControlKinds()
    {
        await using OffscreenWin32RawSession session = await OffscreenWin32RawSession.StartAsync("Win32Msg-Allowlist");
        IReadOnlyList<ChildControlSnapshot> children = session.EnumerateChildControls();

        ChildControlSnapshot edit = children.First(c => c.ControlId == IdEditInput);
        ChildControlSnapshot btn = children.First(c => c.ControlId == IdBtnSubmit);
        ChildControlSnapshot label = children.First(c => c.ControlId == IdLblCount);
        ChildControlSnapshot combo = children.First(c => c.ControlId == IdCmbOptions);
        ChildControlSnapshot list = children.First(c => c.ControlId == IdLstItems);

        Assert.True(Win32MessageAllowlist.Validate(WindowFramework.Win32Raw, edit.Hwnd, Win32ControlKind.Edit, session.Identity).Allowed);
        Assert.True(Win32MessageAllowlist.Validate(WindowFramework.Win32Raw, btn.Hwnd, Win32ControlKind.Button, session.Identity).Allowed);

        foreach (long nonAllowed in new[] { session.MainHwnd, label.Hwnd, combo.Hwnd, list.Hwnd })
        {
            Win32AllowlistDecision res = Win32MessageAllowlist.Validate(WindowFramework.Win32Raw, nonAllowed, expectedWindowIdentity: session.Identity);
            Assert.False(res.Allowed);
            Assert.Equal(ErrorCode.ERR_UNSUPPORTED_BACKGROUND, res.Error);
        }

        var textSender = new TextMessageSender();
        Win32MessageDispatchResult btnToText = textSender.SendText(WindowFramework.Win32Raw, btn.Hwnd, "should-reject");
        Assert.False(btnToText.Success);
        Assert.False(btnToText.Dispatched);
        Assert.Equal(ErrorCode.ERR_PATTERN_UNAVAILABLE, btnToText.Error);

        var btnSender = new ButtonAndCommandSender();
        Win32MessageDispatchResult editToBtn = btnSender.ClickOrNotify(WindowFramework.Win32Raw, edit.Hwnd);
        Assert.False(editToBtn.Success);
        Assert.False(editToBtn.Dispatched);
        Assert.Equal(ErrorCode.ERR_PATTERN_UNAVAILABLE, editToBtn.Error);
    }

    [Fact]
    public async Task OffscreenWin32Raw_TextMessageSender_EmReplaceSelAndWmChar_WriteChineseAndEmojiWithoutSideEffects()
    {
        await using OffscreenWin32RawSession session = await OffscreenWin32RawSession.StartAsync("Win32Msg-Text");
        ChildControlSnapshot edit = session.FindControlById(IdEditInput);
        var sender = new TextMessageSender();

        var baseline = OffscreenWin32RawSession.CaptureDesktopBaseline();

        const string emText = "后台测试🚀𠮷-EM";
        Win32MessageDispatchResult emResult = sender.SendText(
            WindowFramework.Win32Raw,
            edit.Hwnd,
            emText,
            TextDeliveryMode.EmReplaceSel,
            replaceAll: true,
            expectedWindowIdentity: session.Identity);

        Assert.True(emResult.Success, emResult.Detail);
        Assert.Equal(ErrorCode.None, emResult.Error);
        Assert.True(emResult.Dispatched);
        Assert.True(emResult.Confirmed);
        Assert.Equal(emText, emResult.ReadbackText);
        Assert.Equal(emText, session.ReadControlTextById(IdEditInput));

        const string charText = "中文输入🚀𠮷-Char";
        Win32MessageDispatchResult charResult = sender.SendText(
            WindowFramework.Win32Raw,
            edit.Hwnd,
            charText,
            TextDeliveryMode.WmChar,
            replaceAll: true,
            expectedWindowIdentity: session.Identity);

        Assert.True(charResult.Success, charResult.Detail);
        Assert.Equal(ErrorCode.None, charResult.Error);
        Assert.True(charResult.Dispatched);
        Assert.True(charResult.Confirmed);
        Assert.Equal(charText, charResult.ReadbackText);
        Assert.Equal(charText, session.ReadControlTextById(IdEditInput));

        // 验证空串清空与 replaceAll=false 增量投递
        Win32MessageDispatchResult clearRes = sender.SendText(
            WindowFramework.Win32Raw,
            edit.Hwnd,
            string.Empty,
            TextDeliveryMode.EmReplaceSel,
            replaceAll: true,
            expectedWindowIdentity: session.Identity);
        Assert.True(clearRes.Success);
        Assert.Equal(string.Empty, session.ReadControlTextById(IdEditInput));

        Win32MessageDispatchResult part1 = sender.SendText(
            WindowFramework.Win32Raw,
            edit.Hwnd,
            "前缀",
            TextDeliveryMode.EmReplaceSel,
            replaceAll: true,
            expectedWindowIdentity: session.Identity);
        Assert.True(part1.Success);

        Win32MessageDispatchResult part2 = sender.SendText(
            WindowFramework.Win32Raw,
            edit.Hwnd,
            "-追加🚀",
            TextDeliveryMode.WmChar,
            replaceAll: false,
            expectedWindowIdentity: session.Identity);
        Assert.True(part2.Success);
        Assert.Equal("前缀-追加🚀", session.ReadControlTextById(IdEditInput));

        var after = OffscreenWin32RawSession.CaptureDesktopBaseline();
        Assert.Equal(baseline.ForegroundHwnd, after.ForegroundHwnd);
        Assert.Equal(baseline.HCursor, after.HCursor);
        Assert.Equal(baseline.CursorX, after.CursorX);
        Assert.Equal(baseline.CursorY, after.CursorY);

        output.WriteLine($"[Text] EM_REPLACESEL='{emResult.ReadbackText}', WM_CHAR='{charResult.ReadbackText}', fg=0x{after.ForegroundHwnd:X}, hCursor=0x{after.HCursor:X}");
    }

    [Fact]
    [Trait("Category", "RequiresInteractiveForegroundLock")]
    public async Task OffscreenWin32Raw_ButtonAndCommandSender_BmClickAndWmCommand_IncrementClickCount()
    {
        await using OffscreenWin32RawSession session = await OffscreenWin32RawSession.StartAsync("Win32Msg-Button");
        ChildControlSnapshot submitBtn = session.FindControlById(IdBtnSubmit);
        var btnSender = new ButtonAndCommandSender();

        Assert.Equal("count:0", session.ReadControlTextById(IdLblCount));
        var baseline = OffscreenWin32RawSession.CaptureDesktopBaseline();

        Win32MessageDispatchResult bmResult = btnSender.ClickOrNotify(
            WindowFramework.Win32Raw,
            submitBtn.Hwnd,
            ButtonDeliveryMode.BmClick,
            expectedWindowIdentity: session.Identity);

        Assert.True(bmResult.Success, bmResult.Detail);
        Assert.True(bmResult.Dispatched);
        Assert.Equal("count:1", session.ReadControlTextById(IdLblCount));

        Win32MessageDispatchResult cmdResult = btnSender.ClickOrNotify(
            WindowFramework.Win32Raw,
            submitBtn.Hwnd,
            ButtonDeliveryMode.WmCommand,
            expectedWindowIdentity: session.Identity);

        Assert.True(cmdResult.Success, cmdResult.Detail);
        Assert.True(cmdResult.Dispatched);
        Assert.Equal("count:2", session.ReadControlTextById(IdLblCount));

        // 显式指定非法父窗口或无效控件 ID 必须安全拒收且零派发
        Win32MessageDispatchResult badParentRes = btnSender.ClickOrNotify(
            WindowFramework.Win32Raw,
            submitBtn.Hwnd,
            ButtonDeliveryMode.WmCommand,
            explicitParentHwnd: 0xDEAD,
            expectedWindowIdentity: session.Identity);
        Assert.False(badParentRes.Success);
        Assert.False(badParentRes.Dispatched);
        Assert.Equal(ErrorCode.ERR_STALE_WINDOW, badParentRes.Error);

        Win32MessageDispatchResult badIdRes = btnSender.ClickOrNotify(
            WindowFramework.Win32Raw,
            submitBtn.Hwnd,
            ButtonDeliveryMode.WmCommand,
            explicitControlId: 0,
            expectedWindowIdentity: session.Identity);
        Assert.False(badIdRes.Success);
        Assert.False(badIdRes.Dispatched);
        Assert.Equal(ErrorCode.ERR_INVALID_ARGUMENT, badIdRes.Error);
        Assert.Equal("count:2", session.ReadControlTextById(IdLblCount));

        var after = OffscreenWin32RawSession.CaptureDesktopBaseline();
        Assert.Equal(baseline.ForegroundHwnd, after.ForegroundHwnd);
        Assert.Equal(baseline.HCursor, after.HCursor);
        Assert.Equal(baseline.CursorX, after.CursorX);
        Assert.Equal(baseline.CursorY, after.CursorY);

        output.WriteLine($"[Button] BM_CLICK + WM_COMMAND count={session.ReadControlTextById(IdLblCount)}, fgUnchanged={baseline.ForegroundHwnd == after.ForegroundHwnd}");
    }

    [Fact]
    [Trait("Category", "RequiresInteractiveForegroundLock")]
    public async Task OffscreenWin32Raw_CoordinateClickDispatcher_VerifiesLiveGeometry_ProbesCursor_AndClicksButton()
    {
        await using OffscreenWin32RawSession session = await OffscreenWin32RawSession.StartAsync("Win32Msg-Coord");
        ChildControlSnapshot submitBtn = session.FindControlById(IdBtnSubmit);
        FrameGeometry geometry = session.CaptureLiveFrameGeometry(frameId: "frame-live-1", geometryVersion: 1);
        ScreenPx btnCenterScreen = session.GetControlCenterScreenPx(submitBtn.Hwnd);
        FramePx btnCenterFrame = CoordinateConverter.ScreenToFrame(btnCenterScreen, geometry);

        var dispatcher = new CoordinateClickDispatcher();

        // 1. 过期 frameId / geometryVersion / 错位 ExtFrameBounds 必须返回 ERR_FRAME_STALE 且零派发
        Win32MessageDispatchResult staleIdRes = dispatcher.ClickAtFramePoint(
            WindowFramework.Win32Raw,
            submitBtn.Hwnd,
            geometry,
            expectedFrameId: "frame-old",
            expectedGeometryVersion: 1,
            btnCenterFrame,
            expectedWindowIdentity: session.Identity);
        Assert.False(staleIdRes.Success);
        Assert.False(staleIdRes.Dispatched);
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, staleIdRes.Error);

        Win32MessageDispatchResult staleVerRes = dispatcher.ClickAtFramePoint(
            WindowFramework.Win32Raw,
            submitBtn.Hwnd,
            geometry,
            expectedFrameId: "frame-live-1",
            expectedGeometryVersion: 2,
            btnCenterFrame,
            expectedWindowIdentity: session.Identity);
        Assert.False(staleVerRes.Success);
        Assert.False(staleVerRes.Dispatched);
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, staleVerRes.Error);

        FrameGeometry shiftedBounds = geometry with
        {
            ExtFrameBounds = new ScreenRect(
                geometry.ExtFrameBounds.Left + 10,
                geometry.ExtFrameBounds.Top,
                geometry.ExtFrameBounds.Right + 10,
                geometry.ExtFrameBounds.Bottom)
        };
        Win32MessageDispatchResult staleBoundsRes = dispatcher.ClickAtScreenPoint(
            WindowFramework.Win32Raw,
            submitBtn.Hwnd,
            shiftedBounds,
            expectedFrameId: "frame-live-1",
            expectedGeometryVersion: 1,
            btnCenterScreen,
            expectedWindowIdentity: session.Identity);
        Assert.False(staleBoundsRes.Success);
        Assert.False(staleBoundsRes.Dispatched);
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, staleBoundsRes.Error);
        Assert.Equal("count:0", session.ReadControlTextById(IdLblCount));

        // 2. 有效几何 + 光标安全探针 + WM_SETCURSOR + 鼠标点击闭环
        Win32MessageDispatchResult clickRes = dispatcher.ClickAtFramePoint(
            WindowFramework.Win32Raw,
            submitBtn.Hwnd,
            geometry,
            expectedFrameId: "frame-live-1",
            expectedGeometryVersion: 1,
            btnCenterFrame,
            sendSetCursor: true,
            expectedWindowIdentity: session.Identity);

        Assert.True(clickRes.Success, clickRes.Detail);
        Assert.Equal(ErrorCode.None, clickRes.Error);
        Assert.True(clickRes.Dispatched);
        Assert.True(clickRes.Confirmed);
        Assert.NotNull(clickRes.DispatchedLogicalPoint);
        Assert.NotNull(clickRes.CursorProbe);
        Assert.True(clickRes.CursorProbe!.IsSafe);
        Assert.False(clickRes.CursorProbe.HCursorChanged);
        Assert.False(clickRes.CursorProbe.ForegroundChanged);
        Assert.False(clickRes.CursorProbe.CursorMoved);
        Assert.Equal("count:1", session.ReadControlTextById(IdLblCount));

        // 3. 验证 ClickAtWindowClientPoint 与 ClickAtScreenPoint 同样准确命中按钮
        ClientPx btnClientPt = CoordinateConverter.ScreenToClient(btnCenterScreen, geometry);
        Win32MessageDispatchResult clientClickRes = dispatcher.ClickAtWindowClientPoint(
            WindowFramework.Win32Raw,
            submitBtn.Hwnd,
            geometry,
            expectedFrameId: "frame-live-1",
            expectedGeometryVersion: 1,
            btnClientPt,
            sendSetCursor: true,
            expectedWindowIdentity: session.Identity);
        Assert.True(clientClickRes.Success, clientClickRes.Detail);
        Assert.Equal("count:2", session.ReadControlTextById(IdLblCount));

        Win32MessageDispatchResult screenClickRes = dispatcher.ClickAtScreenPoint(
            WindowFramework.Win32Raw,
            submitBtn.Hwnd,
            geometry,
            expectedFrameId: "frame-live-1",
            expectedGeometryVersion: 1,
            btnCenterScreen,
            sendSetCursor: true,
            expectedWindowIdentity: session.Identity);
        Assert.True(screenClickRes.Success, screenClickRes.Detail);
        Assert.Equal("count:3", session.ReadControlTextById(IdLblCount));

        output.WriteLine($"[CoordClick] Frame={btnCenterFrame} -> Logical={clickRes.DispatchedLogicalPoint}, count={session.ReadControlTextById(IdLblCount)}, {clickRes.CursorProbe.Detail}");
    }

    [Fact]
    public async Task MinimizedWin32Raw_CoordinateClickRejectsWithErrFrameStale()
    {
        await using OffscreenWin32RawSession session = await OffscreenWin32RawSession.StartAsync(
            "Win32Msg-MinStale",
            state: "minimized",
            bounds: "-2400,-2400,520,400");

        ChildControlSnapshot submitBtn = session.FindControlById(IdBtnSubmit);
        FrameGeometry staleGeometry = new(
            FrameId: "frame-before-min",
            WindowRef: new WindowRef("w-min"),
            GeometryVersion: 1,
            ExtFrameBounds: new ScreenRect(-2400, -2400, -1880, -2000),
            ClientOrigin: new ScreenPx(-2392, -2369),
            ContentSize: new PixelSize(520, 400),
            CropOrigin: new FramePx(0, 0),
            Scale: 1.0,
            MonitorDpi: 96,
            SystemDpi: 96,
            TargetAwareness: DpiAwarenessKind.PerMonitorV2);

        var dispatcher = new CoordinateClickDispatcher();
        Win32MessageDispatchResult res = dispatcher.ClickAtFramePoint(
            WindowFramework.Win32Raw,
            submitBtn.Hwnd,
            staleGeometry,
            expectedFrameId: "frame-before-min",
            expectedGeometryVersion: 1,
            new FramePx(60, 40),
            expectedWindowIdentity: session.Identity);

        Assert.False(res.Success);
        Assert.False(res.Dispatched);
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, res.Error);
    }

    [Fact]
    public void HiddenRawControls_DisabledPasswordAndReadOnly_AreRejectedSafely()
    {
        using var host = new BackgroundUnshownRawControlsHost();
        var textSender = new TextMessageSender();
        var btnSender = new ButtonAndCommandSender();

        Win32MessageDispatchResult disabledEditRes = textSender.SendText(WindowFramework.Win32Raw, host.DisabledEditHwnd, "abc");
        Assert.False(disabledEditRes.Success);
        Assert.False(disabledEditRes.Dispatched);
        Assert.Equal(ErrorCode.ERR_ELEMENT_DISABLED, disabledEditRes.Error);

        Win32MessageDispatchResult pwdEditRes = textSender.SendText(WindowFramework.Win32Raw, host.PasswordEditHwnd, "abc");
        Assert.False(pwdEditRes.Success);
        Assert.False(pwdEditRes.Dispatched);
        Assert.Equal(ErrorCode.ERR_SENSITIVE_TARGET, pwdEditRes.Error);

        Win32MessageDispatchResult roEditRes = textSender.SendText(WindowFramework.Win32Raw, host.ReadOnlyEditHwnd, "abc");
        Assert.False(roEditRes.Success);
        Assert.False(roEditRes.Dispatched);
        Assert.Equal(ErrorCode.ERR_PATTERN_UNAVAILABLE, roEditRes.Error);

        Win32MessageDispatchResult disabledBtnRes = btnSender.ClickOrNotify(WindowFramework.Win32Raw, host.DisabledButtonHwnd);
        Assert.False(disabledBtnRes.Success);
        Assert.False(disabledBtnRes.Dispatched);
        Assert.Equal(ErrorCode.ERR_ELEMENT_DISABLED, disabledBtnRes.Error);
    }

    [Fact]
    public void OffscreenZOrderHierarchy_EnforcesOcclusionGroupBoxAncestorEnablementAndClipping()
    {
        var baseline = OffscreenWin32RawSession.CaptureDesktopBaseline();
        using var host = new OffscreenVisibleWin32ZOrderHost();

        ScreenPx Pt(int x, int y) => new(host.RootOriginScreen.X + x, host.RootOriginScreen.Y + y);

        // 1. BS_GROUPBOX 必须被穿透并命中内部 BUTTON
        PhantomWin.Core.Identity.WindowIdentityResolver.Win32ChildControlInfo? groupInner =
            PhantomWin.Core.Identity.WindowIdentityResolver.FindDeepestAllowedWin32ChildAtScreenPoint(host.RootHwnd, Pt(65, 50));
        Assert.NotNull(groupInner);
        Assert.Equal(host.GroupInnerButtonHwnd, groupInner!.Hwnd);

        // 2. 不透明 STATIC 遮挡 BUTTON 左半边 -> 左半边返回 null，右半边未遮挡命中 BUTTON
        Assert.Null(PhantomWin.Core.Identity.WindowIdentityResolver.FindDeepestAllowedWin32ChildAtScreenPoint(host.RootHwnd, Pt(45, 135)));
        PhantomWin.Core.Identity.WindowIdentityResolver.Win32ChildControlInfo? exposed =
            PhantomWin.Core.Identity.WindowIdentityResolver.FindDeepestAllowedWin32ChildAtScreenPoint(host.RootHwnd, Pt(135, 135));
        Assert.NotNull(exposed);
        Assert.Equal(host.PartiallyOccludedButtonHwnd, exposed!.Hwnd);

        // 3. 大面积上层 BUTTON 覆盖小面积下层 BUTTON -> 必须按 Z-order 返回上层大按钮
        PhantomWin.Core.Identity.WindowIdentityResolver.Win32ChildControlInfo? topBtn =
            PhantomWin.Core.Identity.WindowIdentityResolver.FindDeepestAllowedWin32ChildAtScreenPoint(host.RootHwnd, Pt(295, 50));
        Assert.NotNull(topBtn);
        Assert.Equal(host.LargeUpperButtonHwnd, topBtn!.Hwnd);

        // 4. 禁用父容器内的子 BUTTON -> 识别为 IsEnabled=false 且 Win32MessageAllowlist 必须拒收 ERR_ELEMENT_DISABLED
        PhantomWin.Core.Identity.WindowIdentityResolver.Win32ChildControlInfo? disabledChild =
            PhantomWin.Core.Identity.WindowIdentityResolver.FindDeepestAllowedWin32ChildAtScreenPoint(host.RootHwnd, Pt(280, 180));
        Assert.NotNull(disabledChild);
        Assert.Equal(host.ChildOfDisabledPanelButtonHwnd, disabledChild!.Hwnd);
        Assert.False(disabledChild.IsEnabled);

        Win32AllowlistDecision ancestorDecision = Win32MessageAllowlist.Validate(
            WindowFramework.Win32Raw,
            host.ChildOfDisabledPanelButtonHwnd,
            Win32ControlKind.Button,
            requireEnabled: true);
        Assert.False(ancestorDecision.Allowed);
        Assert.Equal(ErrorCode.ERR_ELEMENT_DISABLED, ancestorDecision.Error);

        // 5. 父容器裁剪矩形内可命中，超出父裁剪边界必须返回 null
        PhantomWin.Core.Identity.WindowIdentityResolver.Win32ChildControlInfo? insideClip =
            PhantomWin.Core.Identity.WindowIdentityResolver.FindDeepestAllowedWin32ChildAtScreenPoint(host.RootHwnd, Pt(250, 270));
        Assert.NotNull(insideClip);
        Assert.Equal(host.ClippedChildButtonHwnd, insideClip!.Hwnd);
        Assert.Null(PhantomWin.Core.Identity.WindowIdentityResolver.FindDeepestAllowedWin32ChildAtScreenPoint(host.RootHwnd, Pt(350, 270)));

        // 6. 可见文本匹配辅助检查
        Assert.True(PhantomWin.Core.Identity.WindowIdentityResolver.ContainsVisibleWindowText(host.RootHwnd, "ExposedBtn"));
        Assert.False(PhantomWin.Core.Identity.WindowIdentityResolver.ContainsVisibleWindowText(host.RootHwnd, "NonExistent-Text"));

        var after = OffscreenWin32RawSession.CaptureDesktopBaseline();
        Assert.Equal(baseline.ForegroundHwnd, after.ForegroundHwnd);
    }

    [Fact]
    public async Task OffscreenWin32Raw_TryReadEditText_ReadsCrossProcessEditTextAccurately()
    {
        await using OffscreenWin32RawSession session = await OffscreenWin32RawSession.StartAsync("Win32Msg-ReadEdit");
        ChildControlSnapshot edit = session.FindControlById(IdEditInput);
        var sender = new TextMessageSender();

        const string expectedText = "CrossProcess-WM_GETTEXT-验证";
        Win32MessageDispatchResult writeRes = sender.SendText(
            WindowFramework.Win32Raw,
            edit.Hwnd,
            expectedText,
            TextDeliveryMode.EmReplaceSel,
            replaceAll: true,
            expectedWindowIdentity: session.Identity);
        Assert.True(writeRes.Success, writeRes.Detail);

        bool readOk = sender.TryReadEditText(edit.Hwnd, out string readBack, out ErrorCode readError, out string readDetail);
        Assert.True(readOk, readDetail);
        Assert.Equal(ErrorCode.None, readError);
        Assert.Equal(expectedText, readBack);
    }
}
