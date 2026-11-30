using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using PhantomWin.Capture;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using PhantomWin.Ocr;
using PhantomWin.Uia;
using PhantomWin.Worker;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed partial class UiaTests
{
    [Fact]
    public void MatchSnapshotElementStrict_SameRuntimeIdDifferentStructureOrBounds_ReturnsNotInSnapshot()
    {
        WindowIdentity target = CreateSyntheticIdentity(hwnd: 0x3100, generation: 1);
        (ObservedElement snapA, _) = CreateSyntheticNode("保存", index: 1, generation: target.Generation);
        var validSnapA = snapA with
        {
            Fingerprint = snapA.Fingerprint with
            {
                RuntimeId = [42, 1],
                ControlType = "Button",
                AutomationId = "btnSave",
                Name = "保存",
                Bounds = new ScreenRect(100, 100, 220, 140)
            }
        };

        IReadOnlyList<ObservedElement> snapshot = [validSnapA];

        // 对照：全部结构字段与 Bounds 一致时应精确命中
        UiaEngine.UiaSnapshotMatchOutcome exact = UiaEngine.MatchSnapshotElementStrict(
            validSnapA with { Ref = default },
            snapshot);
        Assert.Equal(UiaEngine.UiaSnapshotMatchKind.UniqueMatch, exact.Kind);
        Assert.Equal(validSnapA.Ref, exact.Element!.Ref);

        // 即使 RuntimeId 完全相同 ([42, 1])，任一结构指纹或 Bounds 不匹配都必须判为 NotInSnapshot，严禁泄出旧快照 Ref
        ObservedElement[] spoofedCandidates =
        [
            validSnapA with
            {
                Ref = default,
                Fingerprint = validSnapA.Fingerprint with { Name = "删除" }
            },
            validSnapA with
            {
                Ref = default,
                Fingerprint = validSnapA.Fingerprint with { AutomationId = "btnDelete" }
            },
            validSnapA with
            {
                Ref = default,
                Fingerprint = validSnapA.Fingerprint with { ControlType = "Text" }
            },
            validSnapA with
            {
                Ref = default,
                Fingerprint = validSnapA.Fingerprint with { Bounds = new ScreenRect(360, 100, 480, 140) }
            },
            validSnapA with
            {
                Ref = default,
                IsPassword = true
            },
            validSnapA with
            {
                Ref = default,
                Fingerprint = validSnapA.Fingerprint with { WindowGeneration = target.Generation + 1 }
            }
        ];

        foreach (ObservedElement spoofed in spoofedCandidates)
        {
            UiaEngine.UiaSnapshotMatchOutcome outcome = UiaEngine.MatchSnapshotElementStrict(spoofed, snapshot);
            Assert.Equal(UiaEngine.UiaSnapshotMatchKind.NotInSnapshot, outcome.Kind);
            Assert.Null(outcome.Element);
        }
    }

    [Fact]
    public async Task UiaEngine_And_OcrMapper_SideProbeHitsCrossWindowOrOutOfSnapshot_RejectsSpanningLine()
    {
        using FixtureWpfSession leftWin = await FixtureWpfSession.StartAsync(
            title: "UiaTests-M2R2-Left",
            bounds: "120,120,480,360");
        using FixtureWpfSession rightWin = await FixtureWpfSession.StartAsync(
            title: "UiaTests-M2R2-Right",
            bounds: "600,120,420,360");

        using var engine = new UiaEngine(workerEpoch: 1);
        ElementSnapshotSummary fullSnap = await engine.ObserveTreeAsync(
            leftWin.Identity,
            query: null,
            scopeElement: null,
            maxNodes: 150,
            maxDepth: 12,
            CancellationToken.None);

        ObservedElement btnSubmit = Assert.Single(
            fullSnap.Elements,
            e => e.Fingerprint.ControlType == "Button" && e.Fingerprint.Name == "提交");
        ObservedElement btnDelete = Assert.Single(
            fullSnap.Elements,
            e => e.Fingerprint.ControlType == "Button" && e.Fingerprint.Name == "删除");
        ObservedElement rootWin = fullSnap.Elements[0];

        // 模拟 maxNodes 截断快照：保留根窗口与“提交”按钮，将右侧“删除”按钮截断在快照之外
        IReadOnlyList<ObservedElement> truncatedSnapshot = [rootWin, btnSubmit];

        ScreenRect leftExt = WindowIdentityResolver.GetExtendedFrameBounds(leftWin.Identity.Hwnd);
        ScreenPx leftClient = WindowIdentityResolver.GetClientOrigin(leftWin.Identity.Hwnd);
        DpiInfo leftDpi = WindowIdentityResolver.GetDpiInfo(leftWin.Identity.Hwnd);
        var geometry = new FrameGeometry(
            FrameId: "frame-uia-m2r2",
            WindowRef: new WindowRef("w_uia_m2r2"),
            GeometryVersion: 1,
            ExtFrameBounds: leftExt,
            ClientOrigin: leftClient,
            ContentSize: new PixelSize(leftExt.Width, leftExt.Height),
            CropOrigin: new FramePx(0, 0),
            Scale: 1.0,
            MonitorDpi: leftDpi.MonitorDpi,
            SystemDpi: leftDpi.SystemDpi,
            TargetAwareness: leftDpi.Awareness);

        var mapper = new OcrToElementMapper();
        UiaDetailedPointProbeAsync realDetailedProbe = async (screenPt, token) =>
        {
            UiaEngine.UiaPointProbeDetail detail = await engine.ProbePointDetailedAsync(
                leftWin.Identity,
                screenPt,
                truncatedSnapshot,
                token).ConfigureAwait(false);

            return detail.Kind switch
            {
                UiaEngine.UiaPointHitKind.SnapshotElement or UiaEngine.UiaPointHitKind.UnboundElement =>
                    new UiaPointProbeResult(UiaPointProbeStatus.Hit, detail.Element, detail.Diagnostic),
                UiaEngine.UiaPointHitKind.OutOfSnapshot =>
                    new UiaPointProbeResult(UiaPointProbeStatus.OutOfSnapshot, detail.Element, detail.Diagnostic),
                UiaEngine.UiaPointHitKind.CrossWindowOrProcess =>
                    new UiaPointProbeResult(UiaPointProbeStatus.CrossWindowOrProcess, detail.Element, detail.Diagnostic),
                UiaEngine.UiaPointHitKind.Ambiguous =>
                    new UiaPointProbeResult(UiaPointProbeStatus.Ambiguous, detail.Element, detail.Diagnostic),
                UiaEngine.UiaPointHitKind.ProbeFailed =>
                    new UiaPointProbeResult(UiaPointProbeStatus.ProbeFailed, detail.Element, detail.Diagnostic),
                _ =>
                    new UiaPointProbeResult(UiaPointProbeStatus.Empty, null, detail.Diagnostic)
            };
        };

        int submitCenterX = (btnSubmit.Fingerprint.Bounds.Left + btnSubmit.Fingerprint.Bounds.Right) / 2;
        int submitCenterY = (btnSubmit.Fingerprint.Bounds.Top + btnSubmit.Fingerprint.Bounds.Bottom) / 2;
        int deleteCenterX = (btnDelete.Fingerprint.Bounds.Left + btnDelete.Fingerprint.Bounds.Right) / 2;

        // 对照正例：紧贴“提交”按钮的 OCR 框通过真实探针与映射，应当成功绑定到 btnSubmit
        var tightHit = new OcrLineHit(
            Text: "提交",
            RawText: "提交",
            TopLeft: OcrToElementMapper.ScreenToFrame(
                new ScreenPx(btnSubmit.Fingerprint.Bounds.Left + 8, btnSubmit.Fingerprint.Bounds.Top + 4),
                geometry),
            BottomRight: OcrToElementMapper.ScreenToFrame(
                new ScreenPx(btnSubmit.Fingerprint.Bounds.Right - 8, btnSubmit.Fingerprint.Bounds.Bottom - 4),
                geometry),
            Words: []);

        OcrBoundTarget tightBound = await mapper.BindAsync(
            tightHit,
            geometry,
            realDetailedProbe,
            candidateElements: truncatedSnapshot,
            frameTrust: FrameTrust.Trusted,
            expectedWindowGeneration: leftWin.Identity.Generation,
            CancellationToken.None);
        Assert.True(tightBound.IsActionable, $"紧贴单按钮应成功绑定，实际：{tightBound.ErrorCode}/{tightBound.RejectionReason}: {tightBound.DiagnosticMessage}");
        Assert.Equal(btnSubmit.Ref, tightBound.Target!.Ref);

        // 场景 1 (OutOfSnapshot): 独立验证右探针直接返回 OutOfSnapshot，随后验证整行绑定按 ERR_AMBIGUOUS_TARGET 拒收
        UiaEngine.UiaPointProbeDetail directOutSnapDetail = await engine.ProbePointDetailedAsync(
            leftWin.Identity,
            new ScreenPx(deleteCenterX, submitCenterY),
            truncatedSnapshot,
            CancellationToken.None);
        Assert.Equal(UiaEngine.UiaPointHitKind.OutOfSnapshot, directOutSnapDetail.Kind);

        int outSnapHalfW = (deleteCenterX - submitCenterX) * 2;
        var outOfSnapshotSpanHit = new OcrLineHit(
            Text: "提交",
            RawText: "提交",
            TopLeft: OcrToElementMapper.ScreenToFrame(
                new ScreenPx(submitCenterX - outSnapHalfW, btnSubmit.Fingerprint.Bounds.Top + 4),
                geometry),
            BottomRight: OcrToElementMapper.ScreenToFrame(
                new ScreenPx(submitCenterX + outSnapHalfW, btnSubmit.Fingerprint.Bounds.Bottom - 4),
                geometry),
            Words: []);

        OcrBoundTarget outSnapBound = await mapper.BindAsync(
            outOfSnapshotSpanHit,
            geometry,
            realDetailedProbe,
            candidateElements: truncatedSnapshot,
            frameTrust: FrameTrust.Trusted,
            expectedWindowGeneration: leftWin.Identity.Generation,
            CancellationToken.None);
        Assert.False(outSnapBound.IsActionable);
        Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, outSnapBound.ErrorCode);
        Assert.Equal(OcrBindingRejectionReason.MultipleOverlappingCandidates, outSnapBound.RejectionReason);
        Assert.Null(outSnapBound.Target);

        // 场景 2 (CrossWindowOrProcess): 独立验证右窗探针直接返回 CrossWindowOrProcess，随后验证跨窗整行绑定拒收
        ScreenRect rightExt = WindowIdentityResolver.GetExtendedFrameBounds(rightWin.Identity.Hwnd);
        int rightWindowProbeX = (rightExt.Left + rightExt.Right) / 2;
        UiaEngine.UiaPointProbeDetail directCrossWinDetail = await engine.ProbePointDetailedAsync(
            leftWin.Identity,
            new ScreenPx(rightWindowProbeX, submitCenterY),
            truncatedSnapshot,
            CancellationToken.None);
        Assert.Equal(UiaEngine.UiaPointHitKind.CrossWindowOrProcess, directCrossWinDetail.Kind);

        int crossHalfW = (rightWindowProbeX - submitCenterX) * 2;
        var crossWinSpanHit = new OcrLineHit(
            Text: "提交",
            RawText: "提交",
            TopLeft: OcrToElementMapper.ScreenToFrame(
                new ScreenPx(submitCenterX - crossHalfW, btnSubmit.Fingerprint.Bounds.Top + 4),
                geometry),
            BottomRight: OcrToElementMapper.ScreenToFrame(
                new ScreenPx(submitCenterX + crossHalfW, btnSubmit.Fingerprint.Bounds.Bottom - 4),
                geometry),
            Words: []);

        OcrBoundTarget crossWinBound = await mapper.BindAsync(
            crossWinSpanHit,
            geometry,
            realDetailedProbe,
            candidateElements: truncatedSnapshot,
            frameTrust: FrameTrust.Trusted,
            expectedWindowGeneration: leftWin.Identity.Generation,
            CancellationToken.None);
        Assert.False(crossWinBound.IsActionable);
        Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, crossWinBound.ErrorCode);
        Assert.Equal(OcrBindingRejectionReason.MultipleOverlappingCandidates, crossWinBound.RejectionReason);
        Assert.Null(crossWinBound.Target);
    }

    [Fact]
    public async Task ProbePointDetailedAsync_ComExceptionExtractFailureOrDeadWindow_ReturnsProbeFailedAndMapperRejects()
    {
        FixtureWpfSession? fixture = await FixtureWpfSession.StartAsync(
            title: "UiaTests-M2R3-ProbeFailed",
            bounds: "120,120,480,360");
        using var engine = new UiaEngine(workerEpoch: 1);

        try
        {
            ElementSnapshotSummary snap = await engine.ObserveTreeAsync(
                fixture.Identity,
                null,
                null,
                150,
                12,
                CancellationToken.None);
            ObservedElement btnSubmit = Assert.Single(
                snap.Elements,
                e => e.Fingerprint.ControlType == "Button" && e.Fingerprint.Name == "提交");

            int centerX = (btnSubmit.Fingerprint.Bounds.Left + btnSubmit.Fingerprint.Bounds.Right) / 2;
            int centerY = (btnSubmit.Fingerprint.Bounds.Top + btnSubmit.Fingerprint.Bounds.Bottom) / 2;
            var centerPt = new ScreenPx(centerX, centerY);

            // 1. ElementFromPointBuildCache COMException -> 显式返回 ProbeFailed，不得伪装为 Empty
            UiaEngine.UiaPointProbeDetail comFail = await engine.ProbePointDetailedRawForTestAsync(
                fixture.Identity,
                centerPt,
                snap.Elements,
                _ => "ComException",
                CancellationToken.None);
            Assert.Equal(UiaEngine.UiaPointHitKind.ProbeFailed, comFail.Kind);

            // 2. 命中控件但 ExtractCachedNode 属性提取失败 -> 显式返回 ProbeFailed
            UiaEngine.UiaPointProbeDetail extractFail = await engine.ProbePointDetailedRawForTestAsync(
                fixture.Identity,
                centerPt,
                snap.Elements,
                _ => "ExtractNull",
                CancellationToken.None);
            Assert.Equal(UiaEngine.UiaPointHitKind.ProbeFailed, extractFail.Kind);

            // 3. 侧探针在真实 UIA + OcrToElementMapper 接入下遭遇 ProbeFailed（中心正常命中 btnSubmit），保守拒收 ERR_STALE_TARGET
            ScreenRect ext = WindowIdentityResolver.GetExtendedFrameBounds(fixture.Identity.Hwnd);
            ScreenPx client = WindowIdentityResolver.GetClientOrigin(fixture.Identity.Hwnd);
            DpiInfo dpi = WindowIdentityResolver.GetDpiInfo(fixture.Identity.Hwnd);
            var geometry = new FrameGeometry(
                FrameId: "frame-uia-m2r3-fail",
                WindowRef: new WindowRef("w_uia_m2r3_fail"),
                GeometryVersion: 1,
                ExtFrameBounds: ext,
                ClientOrigin: client,
                ContentSize: new PixelSize(ext.Width, ext.Height),
                CropOrigin: new FramePx(0, 0),
                Scale: 1.0,
                MonitorDpi: dpi.MonitorDpi,
                SystemDpi: dpi.SystemDpi,
                TargetAwareness: dpi.Awareness);

            int sideFailThresholdX = centerX + 12;
            engine.SimulatePointProbeFailureForTest = pt => pt.X >= sideFailThresholdX ? "ComException" : null;
            var mapper = new OcrToElementMapper();
            UiaDetailedPointProbeAsync probe = async (screenPt, token) =>
            {
                UiaEngine.UiaPointProbeDetail detail = await engine.ProbePointDetailedAsync(
                    fixture.Identity,
                    screenPt,
                    snap.Elements,
                    token).ConfigureAwait(false);
                return detail.Kind switch
                {
                    UiaEngine.UiaPointHitKind.SnapshotElement or UiaEngine.UiaPointHitKind.UnboundElement =>
                        new UiaPointProbeResult(UiaPointProbeStatus.Hit, detail.Element, detail.Diagnostic),
                    UiaEngine.UiaPointHitKind.ProbeFailed =>
                        new UiaPointProbeResult(UiaPointProbeStatus.ProbeFailed, detail.Element, detail.Diagnostic),
                    UiaEngine.UiaPointHitKind.CrossWindowOrProcess =>
                        new UiaPointProbeResult(UiaPointProbeStatus.CrossWindowOrProcess, detail.Element, detail.Diagnostic),
                    UiaEngine.UiaPointHitKind.OutOfSnapshot =>
                        new UiaPointProbeResult(UiaPointProbeStatus.OutOfSnapshot, detail.Element, detail.Diagnostic),
                    UiaEngine.UiaPointHitKind.Ambiguous =>
                        new UiaPointProbeResult(UiaPointProbeStatus.Ambiguous, detail.Element, detail.Diagnostic),
                    _ =>
                        new UiaPointProbeResult(UiaPointProbeStatus.Empty, null, detail.Diagnostic)
                };
            };

            var hit = new OcrLineHit(
                Text: "提交",
                RawText: "提交",
                TopLeft: OcrToElementMapper.ScreenToFrame(new ScreenPx(centerX - 36, btnSubmit.Fingerprint.Bounds.Top + 4), geometry),
                BottomRight: OcrToElementMapper.ScreenToFrame(new ScreenPx(centerX + 36, btnSubmit.Fingerprint.Bounds.Bottom - 4), geometry),
                Words: []);

            OcrBoundTarget rejected = await mapper.BindAsync(
                hit,
                geometry,
                probe,
                candidateElements: snap.Elements,
                frameTrust: FrameTrust.Trusted,
                expectedWindowGeneration: fixture.Identity.Generation,
                CancellationToken.None);
            Assert.False(rejected.IsActionable);
            Assert.Equal(ErrorCode.ERR_STALE_TARGET, rejected.ErrorCode);
            Assert.Null(rejected.Target);

            engine.SimulatePointProbeFailureForTest = null;

            // 4. 窗口关闭失效后调用 ProbePointDetailedAsync -> 显式返回 ProbeFailed
            WindowIdentity deadIdentity = fixture.Identity;
            fixture.Dispose();
            fixture = null;
            await Task.Delay(50);

            UiaEngine.UiaPointProbeDetail deadDetail = await engine.ProbePointDetailedAsync(
                deadIdentity,
                centerPt,
                snap.Elements,
                CancellationToken.None);
            Assert.Equal(UiaEngine.UiaPointHitKind.ProbeFailed, deadDetail.Kind);
        }
        finally
        {
            fixture?.Dispose();
        }
    }

    [Fact]
    public async Task Worker_ExecuteRunOcrAsync_ZeroOcrLinesWhenWindowClosedDuringOcr_RejectsWithErrStaleWindow()
    {
        FixtureWpfSession? fixture = await FixtureWpfSession.StartAsync(
            title: "UiaTests-M2R3-ZeroOcrPostCheck",
            bounds: "-2400,-2400,480,360");

        try
        {
            WindowIdentity target = fixture.Identity;
            using var backend = new ZeroLineTestCaptureBackend();
            using var captureEngine = new WgcCaptureEngine(backend);
            using var ocrEngine = new WindowsMediaOcrEngine();
            using var uiaEngine = new UiaEngine(workerEpoch: 1);
            var ocrMapper = new OcrToElementMapper();

            var request = new RunOcrPayload(
                Target: target,
                WindowRef: new WindowRef("w_m2r3_zero"),
                IncludeUiaCrossConfirm: false);

            CaptureOperationException ex = await Assert.ThrowsAsync<CaptureOperationException>(() =>
                VisionObservationService.ExecuteRunOcrAsync(
                    request,
                    captureEngine,
                    ocrEngine,
                    uiaEngine,
                    ocrMapper,
                    CancellationToken.None,
                    recognizeOverride: async (_, _, _) =>
                    {
                        // 模拟 OCR 执行期间窗口关闭失效，且本次 OCR 未识别出任何文本行（0 行）
                        fixture?.Dispose();
                        fixture = null;
                        await Task.Delay(50).ConfigureAwait(false);
                        return new OcrRecognitionResult(
                            LanguageTag: "zh-Hans",
                            NormalizedFullText: string.Empty,
                            RawFullText: string.Empty,
                            Lines: Array.Empty<OcrLineHit>(),
                            ImageWidth: 480,
                            ImageHeight: 360,
                            UsedTiling: false,
                            TileCount: 1,
                            UsedSmallTextUpscale: false,
                            UpscaledRegionCount: 0,
                            FrameTrust: FrameTrust.Trusted,
                            ElapsedMs: 1.0);
                    }));

            Assert.Equal(ErrorCode.ERR_STALE_WINDOW, ex.ErrorCode);
        }
        finally
        {
            fixture?.Dispose();
        }
    }

    [Fact]
    public async Task WindowIdentityResolver_TryValidateLiveWindowIdentity_UwpContentSwapOrMount_RejectsErrStaleWindow()
    {
        using FixtureWpfSession hostFixture = await FixtureWpfSession.StartAsync(
            title: "UiaTests-M2R3-UwpHost",
            bounds: "-2400,-2400,320,240");
        using FixtureWpfSession contentFixture = await FixtureWpfSession.StartAsync(
            title: "UiaTests-M2R3-UwpContent",
            bounds: "-2000,-2400,320,240");

        WindowIdentity dualIdentity = hostFixture.Identity with
        {
            ContentHwnd = contentFixture.Identity.Hwnd,
            ContentPid = contentFixture.Identity.Pid
        };

        // 1. UWP 内容子窗口已更换为新 HWND（即使原 ContentHwnd 仍有效可见）-> 拒绝 ERR_STALE_WINDOW
        Assert.False(WindowIdentityResolver.TryValidateLiveWindowIdentity(
            dualIdentity,
            _ => "ApplicationFrameWindow",
            (_, _) => (contentFixture.Identity.Pid, contentFixture.Identity.Hwnd + 0x100),
            out ErrorCode swapErr,
            out _));
        Assert.Equal(ErrorCode.ERR_STALE_WINDOW, swapErr);

        // 2. 初始单句柄宿主窗口后续新挂上内容子窗口 -> 拒绝 ERR_STALE_WINDOW
        Assert.False(WindowIdentityResolver.TryValidateLiveWindowIdentity(
            hostFixture.Identity,
            _ => "ApplicationFrameWindow",
            (_, _) => (contentFixture.Identity.Pid, contentFixture.Identity.Hwnd),
            out ErrorCode mountErr,
            out _));
        Assert.Equal(ErrorCode.ERR_STALE_WINDOW, mountErr);

        // 3. 内容子窗口与宿主归属完全一致 -> 返回 true
        Assert.True(WindowIdentityResolver.TryValidateLiveWindowIdentity(
            dualIdentity,
            _ => "ApplicationFrameWindow",
            (_, _) => (contentFixture.Identity.Pid, contentFixture.Identity.Hwnd),
            out ErrorCode okErr,
            out _));
        Assert.Equal(ErrorCode.None, okErr);
    }

    [Fact]
    public void MatchSnapshotElementStrict_EmptyRuntimeId_RequiresEmptyRuntimeIdAndIsPasswordMatch()
    {
        WindowIdentity target = CreateSyntheticIdentity(hwnd: 0x3200, generation: 1);
        (ObservedElement snapWithRid, _) = CreateSyntheticNode("提交", index: 1, generation: target.Generation);
        var snapNonEmptyRid = snapWithRid with
        {
            Fingerprint = snapWithRid.Fingerprint with
            {
                RuntimeId = [42, 1],
                ControlType = "Button",
                AutomationId = "BtnSubmit",
                Name = "提交",
                Bounds = new ScreenRect(100, 100, 200, 140)
            }
        };

        var probedEmptyRid = snapNonEmptyRid with
        {
            Ref = default,
            Fingerprint = snapNonEmptyRid.Fingerprint with { RuntimeId = [] }
        };

        // 1. probed 为空 RuntimeId 而快照唯一结构匹配项携带非空 RuntimeId -> 严禁匹配，必须返回 NotInSnapshot
        UiaEngine.UiaSnapshotMatchOutcome mismatch = UiaEngine.MatchSnapshotElementStrict(
            probedEmptyRid,
            [snapNonEmptyRid]);
        Assert.Equal(UiaEngine.UiaSnapshotMatchKind.NotInSnapshot, mismatch.Kind);
        Assert.Null(mismatch.Element);

        // 2. 同为空 RuntimeId 但 IsPassword 不一致 -> 必须返回 NotInSnapshot
        var snapEmptyRidPwd = snapNonEmptyRid with
        {
            IsPassword = true,
            Fingerprint = snapNonEmptyRid.Fingerprint with { RuntimeId = [] }
        };
        UiaEngine.UiaSnapshotMatchOutcome pwdMismatch = UiaEngine.MatchSnapshotElementStrict(
            probedEmptyRid,
            [snapEmptyRidPwd]);
        Assert.Equal(UiaEngine.UiaSnapshotMatchKind.NotInSnapshot, pwdMismatch.Kind);
        Assert.Null(pwdMismatch.Element);

        // 3. 同为空 RuntimeId 且全部结构字段与 IsPassword 一致 -> 唯一命中
        var snapEmptyRidValid = snapNonEmptyRid with
        {
            IsPassword = false,
            Fingerprint = snapNonEmptyRid.Fingerprint with { RuntimeId = [] }
        };
        UiaEngine.UiaSnapshotMatchOutcome matched = UiaEngine.MatchSnapshotElementStrict(
            probedEmptyRid,
            [snapEmptyRidValid]);
        Assert.Equal(UiaEngine.UiaSnapshotMatchKind.UniqueMatch, matched.Kind);
        Assert.Equal(snapEmptyRidValid.Ref, matched.Element!.Ref);
    }

    [Fact]
    public async Task ExtractCachedNode_And_ProbePointDetailed_RuntimeIdComException_ReturnsNullAndProbeFailed()
    {
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync(
            title: "UiaTests-M2R4-RidComFail",
            bounds: "120,120,480,360");
        using var engine = new UiaEngine(workerEpoch: 1);

        ElementSnapshotSummary snap = await engine.ObserveTreeAsync(
            fixture.Identity,
            null,
            null,
            150,
            12,
            CancellationToken.None);
        ObservedElement btnSubmit = Assert.Single(
            snap.Elements,
            e => e.Fingerprint.ControlType == "Button" && e.Fingerprint.Name == "提交");

        int centerX = (btnSubmit.Fingerprint.Bounds.Left + btnSubmit.Fingerprint.Bounds.Right) / 2;
        int centerY = (btnSubmit.Fingerprint.Bounds.Top + btnSubmit.Fingerprint.Bounds.Bottom) / 2;
        var centerPt = new ScreenPx(centerX, centerY);

        bool proxyInvoked = false;
        bool? fallbackNonNullAndEmptyRid = null;
        bool? strictNullOnComFailure = null;
        bool? parentStrictNullOnComFailure = null;

        // 1. 直接包裹真实 WPF 命中的 IUIAutomationElement（使缓存与实时 RuntimeId 读取均抛 COMException）
        engine.SetWrapPointElementObjectForTest((realEl, isAncestor) =>
        {
            if (isAncestor)
            {
                return realEl;
            }

            proxyInvoked = true;
            object failingStub = CreateRuntimeIdFailingUiaElementProxy(realEl);
            TreeReader.CapturedNode? fallbackNode = TreeReader.ExtractCachedNodeForTest(
                failingStub,
                fixture.Identity.Generation,
                requireRuntimeIdReadSuccess: false);
            fallbackNonNullAndEmptyRid = fallbackNode is not null &&
                fallbackNode.Observed.Fingerprint.RuntimeId.Length == 0;

            TreeReader.CapturedNode? strictNode = TreeReader.ExtractCachedNodeForTest(
                failingStub,
                fixture.Identity.Generation,
                requireRuntimeIdReadSuccess: true);
            strictNullOnComFailure = strictNode is null;

            return failingStub;
        });

        UiaEngine.UiaPointProbeDetail hitFailDetail = await engine.ProbePointDetailedAsync(
            fixture.Identity,
            centerPt,
            snap.Elements,
            CancellationToken.None);

        Assert.True(proxyInvoked);
        Assert.True(fallbackNonNullAndEmptyRid);
        Assert.True(strictNullOnComFailure);
        Assert.Equal(UiaEngine.UiaPointHitKind.ProbeFailed, hitFailDetail.Kind);
        Assert.Null(hitFailDetail.Element);

        // 2. 若点击落在 Button 内嵌 Text 装饰节点并触发 TryResolveAtomicInteractiveAncestor，当父宿主 RuntimeId 抛异常时同样返回 ProbeFailed
        engine.SetWrapPointElementObjectForTest((realEl, isAncestor) =>
        {
            if (!isAncestor)
            {
                return realEl;
            }

            object failingParent = CreateRuntimeIdFailingUiaElementProxy(realEl);
            parentStrictNullOnComFailure = TreeReader.ExtractCachedNodeForTest(
                failingParent,
                fixture.Identity.Generation,
                requireRuntimeIdReadSuccess: true) is null;
            return failingParent;
        });

        UiaEngine.UiaPointProbeDetail parentFailDetail = await engine.ProbePointDetailedAsync(
            fixture.Identity,
            snap.Elements.FirstOrDefault(e =>
                e.Fingerprint.ControlType == "Text" &&
                e.Fingerprint.Name == "提交" &&
                e.Fingerprint.Bounds.Left >= btnSubmit.Fingerprint.Bounds.Left &&
                e.Fingerprint.Bounds.Right <= btnSubmit.Fingerprint.Bounds.Right &&
                e.Fingerprint.Bounds.Top >= btnSubmit.Fingerprint.Bounds.Top &&
                e.Fingerprint.Bounds.Bottom <= btnSubmit.Fingerprint.Bounds.Bottom) is { } innerTextNode
                ? new ScreenPx(
                    (innerTextNode.Fingerprint.Bounds.Left + innerTextNode.Fingerprint.Bounds.Right) / 2,
                    (innerTextNode.Fingerprint.Bounds.Top + innerTextNode.Fingerprint.Bounds.Bottom) / 2)
                : centerPt,
            snap.Elements,
            CancellationToken.None);
        Assert.True(
            parentStrictNullOnComFailure == true,
            "必须真实命中按钮内嵌 Text 装饰节点并进入 TryResolveAtomicInteractiveAncestor 宿主提取分支。");
        Assert.Equal(UiaEngine.UiaPointHitKind.ProbeFailed, parentFailDetail.Kind);
        Assert.Null(parentFailDetail.Element);

        // 3. 确认上述 ProbeFailed 经由 OcrToElementMapper 严格拒收 (ERR_STALE_TARGET / IsActionable=false)
        engine.SetWrapPointElementObjectForTest((realEl, isAncestor) =>
            !isAncestor
                ? CreateRuntimeIdFailingUiaElementProxy(realEl)
                : realEl);

        ScreenRect ext = WindowIdentityResolver.GetExtendedFrameBounds(fixture.Identity.Hwnd);
        ScreenPx client = WindowIdentityResolver.GetClientOrigin(fixture.Identity.Hwnd);
        DpiInfo dpi = WindowIdentityResolver.GetDpiInfo(fixture.Identity.Hwnd);
        var geometry = new FrameGeometry(
            FrameId: "frame-uia-m2r4-rid",
            WindowRef: new WindowRef("w_uia_m2r4_rid"),
            GeometryVersion: 1,
            ExtFrameBounds: ext,
            ClientOrigin: client,
            ContentSize: new PixelSize(ext.Width, ext.Height),
            CropOrigin: new FramePx(0, 0),
            Scale: 1.0,
            MonitorDpi: dpi.MonitorDpi,
            SystemDpi: dpi.SystemDpi,
            TargetAwareness: dpi.Awareness);

        var mapper = new OcrToElementMapper();
        UiaDetailedPointProbeAsync probe = async (pt, token) =>
        {
            UiaEngine.UiaPointProbeDetail d = await engine.ProbePointDetailedAsync(
                fixture.Identity,
                pt,
                snap.Elements,
                token).ConfigureAwait(false);
            return d.Kind switch
            {
                UiaEngine.UiaPointHitKind.SnapshotElement or UiaEngine.UiaPointHitKind.UnboundElement =>
                    new UiaPointProbeResult(UiaPointProbeStatus.Hit, d.Element, d.Diagnostic),
                UiaEngine.UiaPointHitKind.ProbeFailed =>
                    new UiaPointProbeResult(UiaPointProbeStatus.ProbeFailed, d.Element, d.Diagnostic),
                _ =>
                    new UiaPointProbeResult(UiaPointProbeStatus.Empty, null, d.Diagnostic)
            };
        };

        var ocrHit = new OcrLineHit(
            Text: "提交",
            RawText: "提交",
            TopLeft: OcrToElementMapper.ScreenToFrame(new ScreenPx(centerX - 30, btnSubmit.Fingerprint.Bounds.Top + 4), geometry),
            BottomRight: OcrToElementMapper.ScreenToFrame(new ScreenPx(centerX + 30, btnSubmit.Fingerprint.Bounds.Bottom - 4), geometry),
            Words: []);

        OcrBoundTarget rejected = await mapper.BindAsync(
            ocrHit,
            geometry,
            probe,
            candidateElements: snap.Elements,
            frameTrust: FrameTrust.Trusted,
            expectedWindowGeneration: fixture.Identity.Generation,
            CancellationToken.None);
        Assert.False(rejected.IsActionable);
        Assert.Equal(ErrorCode.ERR_STALE_TARGET, rejected.ErrorCode);
        Assert.Null(rejected.Target);
    }

    [Fact]
    public async Task TryReadAndDestroyRuntimeId_And_ProbePointDetailed_FailedSafeArrayHresult_ReturnsFalseAndProbeFailed()
    {
        // 1. 正常 null 与 0 元素空 SAFEARRAY 必须返回 true + []
        Assert.True(UiaInteropHelpers.TryExtractAndDestroySafeArrayForTest(nint.Zero, out int[] nullRid));
        Assert.Empty(nullRid);

        nint emptyVec = SafeArrayCreateVector(vt: 3, lLbound: 0, cElements: 0);
        Assert.NotEqual(nint.Zero, emptyVec);
        Assert.True(UiaInteropHelpers.TryExtractAndDestroySafeArrayForTest(emptyVec, out int[] emptyRid));
        Assert.Empty(emptyRid);

        // 2. 非法 0 维 SAFEARRAY（先分配真实 OLE 1D 描述符再清零 cDims）触发 SafeArrayGetLBound 失败 HRESULT -> 必须返回 false
        Assert.Equal(0, SafeArrayAllocDescriptor(1, out nint badDimsPsa));
        Assert.NotEqual(nint.Zero, badDimsPsa);
        Marshal.WriteInt16(badDimsPsa, 0, 0);
        Assert.False(UiaInteropHelpers.TryExtractAndDestroySafeArrayForTest(badDimsPsa, out int[] badDimsRid));
        Assert.Empty(badDimsRid);

        // 3. pvData == null 的 1D 2 元素 SAFEARRAY 触发 SafeArrayAccessData 失败 / pData==null -> 必须返回 false
        nint nullDataPsa = SafeArrayCreateVector(vt: 3, lLbound: 0, cElements: 2);
        Assert.NotEqual(nint.Zero, nullDataPsa);
        Assert.Equal(0, SafeArrayDestroyData(nullDataPsa));
        Assert.False(UiaInteropHelpers.TryExtractAndDestroySafeArrayForTest(nullDataPsa, out int[] nullDataRid));
        Assert.Empty(nullDataRid);

        // 4. 真实 WPF + UiaEngine 端到端链路：缓存 RuntimeId 未命中且实时 GetRuntimeId 返回失败状态 SAFEARRAY 时，
        //    即使快照中存在“结构与 IsPassword 完全一致且 RuntimeId=[]”的节点，也绝不能当成合法空 ID 放行，必须返回 ProbeFailed
        using FixtureWpfSession fixture = await FixtureWpfSession.StartAsync(
            title: "UiaTests-M2R5-SafeArrayFail",
            bounds: "120,120,480,360");
        using var engine = new UiaEngine(workerEpoch: 1);

        ElementSnapshotSummary snap = await engine.ObserveTreeAsync(
            fixture.Identity,
            null,
            null,
            150,
            12,
            CancellationToken.None);
        ObservedElement btnSubmit = Assert.Single(
            snap.Elements,
            e => e.Fingerprint.ControlType == "Button" && e.Fingerprint.Name == "提交");

        int centerX = (btnSubmit.Fingerprint.Bounds.Left + btnSubmit.Fingerprint.Bounds.Right) / 2;
        int centerY = (btnSubmit.Fingerprint.Bounds.Top + btnSubmit.Fingerprint.Bounds.Bottom) / 2;
        var centerPt = new ScreenPx(centerX, centerY);

        // 故意在快照中构造一个合法空 RuntimeId 匹配项（结构与 IsPassword 完全一致），检验原生数组失败是否仍被严拒
        IReadOnlyList<ObservedElement> emptyRidSnapshot =
        [
            btnSubmit with
            {
                Fingerprint = btnSubmit.Fingerprint with { RuntimeId = [] }
            }
        ];

        engine.SetWrapPointElementObjectForTest((realEl, isAncestor) =>
            isAncestor
                ? realEl
                : CreateRuntimeIdFailingUiaElementProxy(realEl, () =>
                {
                    _ = SafeArrayAllocDescriptor(1, out nint psa);
                    Marshal.WriteInt16(psa, 0, 0);
                    return psa;
                }));

        UiaEngine.UiaPointProbeDetail badDimsProbe = await engine.ProbePointDetailedAsync(
            fixture.Identity,
            centerPt,
            emptyRidSnapshot,
            CancellationToken.None);
        Assert.Equal(UiaEngine.UiaPointHitKind.ProbeFailed, badDimsProbe.Kind);
        Assert.Null(badDimsProbe.Element);

        engine.SetWrapPointElementObjectForTest((realEl, isAncestor) =>
            isAncestor
                ? realEl
                : CreateRuntimeIdFailingUiaElementProxy(realEl, () =>
                {
                    nint psa = SafeArrayCreateVector(vt: 3, lLbound: 0, cElements: 2);
                    _ = SafeArrayDestroyData(psa);
                    return psa;
                }));

        UiaEngine.UiaPointProbeDetail nullDataProbe = await engine.ProbePointDetailedAsync(
            fixture.Identity,
            centerPt,
            emptyRidSnapshot,
            CancellationToken.None);
        Assert.Equal(UiaEngine.UiaPointHitKind.ProbeFailed, nullDataProbe.Kind);
        Assert.Null(nullDataProbe.Element);
    }

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayAllocDescriptor(uint cDims, out nint ppsaOut);

    [DllImport("oleaut32.dll")]
    private static extern nint SafeArrayCreateVector(ushort vt, int lLbound, uint cElements);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayDestroyData(nint psa);

    private static readonly Lazy<ConstructorInfo> RuntimeIdFailingProxyCtor = new(BuildRuntimeIdFailingProxyCtor);

    private static object CreateRuntimeIdFailingUiaElementProxy(
        object innerElement,
        Func<nint>? getRuntimeIdOverride = null) =>
        RuntimeIdFailingProxyCtor.Value.Invoke([innerElement, getRuntimeIdOverride]);

    private static ConstructorInfo BuildRuntimeIdFailingProxyCtor()
    {
        Assembly uiaAsm = typeof(UiaEngine).Assembly;
        Type iface = uiaAsm.GetType("Windows.Win32.UI.Accessibility.IUIAutomationElement")
            ?? throw new InvalidOperationException("未找到 IUIAutomationElement 接口类型。");
        Type propIdEnum = uiaAsm.GetType("Windows.Win32.UI.Accessibility.UIA_PROPERTY_ID")
            ?? throw new InvalidOperationException("未找到 UIA_PROPERTY_ID 枚举类型。");
        int runtimeIdPropVal = Convert.ToInt32(Enum.Parse(propIdEnum, "UIA_RuntimeIdPropertyId"));

        AssemblyBuilder ab = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("PhantomWin.Tests.DynUiaStubs"),
            AssemblyBuilderAccess.Run);
        ModuleBuilder mb = ab.DefineDynamicModule("DynModule");

        TypeBuilder attrTb = mb.DefineType(
            "System.Runtime.CompilerServices.IgnoresAccessChecksToAttribute",
            TypeAttributes.Public | TypeAttributes.Class,
            typeof(Attribute));
        FieldBuilder attrFld = attrTb.DefineField("AssemblyName", typeof(string), FieldAttributes.Private);
        ConstructorBuilder attrCtor = attrTb.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            [typeof(string)]);
        ILGenerator ail = attrCtor.GetILGenerator();
        ail.Emit(OpCodes.Ldarg_0);
        ail.Emit(OpCodes.Call, typeof(Attribute).GetConstructor(
            BindingFlags.NonPublic | BindingFlags.Instance,
            binder: null,
            Type.EmptyTypes,
            modifiers: null)!);
        ail.Emit(OpCodes.Ldarg_0);
        ail.Emit(OpCodes.Ldarg_1);
        ail.Emit(OpCodes.Stfld, attrFld);
        ail.Emit(OpCodes.Ret);
        Type attrType = attrTb.CreateType();
        ab.SetCustomAttribute(new CustomAttributeBuilder(
            attrType.GetConstructor([typeof(string)])!,
            ["PhantomWin.Uia"]));

        TypeBuilder tb = mb.DefineType(
            "RuntimeIdFailingUiaElementProxy",
            TypeAttributes.Public | TypeAttributes.Class,
            typeof(object),
            [iface]);
        FieldBuilder innerField = tb.DefineField("_inner", iface, FieldAttributes.Private);
        FieldBuilder overrideField = tb.DefineField("_getRuntimeIdOverride", typeof(Func<nint>), FieldAttributes.Private);
        ConstructorBuilder ctor = tb.DefineConstructor(
            MethodAttributes.Public,
            CallingConventions.Standard,
            [iface, typeof(Func<nint>)]);
        ILGenerator cil = ctor.GetILGenerator();
        cil.Emit(OpCodes.Ldarg_0);
        cil.Emit(OpCodes.Call, typeof(object).GetConstructor(Type.EmptyTypes)!);
        cil.Emit(OpCodes.Ldarg_0);
        cil.Emit(OpCodes.Ldarg_1);
        cil.Emit(OpCodes.Stfld, innerField);
        cil.Emit(OpCodes.Ldarg_0);
        cil.Emit(OpCodes.Ldarg_2);
        cil.Emit(OpCodes.Stfld, overrideField);
        cil.Emit(OpCodes.Ret);

        ConstructorInfo comExCtor = typeof(COMException).GetConstructor([typeof(string), typeof(int)])!;
        MethodInfo invokeOverrideMethod = typeof(Func<nint>).GetMethod("Invoke")!;
        foreach (MethodInfo method in iface.GetMethods())
        {
            Type[] paramTypes = method.GetParameters().Select(p => p.ParameterType).ToArray();
            MethodBuilder mbld = tb.DefineMethod(
                method.Name,
                MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final | MethodAttributes.HideBySig | MethodAttributes.NewSlot,
                method.ReturnType,
                paramTypes);
            ILGenerator il = mbld.GetILGenerator();

            if (method.Name == "GetRuntimeId")
            {
                Label throwLbl = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, overrideField);
                il.Emit(OpCodes.Brfalse_S, throwLbl);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, overrideField);
                il.Emit(OpCodes.Callvirt, invokeOverrideMethod);
                il.Emit(OpCodes.Conv_I);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(throwLbl);
                il.Emit(OpCodes.Ldstr, "Simulated live GetRuntimeId COM failure.");
                il.Emit(OpCodes.Ldc_I4, unchecked((int)0x80004005));
                il.Emit(OpCodes.Newobj, comExCtor);
                il.Emit(OpCodes.Throw);
            }
            else if (method.Name == "GetCachedPropertyValue")
            {
                Label forwardLbl = il.DefineLabel();
                Label returnNullLbl = il.DefineLabel();
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldc_I4, runtimeIdPropVal);
                il.Emit(OpCodes.Bne_Un_S, forwardLbl);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, overrideField);
                il.Emit(OpCodes.Brtrue_S, returnNullLbl);
                il.Emit(OpCodes.Ldstr, "Simulated cached RuntimeId COM failure.");
                il.Emit(OpCodes.Ldc_I4, unchecked((int)0x80004005));
                il.Emit(OpCodes.Newobj, comExCtor);
                il.Emit(OpCodes.Throw);
                il.MarkLabel(returnNullLbl);
                il.Emit(OpCodes.Ldnull);
                il.Emit(OpCodes.Ret);
                il.MarkLabel(forwardLbl);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, innerField);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Callvirt, method);
                il.Emit(OpCodes.Ret);
            }
            else
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, innerField);
                for (short i = 1; i <= paramTypes.Length; i++)
                {
                    il.Emit(OpCodes.Ldarg, i);
                }

                il.Emit(OpCodes.Callvirt, method);
                il.Emit(OpCodes.Ret);
            }

            tb.DefineMethodOverride(mbld, method);
        }

        Type proxyType = tb.CreateType();
        return proxyType.GetConstructor([iface, typeof(Func<nint>)])!;
    }

    private sealed class ZeroLineTestCaptureBackend : IWgcCaptureBackend
    {
        public bool IsDeviceHealthy() => true;

        public void ResetDeviceIfUnused(Func<bool> isPoolEmpty)
        {
        }

        public void ForceResetDevice()
        {
        }

        public IWgcCaptureSession CreateSession(
            WindowIdentity target,
            CaptureOptions options,
            CaptureDiagnosticsTracker tracker,
            TimeProvider timeProvider,
            StalenessDetector stalenessDetector) =>
            new ZeroLineTestCaptureSession(target);

        public void Dispose()
        {
        }

        private sealed class ZeroLineTestCaptureSession(WindowIdentity identity) : IWgcCaptureSession
        {
            public long Hwnd => identity.Hwnd;

            public WindowIdentity Identity => identity;

            public bool IsClosedOrDisposed { get; private set; }

            public Task<FrameReadbackData> CaptureFrameAsync(
                ScreenRect extBounds,
                ScreenRect? cropRegion,
                CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                int w = Math.Max(1, extBounds.Width);
                int h = Math.Max(1, extBounds.Height);
                byte[] pixels = new byte[w * h * 4];
                return Task.FromResult(new FrameReadbackData(
                    BgraPixels: pixels,
                    Width: w,
                    Height: h,
                    FullFrameSize: new PixelSize(w, h),
                    CropOrigin: new FramePx(0, 0),
                    Scale: 1.0,
                    Border: BorderStatus.None,
                    HasEverReceivedFrame: true,
                    NewFrameArrived: true,
                    DirtyRegionsSupported: true,
                    DirtyRegionsCount: 1,
                    HasNonEmptyDirtyRegion: true,
                    TimeSinceLastFrame: TimeSpan.Zero));
            }

            public void Dispose() => IsClosedOrDisposed = true;
        }
    }
}
