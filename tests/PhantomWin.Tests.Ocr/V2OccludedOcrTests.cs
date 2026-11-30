using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Ocr;
using Xunit;

namespace PhantomWin.Tests.Ocr;

public sealed class V2OccludedOcrTests
{
    private static readonly FrameGeometry IdentityGeometry = new(
        FrameId: "frame-v2-occ",
        WindowRef: new WindowRef("w_v2_occ"),
        GeometryVersion: 1,
        ExtFrameBounds: new ScreenRect(0, 0, 800, 600),
        ClientOrigin: new ScreenPx(0, 0),
        ContentSize: new PixelSize(800, 600),
        CropOrigin: new FramePx(0, 0),
        Scale: 1.0,
        MonitorDpi: 96,
        SystemDpi: 96,
        TargetAwareness: DpiAwarenessKind.PerMonitorV2);

    private static ObservedElement CreateCandidate(
        int index,
        string controlType,
        string name,
        ScreenRect bounds,
        bool isEnabled = true,
        bool isOffscreen = false,
        bool isPassword = false,
        ActionKind[]? actions = null) => new(
            Ref: new ElementRef(1, index),
            Fingerprint: new ElementFingerprint(
                RuntimeId: [42, index],
                ControlType: controlType,
                AutomationId: $"Aid_{index}",
                Name: name,
                AncestorPathHash: $"path_{index}",
                WindowGeneration: 1,
                Bounds: bounds),
            IsEnabled: isEnabled,
            IsOffscreen: isOffscreen,
            IsPassword: isPassword,
            SupportedActions: actions ?? [ActionKind.Invoke]);

    [Fact]
    public async Task BindAsync_WithoutPointProbe_OccludedOwnTreeUniqueMatch_BindsCleanly()
    {
        var mapper = new OcrToElementMapper();
        var hit = new OcrLineHit(
            Text: "启动 游戏",
            RawText: "启动 游戏",
            TopLeft: new FramePx(120, 110),
            BottomRight: new FramePx(200, 134),
            Words: []);

        ObservedElement launchBtn = CreateCandidate(
            index: 10,
            controlType: "Button",
            name: "启动游戏",
            bounds: new ScreenRect(100, 100, 220, 144));
        ObservedElement unrelatedBtn = CreateCandidate(
            index: 11,
            controlType: "Button",
            name: "设置",
            bounds: new ScreenRect(400, 100, 500, 144));

        OcrBoundTarget result = await mapper.BindAsync(
            hit,
            IdentityGeometry,
            elementFromPointAsync: null,
            candidateElements: [launchBtn, unrelatedBtn],
            frameTrust: FrameTrust.Trusted,
            expectedWindowGeneration: 1);

        Assert.True(result.IsActionable, result.DiagnosticMessage);
        Assert.Equal(ErrorCode.None, result.ErrorCode);
        Assert.Equal(OcrBindingRejectionReason.None, result.RejectionReason);
        Assert.NotNull(result.Target);
        Assert.Equal(new ElementRef(1, 10), result.Target!.Ref);
    }

    [Fact]
    public async Task BindAsync_WithoutPointProbe_AmbiguousOverlappingCandidates_RejectsAsAmbiguous()
    {
        var mapper = new OcrToElementMapper();
        var hit = new OcrLineHit(
            Text: "确认",
            RawText: "确认",
            TopLeft: new FramePx(120, 110),
            BottomRight: new FramePx(200, 134),
            Words: []);

        ObservedElement btn1 = CreateCandidate(
            index: 1,
            controlType: "Button",
            name: "确认",
            bounds: new ScreenRect(100, 100, 220, 144));
        ObservedElement btn2 = CreateCandidate(
            index: 2,
            controlType: "Button",
            name: "确认提交",
            bounds: new ScreenRect(104, 102, 224, 146));

        OcrBoundTarget result = await mapper.BindAsync(
            hit,
            IdentityGeometry,
            elementFromPointAsync: null,
            candidateElements: [btn1, btn2],
            frameTrust: FrameTrust.Trusted,
            expectedWindowGeneration: 1);

        Assert.False(result.IsActionable);
        Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, result.ErrorCode);
        Assert.Equal(OcrBindingRejectionReason.MultipleOverlappingCandidates, result.RejectionReason);
    }

    [Fact]
    public async Task BindAsync_WithoutPointProbe_StillRejectsPasswordDisabledOffscreenAndTextMismatch()
    {
        var mapper = new OcrToElementMapper();
        var hit = new OcrLineHit(
            Text: "提交",
            RawText: "提交",
            TopLeft: new FramePx(120, 110),
            BottomRight: new FramePx(200, 134),
            Words: []);
        var box = new ScreenRect(100, 100, 220, 144);

        OcrBoundTarget pwdResult = await mapper.BindAsync(
            hit,
            IdentityGeometry,
            elementFromPointAsync: null,
            candidateElements: [CreateCandidate(3, "Edit", "提交", box, isPassword: true, actions: [ActionKind.SetText])],
            frameTrust: FrameTrust.Trusted,
            expectedWindowGeneration: 1);
        Assert.False(pwdResult.IsActionable);
        Assert.Equal(ErrorCode.ERR_SENSITIVE_TARGET, pwdResult.ErrorCode);

        OcrBoundTarget disabledResult = await mapper.BindAsync(
            hit,
            IdentityGeometry,
            elementFromPointAsync: null,
            candidateElements: [CreateCandidate(4, "Button", "提交", box, isEnabled: false)],
            frameTrust: FrameTrust.Trusted,
            expectedWindowGeneration: 1);
        Assert.False(disabledResult.IsActionable);
        Assert.Equal(ErrorCode.ERR_ELEMENT_DISABLED, disabledResult.ErrorCode);

        OcrBoundTarget offscreenResult = await mapper.BindAsync(
            hit,
            IdentityGeometry,
            elementFromPointAsync: null,
            candidateElements: [CreateCandidate(5, "Button", "提交", box, isOffscreen: true)],
            frameTrust: FrameTrust.Trusted,
            expectedWindowGeneration: 1);
        Assert.False(offscreenResult.IsActionable);
        Assert.Equal(ErrorCode.ERR_PATTERN_UNAVAILABLE, offscreenResult.ErrorCode);

        OcrBoundTarget mismatchResult = await mapper.BindAsync(
            hit,
            IdentityGeometry,
            elementFromPointAsync: null,
            candidateElements: [CreateCandidate(6, "Button", "完全无关的按钮", box)],
            frameTrust: FrameTrust.Trusted,
            expectedWindowGeneration: 1);
        Assert.False(mismatchResult.IsActionable);
        Assert.True(mismatchResult.ErrorCode is ErrorCode.ERR_STALE_TARGET or ErrorCode.ERR_AMBIGUOUS_TARGET);
    }
}
