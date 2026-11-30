using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Geometry;
using PhantomWin.Ocr;
using Xunit;
using Xunit.Abstractions;

namespace PhantomWin.Tests.Ocr;

public sealed class OcrToElementMapperTests
{
    private readonly ITestOutputHelper _output;

    public OcrToElementMapperTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void FullDpiAndAwarenessMatrix_FramePxToScreenPxAndTargetLogical_RoundTripWithin1PhysicalPx()
    {
        DpiAwarenessKind[] awarenessKinds =
        [
            DpiAwarenessKind.Unaware,
            DpiAwarenessKind.SystemAware,
            DpiAwarenessKind.PerMonitorV1,
            DpiAwarenessKind.PerMonitorV2
        ];
        int[] dpis = [96, 120, 144, 192];
        (int X, int Y)[] virtualOrigins = [(0, 0), (-1920, -120), (-3840, -1080), (1920, -240)];
        (int Ox, int Oy)[] extendedBorderOffsets = [(0, 0), (7, 30), (1, 31)];
        FramePx[] cropOrigins = [new(0, 0), new(48, 24)];
        double[] scales = [1.0, 1.25, 1.5, 2.0];
        FramePx[] frameBoxes = [new(12, 18), new(123, 87), new(645, 291)];

        int totalCases = 0;

        foreach (DpiAwarenessKind awareness in awarenessKinds)
        {
            foreach (int monitorDpi in dpis)
            {
                foreach (int systemDpi in dpis)
                {
                    foreach (var (vx, vy) in virtualOrigins)
                    {
                        foreach (var (borderX, borderY) in extendedBorderOffsets)
                        {
                            var extBounds = new ScreenRect(vx, vy, vx + 1280, vy + 800);
                            var clientOrigin = new ScreenPx(vx + borderX, vy + borderY);

                            foreach (FramePx cropOrigin in cropOrigins)
                            {
                                foreach (double scale in scales)
                                {
                                    var geometry = new FrameGeometry(
                                        FrameId: "f-matrix",
                                        WindowRef: new WindowRef("w-matrix"),
                                        GeometryVersion: 1,
                                        ExtFrameBounds: extBounds,
                                        ClientOrigin: clientOrigin,
                                        ContentSize: new PixelSize(1280, 800),
                                        CropOrigin: cropOrigin,
                                        Scale: scale,
                                        MonitorDpi: monitorDpi,
                                        SystemDpi: systemDpi,
                                        TargetAwareness: awareness);

                                    foreach (FramePx tl in frameBoxes)
                                    {
                                        var br = new FramePx(tl.X + 84, tl.Y + 28);
                                        MappedOcrRegion mapped = OcrToElementMapper.MapRegion("确定", tl, br, geometry);

                                        // 1. FramePx -> ScreenPx -> FramePx 往返误差 <= 1 物理像素
                                        FramePx backFrame = OcrToElementMapper.ScreenToFrame(mapped.ScreenCenter, geometry);
                                        ScreenPx backScreen = OcrToElementMapper.FrameToScreen(backFrame, geometry);
                                        Assert.True(Math.Abs(backScreen.X - mapped.ScreenCenter.X) <= 1,
                                            $"Screen 往返 X 误差 > 1px: {awareness}, scale={scale}, in={mapped.ScreenCenter}, out={backScreen}");
                                        Assert.True(Math.Abs(backScreen.Y - mapped.ScreenCenter.Y) <= 1,
                                            $"Screen 往返 Y 误差 > 1px: {awareness}, scale={scale}, in={mapped.ScreenCenter}, out={backScreen}");

                                        // 2. FramePx -> ClientPx -> TargetLogical -> ScreenPx 往返误差 <= 1 物理像素
                                        TargetLogical logical = OcrToElementMapper.FrameToTargetLogical(mapped.FrameCenter, geometry);
                                        Assert.Equal(mapped.TargetLogicalCenter, logical);
                                        ScreenPx screenFromLogical = OcrToElementMapper.TargetLogicalToScreen(logical, geometry);
                                        Assert.True(Math.Abs(screenFromLogical.X - mapped.ScreenCenter.X) <= 1,
                                            $"TargetLogical 往返 X 误差 > 1px: {awareness}, mon={monitorDpi}, sys={systemDpi}, scale={scale}, expected={mapped.ScreenCenter}, actual={screenFromLogical}");
                                        Assert.True(Math.Abs(screenFromLogical.Y - mapped.ScreenCenter.Y) <= 1,
                                            $"TargetLogical 往返 Y 误差 > 1px: {awareness}, mon={monitorDpi}, sys={systemDpi}, scale={scale}, expected={mapped.ScreenCenter}, actual={screenFromLogical}");

                                        // 3. 验证与 PhantomWin.Core 几何公式一致性
                                        ScreenPx expectedScreenCenter = CoordinateConverter.FrameToScreen(mapped.FrameCenter, geometry);
                                        Assert.Equal(expectedScreenCenter, mapped.ScreenCenter);

                                        totalCases++;
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        _output.WriteLine($"全矩阵 DPI/感知/负坐标/边框/缩放验证完成，总计 {totalCases} 组全部 <= 1 物理像素误差。");
        Assert.True(totalCases >= 4000);
    }

    [Fact]
    public async Task EndToEndOcrToMapper_RealRecognizedChineseButton_CrossConfirmsWithElementFromPoint()
    {
        const int width = 480;
        const int height = 160;
        byte[] pixels = OffscreenBgraTextRenderer.Render(
            width,
            height,
            [new("确定提交", 80, 52, FontHeightPx: 28)]);

        using var engine = new WindowsMediaOcrEngine();
        OcrRecognitionResult ocr = await engine.RecognizeDetailedAsync(pixels, width, height);
        OcrLineHit line = Assert.Single(ocr.Lines);
        Assert.Equal("确定提交", line.Text);

        var geometry = CreateGeometry(extLeft: -1920, extTop: -120, borderX: 7, borderY: 30);
        var mapper = new OcrToElementMapper();

        // 计算期望屏幕按钮边界（包裹 OCR 区域）
        MappedOcrRegion preview = OcrToElementMapper.MapRegion(line.Text, line.TopLeft, line.BottomRight, geometry);
        var buttonBounds = new ScreenRect(
            preview.ScreenBounds.Left - 12,
            preview.ScreenBounds.Top - 8,
            preview.ScreenBounds.Right + 12,
            preview.ScreenBounds.Bottom + 8);
        var button = MakeElement(1, 5, [101, 5], "Button", "btnSubmit", "确定提交", buttonBounds, [ActionKind.Invoke]);
        var scrollPane = MakeElement(1, 2, [101, 2], "Pane", "scrollHost", string.Empty,
            new ScreenRect(-1920, -120, -1400, 100), [ActionKind.Scroll]);

        OcrBoundTarget bound = await mapper.BindAsync(
            line,
            geometry,
            elementFromPointAsync: (pt, _) => Task.FromResult<ObservedElement?>(Contains(buttonBounds, pt) ? button : null),
            candidateElements: [scrollPane, button],
            frameTrust: ocr.FrameTrust,
            expectedWindowGeneration: 1);

        Assert.True(bound.IsActionable, bound.DiagnosticMessage);
        Assert.Equal(ErrorCode.None, bound.ErrorCode);
        Assert.Equal(OcrBindingRejectionReason.None, bound.RejectionReason);
        Assert.Equal(button, bound.Target);
    }

    [Fact]
    public async Task BindAsync_RejectsUnconfirmedNonInteractiveUntrustedPasswordDisabledAndMismatchedTargets()
    {
        var geometry = CreateGeometry();
        var mapper = new OcrToElementMapper();
        var ocrTopLeft = new FramePx(100, 50);
        var ocrBottomRight = new FramePx(180, 80);
        var matchingBounds = new ScreenRect(90, 45, 190, 85);

        // 1. 无法与 UIA 交叉确认（ElementFromPoint 返回 null，如纯 Canvas 自绘）
        OcrBoundTarget noMatch = await mapper.BindAsync(
            "确定", ocrTopLeft, ocrBottomRight, geometry,
            elementFromPointAsync: (_, _) => Task.FromResult<ObservedElement?>(null));
        Assert.False(noMatch.IsActionable);
        Assert.Null(noMatch.Target);
        Assert.Equal(OcrBindingRejectionReason.NoUiaMatch, noMatch.RejectionReason);
        Assert.Equal(ErrorCode.ERR_STALE_TARGET, noMatch.ErrorCode);

        // 2. 命中不可交互 UIA 元素（如静态 Text 且无 SupportedActions）
        ObservedElement staticLabel = MakeElement(1, 10, [1, 10], "Text", "lblOk", "确定", matchingBounds, []);
        OcrBoundTarget nonInteractive = await mapper.BindAsync(
            "确定", ocrTopLeft, ocrBottomRight, geometry,
            elementFromPointAsync: (_, _) => Task.FromResult<ObservedElement?>(staticLabel));
        Assert.False(nonInteractive.IsActionable);
        Assert.Null(nonInteractive.Target);
        Assert.Equal(OcrBindingRejectionReason.NotInteractiveElement, nonInteractive.RejectionReason);
        Assert.Equal(ErrorCode.ERR_PATTERN_UNAVAILABLE, nonInteractive.ErrorCode);

        // 3. 非 Trusted 抓屏帧（如非托管 Chromium UntrustedOccluded）绝不生成可操作目标
        ObservedElement validBtn = MakeElement(1, 11, [1, 11], "Button", "btnOk", "确定", matchingBounds, [ActionKind.Invoke]);
        OcrBoundTarget untrusted = await mapper.BindAsync(
            "确定", ocrTopLeft, ocrBottomRight, geometry,
            elementFromPointAsync: (_, _) => Task.FromResult<ObservedElement?>(validBtn),
            frameTrust: FrameTrust.UntrustedOccluded);
        Assert.False(untrusted.IsActionable);
        Assert.Null(untrusted.Target);
        Assert.Equal(OcrBindingRejectionReason.UntrustedFrame, untrusted.RejectionReason);

        // 4. 密码框控件绝对禁止绑定
        ObservedElement pwdBox = MakeElement(1, 12, [1, 12], "Edit", "txtPwd", "确定", matchingBounds, [ActionKind.SetText], isPassword: true);
        OcrBoundTarget pwdRejected = await mapper.BindAsync(
            "确定", ocrTopLeft, ocrBottomRight, geometry,
            elementFromPointAsync: (_, _) => Task.FromResult<ObservedElement?>(pwdBox));
        Assert.False(pwdRejected.IsActionable);
        Assert.Equal(OcrBindingRejectionReason.SensitivePasswordTarget, pwdRejected.RejectionReason);
        Assert.Equal(ErrorCode.ERR_SENSITIVE_TARGET, pwdRejected.ErrorCode);

        // 5. 禁用或离屏控件拒收
        ObservedElement disabledBtn = MakeElement(1, 13, [1, 13], "Button", "btnDis", "确定", matchingBounds, [ActionKind.Invoke], isEnabled: false);
        OcrBoundTarget disabledRejected = await mapper.BindAsync(
            "确定", ocrTopLeft, ocrBottomRight, geometry,
            elementFromPointAsync: (_, _) => Task.FromResult<ObservedElement?>(disabledBtn));
        Assert.False(disabledRejected.IsActionable);
        Assert.Equal(ErrorCode.ERR_ELEMENT_DISABLED, disabledRejected.ErrorCode);

        // 6. 文本不匹配（OCR 与 UIA 语义矛盾）拒收
        ObservedElement cancelBtn = MakeElement(1, 14, [1, 14], "Button", "btnCancel", "取消", matchingBounds, [ActionKind.Invoke]);
        OcrBoundTarget mismatch = await mapper.BindAsync(
            "确定", ocrTopLeft, ocrBottomRight, geometry,
            elementFromPointAsync: (_, _) => Task.FromResult<ObservedElement?>(cancelBtn));
        Assert.False(mismatch.IsActionable);
        Assert.Equal(OcrBindingRejectionReason.TextMismatch, mismatch.RejectionReason);

        // 7. 窗口代数不匹配拒收
        OcrBoundTarget staleGen = await mapper.BindAsync(
            "确定", ocrTopLeft, ocrBottomRight, geometry,
            elementFromPointAsync: (_, _) => Task.FromResult<ObservedElement?>(validBtn),
            expectedWindowGeneration: 99);
        Assert.False(staleGen.IsActionable);
        Assert.Equal(ErrorCode.ERR_STALE_WINDOW, staleGen.ErrorCode);

        // 8. 默认严格模式下无 Name/SafeValuePreview 的空文本 UIA 元素拒收（防止未命名容器误绑定）
        ObservedElement unnamedBtn = MakeElement(1, 15, [1, 15], "Button", "btnUnnamed", "", matchingBounds, [ActionKind.Invoke]);
        OcrBoundTarget unnamedRejected = await mapper.BindAsync(
            "确定", ocrTopLeft, ocrBottomRight, geometry,
            elementFromPointAsync: (_, _) => Task.FromResult<ObservedElement?>(unnamedBtn));
        Assert.False(unnamedRejected.IsActionable);
        Assert.Equal(OcrBindingRejectionReason.NoUiaMatch, unnamedRejected.RejectionReason);
    }

    [Fact]
    public async Task BindAsync_RejectsOverlappingMultiCandidatesSpanningControlsDuplicatesAndTextAmbiguity()
    {
        var geometry = CreateGeometry();
        var mapper = new OcrToElementMapper();

        // 场景 A：候选列表中存在两个空间重叠的交互按钮
        var btnA = MakeElement(1, 20, [1, 20], "Button", "b1", "确定", new ScreenRect(100, 40, 180, 80), [ActionKind.Invoke]);
        var btnB = MakeElement(1, 21, [1, 21], "Button", "b2", "确定", new ScreenRect(120, 45, 200, 85), [ActionKind.Invoke]);

        OcrBoundTarget overlapRejected = await mapper.BindAsync(
            "确定",
            new FramePx(125, 50),
            new FramePx(175, 76),
            geometry,
            elementFromPointAsync: (_, _) => Task.FromResult<ObservedElement?>(btnA),
            candidateElements: [btnA, btnB]);

        Assert.False(overlapRejected.IsActionable);
        Assert.Null(overlapRejected.Target);
        Assert.Equal(OcrBindingRejectionReason.MultipleOverlappingCandidates, overlapRejected.RejectionReason);
        Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, overlapRejected.ErrorCode);

        // 场景 B：一条宽 OCR 框横跨左右并排的两个按钮，多点探针分别命中左按钮与右按钮
        var leftBtn = MakeElement(1, 22, [1, 22], "Button", "left", "确定", new ScreenRect(100, 40, 160, 80), [ActionKind.Invoke]);
        var rightBtn = MakeElement(1, 23, [1, 23], "Button", "right", "取消", new ScreenRect(170, 40, 230, 80), [ActionKind.Invoke]);

        OcrBoundTarget spanningRejected = await mapper.BindAsync(
            "确定 取消",
            new FramePx(105, 48),
            new FramePx(225, 72),
            geometry,
            elementFromPointAsync: (pt, _) =>
            {
                if (Contains(leftBtn.Fingerprint.Bounds, pt)) return Task.FromResult<ObservedElement?>(leftBtn);
                if (Contains(rightBtn.Fingerprint.Bounds, pt)) return Task.FromResult<ObservedElement?>(rightBtn);
                return Task.FromResult<ObservedElement?>(null);
            });

        Assert.False(spanningRejected.IsActionable);
        Assert.Null(spanningRejected.Target);
        Assert.Equal(OcrBindingRejectionReason.MultipleOverlappingCandidates, spanningRejected.RejectionReason);
        Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, spanningRejected.ErrorCode);

        // 场景 C：批量绑定中两条 OCR 结果落到同一个 UIA 按钮上（重复结果拒收）
        var singleBtn = MakeElement(1, 24, [1, 24], "Button", "bigBtn", "确定", new ScreenRect(100, 40, 240, 120), [ActionKind.Invoke]);
        IReadOnlyList<OcrLineHit> duplicateHits =
        [
            new("确定", "确 定", new FramePx(120, 50), new FramePx(170, 72), []),
            new("确定", "确 定", new FramePx(120, 85), new FramePx(170, 108), [])
        ];

        IReadOnlyList<OcrBoundTarget> batchResult = await mapper.BindBatchAsync(
            duplicateHits,
            geometry,
            elementFromPointAsync: (pt, _) => Task.FromResult<ObservedElement?>(Contains(singleBtn.Fingerprint.Bounds, pt) ? singleBtn : null));

        Assert.Equal(2, batchResult.Count);
        Assert.All(batchResult, item =>
        {
            Assert.False(item.IsActionable);
            Assert.Null(item.Target);
            Assert.Equal(OcrBindingRejectionReason.DuplicateOcrResult, item.RejectionReason);
            Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, item.ErrorCode);
        });

        // 场景 D：按文本查询匹配到两处相同文本的歧义目标
        var firstOk = MakeElement(1, 25, [1, 25], "Button", "ok1", "确定", new ScreenRect(100, 40, 180, 75), [ActionKind.Invoke]);
        var secondOk = MakeElement(1, 26, [1, 26], "Button", "ok2", "确定", new ScreenRect(100, 200, 180, 235), [ActionKind.Invoke]);
        IReadOnlyList<OcrLineHit> twoOkHits =
        [
            new("确定", "确 定", new FramePx(110, 46), new FramePx(165, 68), []),
            new("确定", "确 定", new FramePx(110, 206), new FramePx(165, 228), [])
        ];

        OcrBoundTarget textAmbiguous = await mapper.FindUniqueByTextAsync(
            "确定",
            twoOkHits,
            geometry,
            candidateElements: [firstOk, secondOk]);

        Assert.False(textAmbiguous.IsActionable);
        Assert.Null(textAmbiguous.Target);
        Assert.Equal(OcrBindingRejectionReason.TextAmbiguity, textAmbiguous.RejectionReason);
        Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, textAmbiguous.ErrorCode);
    }

    private static FrameGeometry CreateGeometry(
        int extLeft = 0,
        int extTop = 0,
        int borderX = 0,
        int borderY = 0,
        double scale = 1.0,
        int monitorDpi = 96,
        int systemDpi = 96,
        DpiAwarenessKind awareness = DpiAwarenessKind.PerMonitorV2) =>
        new(
            FrameId: "f-test",
            WindowRef: new WindowRef("w-test"),
            GeometryVersion: 1,
            ExtFrameBounds: new ScreenRect(extLeft, extTop, extLeft + 1000, extTop + 700),
            ClientOrigin: new ScreenPx(extLeft + borderX, extTop + borderY),
            ContentSize: new PixelSize(1000, 700),
            CropOrigin: new FramePx(0, 0),
            Scale: scale,
            MonitorDpi: monitorDpi,
            SystemDpi: systemDpi,
            TargetAwareness: awareness);

    private static ObservedElement MakeElement(
        int snapshotSeq,
        int index,
        int[] runtimeId,
        string controlType,
        string automationId,
        string name,
        ScreenRect bounds,
        IReadOnlyList<ActionKind> actions,
        bool isEnabled = true,
        bool isOffscreen = false,
        bool isPassword = false) =>
        new(
            Ref: new ElementRef(snapshotSeq, index),
            Fingerprint: new ElementFingerprint(
                RuntimeId: runtimeId,
                ControlType: controlType,
                AutomationId: automationId,
                Name: name,
                AncestorPathHash: $"hash-{index}",
                WindowGeneration: 1,
                Bounds: bounds),
            IsEnabled: isEnabled,
            IsOffscreen: isOffscreen,
            IsPassword: isPassword,
            SupportedActions: actions);

    private static bool Contains(ScreenRect rect, ScreenPx pt) =>
        pt.X >= rect.Left && pt.X <= rect.Right && pt.Y >= rect.Top && pt.Y <= rect.Bottom;

    [Fact]
    public async Task BindAsync_RejectsNullPointProbe_OutOfSnapshotRef_DuplicateRuntimeId_AndSideProbeMismatch()
    {
        var geometry = CreateGeometry();
        var mapper = new OcrToElementMapper();
        var tl = new FramePx(105, 45);
        var br = new FramePx(175, 75);
        var bounds = new ScreenRect(100, 40, 180, 80);

        // 1. 实时 ElementFromPoint 返回 null（遮挡/跨窗/被快照截断），禁止退回空间重叠候选放行（Codex P1-2）
        ObservedElement snapBtn = MakeElement(1, 2, [10, 2], "Button", "btnOk", "确定", bounds, [ActionKind.Invoke]);
        OcrBoundTarget nullProbeRejected = await mapper.BindAsync(
            "确定",
            tl,
            br,
            geometry,
            elementFromPointAsync: (_, _) => Task.FromResult<ObservedElement?>(null),
            candidateElements: [snapBtn]);
        Assert.False(nullProbeRejected.IsActionable);
        Assert.Null(nullProbeRejected.Target);
        Assert.Equal(OcrBindingRejectionReason.NoUiaMatch, nullProbeRejected.RejectionReason);
        Assert.Equal(ErrorCode.ERR_STALE_TARGET, nullProbeRejected.ErrorCode);

        // 2a. 点位误携占位引用 s1:e1 与同快照内另一个控件(删除按钮)碰撞时，必须拒绝错绑
        ObservedElement deleteS1E1 = MakeElement(1, 1, [10, 1], "Button", "btnDelete", "删除", new ScreenRect(10, 10, 80, 40), [ActionKind.Invoke]);
        ObservedElement outOfSnapshotPlaceholder = MakeElement(1, 1, [10, 99], "Button", "btnOk", "确定", bounds, [ActionKind.Invoke]);
        OcrBoundTarget collidingRejected = await mapper.BindAsync(
            "确定",
            tl,
            br,
            geometry,
            elementFromPointAsync: (_, _) => Task.FromResult<ObservedElement?>(outOfSnapshotPlaceholder),
            candidateElements: [deleteS1E1]);
        Assert.False(collidingRejected.IsActionable);
        Assert.Null(collidingRejected.Target);
        Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, collidingRejected.ErrorCode);

        // 2b. 点位返回不在快照内的截断引用(s1:e99)或未绑定占位(0:0)时，必须以 ERR_STALE_TARGET 拒收
        ObservedElement truncatedOutOfSnap = MakeElement(1, 99, [10, 99], "Button", "btnOk", "确定", bounds, [ActionKind.Invoke]);
        OcrBoundTarget truncatedRejected = await mapper.BindAsync(
            "确定",
            tl,
            br,
            geometry,
            elementFromPointAsync: (_, _) => Task.FromResult<ObservedElement?>(truncatedOutOfSnap),
            candidateElements: [deleteS1E1]);
        Assert.False(truncatedRejected.IsActionable);
        Assert.Null(truncatedRejected.Target);
        Assert.Equal(ErrorCode.ERR_STALE_TARGET, truncatedRejected.ErrorCode);

        ObservedElement zeroRefProbed = new(
            Ref: default,
            Fingerprint: truncatedOutOfSnap.Fingerprint,
            IsEnabled: true,
            IsOffscreen: false,
            IsPassword: false,
            SupportedActions: [ActionKind.Invoke]);
        OcrBoundTarget zeroRefRejected = await mapper.BindAsync(
            "确定",
            tl,
            br,
            geometry,
            elementFromPointAsync: (_, _) => Task.FromResult<ObservedElement?>(zeroRefProbed));
        Assert.False(zeroRefRejected.IsActionable);
        Assert.Null(zeroRefRejected.Target);
        Assert.Equal(ErrorCode.ERR_STALE_TARGET, zeroRefRejected.ErrorCode);

        // 3. 快照内存在重复 RuntimeId 时必须拒收为歧义
        ObservedElement dup1 = MakeElement(2, 5, [10, 5], "Button", "ok1", "确定", bounds, [ActionKind.Invoke]);
        ObservedElement dup2 = MakeElement(2, 6, [10, 5], "Button", "ok2", "确定", new ScreenRect(220, 40, 300, 80), [ActionKind.Invoke]);
        OcrBoundTarget dupRuntimeRejected = await mapper.BindAsync(
            "确定",
            tl,
            br,
            geometry,
            elementFromPointAsync: (_, _) => Task.FromResult<ObservedElement?>(dup1),
            candidateElements: [dup1, dup2]);
        Assert.False(dupRuntimeRejected.IsActionable);
        Assert.Null(dupRuntimeRejected.Target);
        Assert.Equal(ErrorCode.ERR_AMBIGUOUS_TARGET, dupRuntimeRejected.ErrorCode);

        // 4. 中心探针命中静态文本而侧探针命中另一可交互按钮时，禁止错绑，必须拒收
        ObservedElement centerStatic = MakeElement(3, 1, [20, 1], "Text", "lbl", "确定", bounds, []);
        ObservedElement sideBtn = MakeElement(3, 2, [20, 2], "Button", "sideBtn", "确定", new ScreenRect(100, 40, 220, 80), [ActionKind.Invoke]);
        OcrBoundTarget sideMismatch = await mapper.BindAsync(
            "确定",
            new FramePx(105, 45),
            new FramePx(215, 75),
            geometry,
            elementFromPointAsync: (pt, _) => Task.FromResult<ObservedElement?>(pt.X == 160 ? centerStatic : sideBtn),
            candidateElements: [centerStatic, sideBtn]);
        Assert.False(sideMismatch.IsActionable);
        Assert.Null(sideMismatch.Target);
    }
}
