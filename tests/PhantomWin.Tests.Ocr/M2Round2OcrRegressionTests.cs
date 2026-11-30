using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Ocr;
using Xunit;

namespace PhantomWin.Tests.Ocr;

public sealed class M2Round2OcrRegressionTests
{
    private static readonly FrameGeometry IdentityGeometry = new(
        FrameId: "frame-m2r2",
        WindowRef: new WindowRef("w_m2r2"),
        GeometryVersion: 1,
        ExtFrameBounds: new ScreenRect(0, 0, 800, 600),
        ClientOrigin: new ScreenPx(0, 0),
        ContentSize: new PixelSize(800, 600),
        CropOrigin: new FramePx(0, 0),
        Scale: 1.0,
        MonitorDpi: 96,
        SystemDpi: 96,
        TargetAwareness: DpiAwarenessKind.PerMonitorV2);

    [Fact]
    public async Task RecognizeDetailedAsync_CloakedVisualState_ThrowsErrUnsupportedBackground()
    {
        byte[] pixels = OffscreenBgraTextRenderer.Render(
            320,
            100,
            [new("确定提交", 20, 20)]);

        using var engine = new WindowsMediaOcrEngine();
        OcrOperationException ex = await Assert.ThrowsAsync<OcrOperationException>(() =>
            engine.RecognizeDetailedAsync(
                pixels,
                320,
                100,
                new OcrInputState(VisualState: WindowVisualState.Cloaked)));

        Assert.Equal(ErrorCode.ERR_UNSUPPORTED_BACKGROUND, ex.ErrorCode);
    }

    [Theory]
    [InlineData(UiaPointProbeStatus.CrossWindowOrProcess)]
    [InlineData(UiaPointProbeStatus.OutOfSnapshot)]
    [InlineData(UiaPointProbeStatus.Ambiguous)]
    public async Task BindAsync_DetailedSideProbeCrossWindowOutOfSnapshotOrAmbiguous_RejectsAsAmbiguous(
        UiaPointProbeStatus sideFailureStatus)
    {
        var mapper = new OcrToElementMapper();
        var hit = new OcrLineHit(
            Text: "提交",
            RawText: "提交",
            TopLeft: new FramePx(100, 100),
            BottomRight: new FramePx(300, 140),
            Words: []);

        var btnA = new ObservedElement(
            Ref: new ElementRef(1, 2),
            Fingerprint: new ElementFingerprint(
                RuntimeId: [42, 2],
                ControlType: "Button",
                AutomationId: "BtnSubmit",
                Name: "提交",
                AncestorPathHash: "h2",
                WindowGeneration: 1,
                Bounds: new ScreenRect(100, 100, 210, 140)),
            IsEnabled: true,
            IsOffscreen: false,
            IsPassword: false,
            SupportedActions: [ActionKind.Invoke]);

        ObservedElement? sideExtra = sideFailureStatus == UiaPointProbeStatus.OutOfSnapshot
            ? new ObservedElement(
                Ref: default,
                Fingerprint: new ElementFingerprint(
                    RuntimeId: [42, 99],
                    ControlType: "Button",
                    AutomationId: "BtnOutside",
                    Name: "删除",
                    AncestorPathHash: "h99",
                    WindowGeneration: 1,
                    Bounds: new ScreenRect(220, 100, 320, 140)),
                IsEnabled: true,
                IsOffscreen: false,
                IsPassword: false,
                SupportedActions: [ActionKind.Invoke])
            : null;

        UiaDetailedPointProbeAsync probe = (pt, _) =>
        {
            if (Math.Abs(pt.X - 200) <= 2)
            {
                return Task.FromResult(new UiaPointProbeResult(UiaPointProbeStatus.Hit, btnA));
            }

            if (pt.X > 220)
            {
                return Task.FromResult(new UiaPointProbeResult(sideFailureStatus, sideExtra, $"side={sideFailureStatus}"));
            }

            return Task.FromResult(new UiaPointProbeResult(UiaPointProbeStatus.Hit, btnA));
        };

        OcrBoundTarget bound = await mapper.BindAsync(
            hit,
            IdentityGeometry,
            probe,
            candidateElements: [btnA],
            frameTrust: FrameTrust.Trusted,
            expectedWindowGeneration: 1);

        Assert.False(bound.IsActionable);
        Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, bound.ErrorCode);
        Assert.Equal(OcrBindingRejectionReason.MultipleOverlappingCandidates, bound.RejectionReason);
        Assert.Null(bound.Target);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BindAsync_ProbeFailedOnCenterOrSide_ConservativelyRejectsAsStaleTarget(bool failOnCenter)
    {
        var mapper = new OcrToElementMapper();
        var hit = new OcrLineHit(
            Text: "提交",
            RawText: "提交",
            TopLeft: new FramePx(100, 100),
            BottomRight: new FramePx(300, 140),
            Words: []);

        var btnA = new ObservedElement(
            Ref: new ElementRef(1, 2),
            Fingerprint: new ElementFingerprint(
                RuntimeId: [42, 2],
                ControlType: "Button",
                AutomationId: "BtnSubmit",
                Name: "提交",
                AncestorPathHash: "h2",
                WindowGeneration: 1,
                Bounds: new ScreenRect(100, 100, 300, 140)),
            IsEnabled: true,
            IsOffscreen: false,
            IsPassword: false,
            SupportedActions: [ActionKind.Invoke]);

        UiaDetailedPointProbeAsync probe = (pt, _) =>
        {
            if (failOnCenter)
            {
                return Task.FromResult(new UiaPointProbeResult(UiaPointProbeStatus.ProbeFailed, null, "Simulated center COM failure"));
            }

            // 中心及左侧均唯一命中 btnA，仅右侧 75% 探针出现 COM/读取失败，绝不允许当成无害空白放行
            if (pt.X > 220)
            {
                return Task.FromResult(new UiaPointProbeResult(UiaPointProbeStatus.ProbeFailed, null, "Simulated side COM failure"));
            }

            return Task.FromResult(new UiaPointProbeResult(UiaPointProbeStatus.Hit, btnA));
        };

        OcrBoundTarget bound = await mapper.BindAsync(
            hit,
            IdentityGeometry,
            probe,
            candidateElements: [btnA],
            frameTrust: FrameTrust.Trusted,
            expectedWindowGeneration: 1);

        Assert.False(bound.IsActionable);
        Assert.Equal(ErrorCode.ERR_STALE_TARGET, bound.ErrorCode);
        Assert.Equal(OcrBindingRejectionReason.NoUiaMatch, bound.RejectionReason);
        Assert.Null(bound.Target);
    }

    [Fact]
    public async Task BindAsync_MixedSideAmbiguityAndProbeFailed_ConsistentlyRejectsWithErrStaleTarget()
    {
        var mapper = new OcrToElementMapper();
        var hit = new OcrLineHit(
            Text: "提交",
            RawText: "提交",
            TopLeft: new FramePx(100, 100),
            BottomRight: new FramePx(300, 140),
            Words: []);

        var btnA = new ObservedElement(
            Ref: new ElementRef(1, 2),
            Fingerprint: new ElementFingerprint(
                RuntimeId: [42, 2],
                ControlType: "Button",
                AutomationId: "BtnSubmit",
                Name: "提交",
                AncestorPathHash: "h2",
                WindowGeneration: 1,
                Bounds: new ScreenRect(100, 100, 200, 140)),
            IsEnabled: true,
            IsOffscreen: false,
            IsPassword: false,
            SupportedActions: [ActionKind.Invoke]);

        var btnB = new ObservedElement(
            Ref: new ElementRef(1, 3),
            Fingerprint: new ElementFingerprint(
                RuntimeId: [42, 3],
                ControlType: "Button",
                AutomationId: "BtnOther",
                Name: "其它",
                AncestorPathHash: "h3",
                WindowGeneration: 1,
                Bounds: new ScreenRect(100, 100, 190, 140)),
            IsEnabled: true,
            IsOffscreen: false,
            IsPassword: false,
            SupportedActions: [ActionKind.Invoke]);

        UiaDetailedPointProbeAsync probe = (pt, _) =>
        {
            if (Math.Abs(pt.X - 200) <= 2)
            {
                return Task.FromResult(new UiaPointProbeResult(UiaPointProbeStatus.Hit, btnA));
            }

            if (pt.X < 200)
            {
                return Task.FromResult(new UiaPointProbeResult(UiaPointProbeStatus.Hit, btnB));
            }

            return Task.FromResult(new UiaPointProbeResult(UiaPointProbeStatus.ProbeFailed, null, "Simulated right COM failure"));
        };

        OcrBoundTarget bound = await mapper.BindAsync(
            hit,
            IdentityGeometry,
            probe,
            candidateElements: [btnA, btnB],
            frameTrust: FrameTrust.Trusted,
            expectedWindowGeneration: 1);

        Assert.False(bound.IsActionable);
        Assert.Equal(ErrorCode.ERR_STALE_TARGET, bound.ErrorCode);
        Assert.Equal(OcrBindingRejectionReason.NoUiaMatch, bound.RejectionReason);
        Assert.Null(bound.Target);
    }

    [Theory]
    [InlineData("删除", "BtnSubmit", "Button", false, 1, 100)]
    [InlineData("提交", "BtnDelete", "Button", false, 1, 100)]
    [InlineData("提交", "BtnSubmit", "Text", false, 1, 100)]
    [InlineData("提交", "BtnSubmit", "Button", true, 1, 100)]
    [InlineData("提交", "BtnSubmit", "Button", false, 2, 100)]
    [InlineData("提交", "BtnSubmit", "Button", false, 1, 350)]
    public async Task BindAsync_SameRefAndRuntimeIdButChangedStructureOrBounds_Rejects(
        string probeName,
        string probeAutoId,
        string probeControlType,
        bool probeIsPassword,
        long probeGeneration,
        int probeLeft)
    {
        var mapper = new OcrToElementMapper();
        var hit = new OcrLineHit(
            Text: "提交",
            RawText: "提交",
            TopLeft: new FramePx(100, 100),
            BottomRight: new FramePx(180, 140),
            Words: []);

        var snapshotBtn = new ObservedElement(
            Ref: new ElementRef(1, 2),
            Fingerprint: new ElementFingerprint(
                RuntimeId: [42, 1],
                ControlType: "Button",
                AutomationId: "BtnSubmit",
                Name: "提交",
                AncestorPathHash: "h1",
                WindowGeneration: 1,
                Bounds: new ScreenRect(100, 100, 180, 140)),
            IsEnabled: true,
            IsOffscreen: false,
            IsPassword: false,
            SupportedActions: [ActionKind.Invoke]);

        var spoofedProbe = new ObservedElement(
            Ref: new ElementRef(1, 2),
            Fingerprint: new ElementFingerprint(
                RuntimeId: [42, 1],
                ControlType: probeControlType,
                AutomationId: probeAutoId,
                Name: probeName,
                AncestorPathHash: "h1",
                WindowGeneration: probeGeneration,
                Bounds: new ScreenRect(probeLeft, 100, probeLeft + 80, 140)),
            IsEnabled: true,
            IsOffscreen: false,
            IsPassword: probeIsPassword,
            SupportedActions: [ActionKind.Invoke]);

        UiaDetailedPointProbeAsync probe = (_, _) =>
            Task.FromResult(new UiaPointProbeResult(UiaPointProbeStatus.Hit, spoofedProbe));

        OcrBoundTarget bound = await mapper.BindAsync(
            hit,
            IdentityGeometry,
            probe,
            candidateElements: [snapshotBtn],
            frameTrust: FrameTrust.Trusted,
            expectedWindowGeneration: 1);

        Assert.False(bound.IsActionable);
        Assert.Null(bound.Target);
    }
}
