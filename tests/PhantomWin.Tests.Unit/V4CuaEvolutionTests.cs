using System.Text.Json;
using ModelContextProtocol.Protocol;
using PhantomWin.Capture;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Host.Registry;
using PhantomWin.Host.Tools;
using PhantomWin.Uia;
using PhantomWin.Worker;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed class V4CuaEvolutionTests
{
    [Fact]
    public void ImageProcessor_DownscaleCropAndDiffRatio_AreAccurate()
    {
        const int w = 2560;
        const int h = 1440;
        byte[] bgra = new byte[w * h * 4];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 40;     // B
            bgra[i + 1] = 80; // G
            bgra[i + 2] = 120;// R
            bgra[i + 3] = 255;// A
        }

        // 1. 超过 maxEdge=1280 时等比缩放为 1280x720 (Scale=0.5)
        ScaledBgraImage scaled = ImageProcessor.DownscaleBgra(bgra, w, h, maxEdge: 1280);
        Assert.Equal(1280, scaled.Width);
        Assert.Equal(720, scaled.Height);
        Assert.Equal(0.5, scaled.Scale, precision: 3);
        Assert.Equal(40, scaled.BgraPixels[0]);
        Assert.Equal(80, scaled.BgraPixels[1]);
        Assert.Equal(120, scaled.BgraPixels[2]);

        // 2. 未超限时原样透传 (Scale=1.0)
        ScaledBgraImage unchanged = ImageProcessor.DownscaleBgra(scaled.BgraPixels, 1280, 720, maxEdge: 1280);
        Assert.Equal(1280, unchanged.Width);
        Assert.Equal(720, unchanged.Height);
        Assert.Equal(1.0, unchanged.Scale);

        // 3. ROI 裁剪安全越界钳位
        (byte[] cropped, int cl, int ct, int cw, int ch) = ImageProcessor.CropBgra(scaled.BgraPixels, 1280, 720, 1200, 680, 300, 200);
        Assert.Equal(1200, cl);
        Assert.Equal(680, ct);
        Assert.Equal(80, cw);
        Assert.Equal(40, ch);
        Assert.Equal(cw * ch * 4, cropped.Length);

        // 4. 像素差异率精确检测：同帧 0.0，改动 25% 区域约为 0.25，尺寸不同为 1.0
        byte[] after = new byte[100 * 100 * 4];
        byte[] before = new byte[100 * 100 * 4];
        Assert.Equal(0.0, ImageProcessor.ComputePixelDiffRatio(before, 100, 100, after, 100, 100));

        for (int y = 0; y < 50; y++)
        {
            for (int x = 0; x < 50; x++)
            {
                int idx = ((y * 100) + x) * 4;
                after[idx + 2] = 255;
            }
        }

        double ratio = ImageProcessor.ComputePixelDiffRatio(before, 100, 100, after, 100, 100);
        Assert.InRange(ratio, 0.24, 0.26);
        Assert.Equal(1.0, ImageProcessor.ComputePixelDiffRatio(before, 100, 100, after, 80, 100));
    }

    [Fact]
    public void SomOverlayRenderer_DrawsCrispBoxesAndBadges_WithoutMutatingSource()
    {
        const int w = 640;
        const int h = 400;
        byte[] src = new byte[w * h * 4];
        Array.Fill<byte>(src, 240);

        SomMarkEntry[] marks =
        [
            new(1, "uia", new ElementRef(1, 1), "Button", "确定", new FramePx(150, 100), new FramePx(100, 80), new FramePx(200, 120), new ScreenRect(100, 80, 200, 120), [ActionKind.Invoke]),
            new(2, "uia", new ElementRef(1, 2), "Edit", "输入框", new FramePx(155, 105), new FramePx(102, 82), new FramePx(240, 124), new ScreenRect(102, 82, 240, 124), [ActionKind.SetText]),
            new(3, "ocr", null, "OcrText", "单元格A1", new FramePx(320, 200), new FramePx(280, 185), new FramePx(360, 215), new ScreenRect(280, 185, 360, 215), [ActionKind.Click])
        ];

        byte[] rendered = SomOverlayRenderer.RenderAnnotations(src, w, h, marks, imageScale: 1.0);

        // 源缓冲区必须零篡改
        Assert.All(src, b => Assert.Equal(240, b));

        // 渲染后与源图产生可见像素变化（绘制了边框与编号徽章）
        double diff = ImageProcessor.ComputePixelDiffRatio(src, w, h, rendered, w, h);
        Assert.True(diff > 0.005, $"期望绘制 SoM 标注产生明显像素变化，实际 diff={diff}");

        // 按钮 1 左上角边框像素应呈红色 (#E53935 -> B=0x35, G=0x39, R=0xE5)
        int edgeIdx = ((100 * w) + 100) * 4;
        Assert.Equal(0x35, rendered[edgeIdx]);
        Assert.Equal(0x39, rendered[edgeIdx + 1]);
        Assert.Equal(0xE5, rendered[edgeIdx + 2]);
    }

    [Fact]
    public void Contracts_V4Models_RoundTripCleanly_AndPreserve27ErrorCodes()
    {
        Assert.Equal(27, Enum.GetValues<ErrorCode>().Length);

        var id = new WindowIdentity(1, "Default", 1234, 638900000000000000L, 0x2222L, 1, 1);
        var mark = new SomMarkEntry(
            7, "uia", new ElementRef(2, 5), "Button", "保存",
            new FramePx(120, 40), new FramePx(90, 25), new FramePx(150, 55),
            new ScreenRect(90, 25, 150, 55), [ActionKind.Invoke, ActionKind.Click]);
        var delta = new VisualDeltaReport(true, true, 0.1234, "sha256-a", "sha256-b", "f2", 1280, 720, 0.5, "changed");

        var dragPayload = new ExecuteActionPayload(
            Target: id,
            ElementRef: default,
            Action: ActionKind.Drag,
            FramePoint: new FramePx(10, 20),
            EndFramePoint: new FramePx(100, 200),
            DeliveryMode: "auto",
            DragSteps: 12,
            DragDurationMs: 150);

        var batchPayload = new ExecuteActionBatchPayload(
            Target: id,
            Steps:
            [
                new BatchActionStep("op1", dragPayload, 0),
                new BatchActionStep("op2", null, 35),
                new BatchActionStep("op3", new ExecuteActionPayload(id, default, ActionKind.ScrollWheel, WheelDeltaY: -3, WheelDeltaX: 1, DeliveryMode: "background"), 0)
            ],
            AllowFocusFallback: true,
            RestoreFocus: true,
            DeliveryMode: "foreground");

        var batchResult = new ExecuteActionBatchResult(
            AllSucceeded: true,
            CompletedCount: 3,
            FocusSwitchCount: 1,
            Results:
            [
                new OperationResult(new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, "op1", new WindowRef("w1"), 1, 1), true, true, "Tier4-DirectFallback", GuardVerdict.Clean, "ok")
            ],
            Detail: "done");

        AssertRoundTrip(mark, PhantomWinJsonContext.Default.SomMarkEntry);
        AssertRoundTrip(delta, PhantomWinJsonContext.Default.VisualDeltaReport);
        AssertRoundTrip(dragPayload, PhantomWinJsonContext.Default.ExecuteActionPayload);
        AssertRoundTrip(batchPayload, PhantomWinJsonContext.Default.ExecuteActionBatchPayload);
        AssertRoundTrip(batchResult, PhantomWinJsonContext.Default.ExecuteActionBatchResult);
    }

    [Fact]
    public void ObservedFrameCache_StoresAndRetrievesSomMarksAndImageScale()
    {
        var cache = new ObservedFrameCache();
        var wref = new WindowRef("w_som");
        var geo = new FrameGeometry(
            "f_som_1", wref, 1,
            new ScreenRect(0, 0, 2560, 1440), new ScreenPx(0, 0),
            new PixelSize(2560, 1440), new FramePx(0, 0),
            1.0, 96, 96, DpiAwarenessKind.PerMonitorV2);

        SomMarkEntry[] marks =
        [
            new(1, "uia", new ElementRef(1, 3), "Edit", "搜索", new FramePx(200, 60), new FramePx(100, 40), new FramePx(300, 80), new ScreenRect(100, 40, 300, 80), [ActionKind.SetText]),
            new(2, "ocr", null, "OcrText", "发送", new FramePx(500, 60), new FramePx(460, 40), new FramePx(540, 80), new ScreenRect(460, 40, 540, 80), [ActionKind.Click])
        ];

        cache.Store(wref, windowGeneration: 1, workerEpoch: 1, geo, FrameTrust.Trusted, "sha256-som", imageScale: 0.5, imageWidth: 1280, imageHeight: 720, somMarks: marks);

        Assert.True(cache.TryGet(wref, "f_som_1", currentGeneration: 1, expectedWorkerEpoch: 1, out CachedObservedFrame? cached, out FrameCacheMissReason miss));
        Assert.Equal(FrameCacheMissReason.None, miss);
        Assert.NotNull(cached);
        Assert.Equal(0.5, cached!.ImageScale);
        Assert.Equal(1280, cached.ImageWidth);
        Assert.Equal(720, cached.ImageHeight);
        Assert.NotNull(cached.SomMarks);
        Assert.Equal(2, cached.SomMarks!.Count);
        Assert.Equal("搜索", cached.SomMarks[1].Label);
        Assert.Equal(new FramePx(500, 60), cached.SomMarks[2].FrameCenter);
    }

    [Fact]
    public void CompactFormatter_ToToolResultWithImage_AttachesImageContentBlockAndPreservesStructuredPayload()
    {
        byte[] fakePng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];
        string b64 = Convert.ToBase64String(fakePng);

        var structured = new { status = "Ok", imageAttached = true, imageBase64Png = b64 };
        var textOnly = new { status = "Ok", imageAttached = true, imageBase64Png = (string?)null };

        CallToolResult result = CompactFormatter.ToToolResultWithImage(textOnly, structured, fakePng, "image/png");

        Assert.Equal(2, result.Content.Count);
        TextContentBlock textBlock = Assert.IsType<TextContentBlock>(result.Content[0]);
        ImageContentBlock imgBlock = Assert.IsType<ImageContentBlock>(result.Content[1]);

        Assert.DoesNotContain(b64, textBlock.Text);
        Assert.Equal("image/png", imgBlock.MimeType);
        Assert.Equal(fakePng, imgBlock.DecodedData.ToArray());
        Assert.True(result.StructuredContent.HasValue);
        Assert.Equal(b64, result.StructuredContent!.Value.GetProperty("imageBase64Png").GetString());
    }

    [Fact]
    public void Worker_FilterInteractiveElements_DropsUnnamedContainersAndKeepsActionableControls()
    {
        ObservedElement[] all =
        [
            new(new ElementRef(1, 1), new ElementFingerprint([1], "Pane", "", "", "root", 1, new ScreenRect(0, 0, 800, 600)), true, false, false, [], null),
            new(new ElementRef(1, 2), new ElementFingerprint([2], "Group", "", "", "root/g", 1, new ScreenRect(0, 0, 400, 300)), true, false, false, [ActionKind.Scroll], null),
            new(new ElementRef(1, 6), new ElementFingerprint([6], "Group", "", "", "root/g2", 1, new ScreenRect(0, 0, 400, 300)), true, false, false, [ActionKind.ScrollIntoView], null),
            new(new ElementRef(1, 7), new ElementFingerprint([7], "Image", "", "", "root/img", 1, new ScreenRect(10, 10, 50, 50)), true, false, false, [ActionKind.ScrollIntoView], null),
            new(new ElementRef(1, 3), new ElementFingerprint([3], "Button", "btnOk", "确定", "root/b", 1, new ScreenRect(10, 10, 90, 40)), true, false, false, [ActionKind.Invoke], null),
            new(new ElementRef(1, 4), new ElementFingerprint([4], "Edit", "txtName", "名称", "root/e", 1, new ScreenRect(10, 50, 200, 80)), true, false, false, [ActionKind.SetText], "abc"),
            new(new ElementRef(1, 5), new ElementFingerprint([5], "Button", "btnHidden", "隐藏", "root/h", 1, new ScreenRect(0, 0, 10, 10)), true, true, false, [ActionKind.Invoke], null)
        ];

        IReadOnlyList<ObservedElement> interactive = VisionObservationService.FilterInteractiveElements(all);

        Assert.Equal(2, interactive.Count);
        Assert.Contains(interactive, e => e.Fingerprint.AutomationId == "btnOk");
        Assert.Contains(interactive, e => e.Fingerprint.AutomationId == "txtName");
    }

    [Fact]
    public void WorkerBgraDeltaCache_EnforcesByteBudgetAndSkipsOversizedFrames()
    {
        var cache = new WorkerBgraDeltaCache(maxEntries: 4, maxTotalBytes: 100);

        cache.Store("h1", 4, 1, new byte[40]);
        cache.Store("h2", 4, 1, new byte[40]);
        Assert.Equal(2, cache.Count);
        Assert.Equal(80, cache.CurrentTotalBytes);

        // 第三帧加入后总字节为 120 > 100，应淘汰最老的 h1
        cache.Store("h3", 4, 1, new byte[40]);
        Assert.False(cache.TryGet("h1", out _));
        Assert.True(cache.TryGet("h2", out _));
        Assert.True(cache.TryGet("h3", out _));
        Assert.Equal(80, cache.CurrentTotalBytes);

        // 单帧超预算（120 > 100）应跳过且不驱逐已有缓存
        cache.Store("h_huge", 10, 3, new byte[120]);
        Assert.False(cache.TryGet("h_huge", out _));
        Assert.Equal(2, cache.Count);
        Assert.Equal(80, cache.CurrentTotalBytes);

        // 覆盖已有哈希时字节统计保持准确
        cache.Store("h2", 2, 1, new byte[20]);
        Assert.Equal(60, cache.CurrentTotalBytes);
    }

    [Fact]
    public void V41_FlowStepSpec_WaitMsAliasesAndOptionalSecurityInvariants()
    {
        var specMs = new PhantomWinMcpTools.FlowStepSpec("wait_ms", Ms: 950);
        var specDur = new PhantomWinMcpTools.FlowStepSpec("wait_ms", DurationMs: 1200);
        var specDelay = new PhantomWinMcpTools.FlowStepSpec("wait_ms", DelayMs: 600, Ms: 950);
        var specTooBig = new PhantomWinMcpTools.FlowStepSpec("wait_ms", Ms: 9999);
        var specDefault = new PhantomWinMcpTools.FlowStepSpec("wait_ms");

        Assert.Equal(950, PhantomWinMcpTools.ResolveWaitMs(specMs, 150));
        Assert.Equal(1200, PhantomWinMcpTools.ResolveWaitMs(specDur, 150));
        Assert.Equal(600, PhantomWinMcpTools.ResolveWaitMs(specDelay, 150));
        Assert.Equal(5000, PhantomWinMcpTools.ResolveWaitMs(specTooBig, 150));
        Assert.Equal(150, PhantomWinMcpTools.ResolveWaitMs(specDefault, 150));

        // A-2 严格白名单：仅未派发、非 UnknownOutcome、目标缺失/超时类允许 optional 跳过
        var optionalStep = new PhantomWinMcpTools.FlowStepSpec("find_and_act", Optional: true);
        Assert.True(PhantomWinMcpTools.CanSwallowOptionalFailure(optionalStep, OperationStatus.Rejected, ErrorCode.ERR_WINDOW_NOT_FOUND, dispatched: false));
        Assert.True(PhantomWinMcpTools.CanSwallowOptionalFailure(optionalStep, OperationStatus.Rejected, ErrorCode.ERR_STALE_TARGET, dispatched: false));
        Assert.True(PhantomWinMcpTools.CanSwallowOptionalFailure(optionalStep, OperationStatus.Failed, ErrorCode.ERR_POSTCONDITION_FAILED, dispatched: false));
        Assert.True(PhantomWinMcpTools.CanSwallowOptionalFailure(optionalStep, OperationStatus.Rejected, ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED, dispatched: false));

        // 已派发、UnknownOutcome 或非白名单错误码绝不允许被 optional 吞掉
        Assert.False(PhantomWinMcpTools.CanSwallowOptionalFailure(optionalStep, OperationStatus.Failed, ErrorCode.ERR_STALE_TARGET, dispatched: true));
        Assert.False(PhantomWinMcpTools.CanSwallowOptionalFailure(optionalStep, OperationStatus.UnknownOutcome, ErrorCode.ERR_STALE_TARGET, dispatched: false));
        Assert.False(PhantomWinMcpTools.CanSwallowOptionalFailure(optionalStep, OperationStatus.Rejected, ErrorCode.ERR_AMBIGUOUS_TARGET, dispatched: false));
        Assert.False(PhantomWinMcpTools.CanSwallowOptionalFailure(optionalStep, OperationStatus.Rejected, ErrorCode.ERR_GUARD_BLOCKED, dispatched: false));
        Assert.False(PhantomWinMcpTools.CanSwallowOptionalFailure(optionalStep, OperationStatus.Rejected, ErrorCode.ERR_UIPI_ELEVATED, dispatched: false));
        Assert.False(PhantomWinMcpTools.CanSwallowOptionalFailure(optionalStep, OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED, dispatched: false));
        Assert.False(PhantomWinMcpTools.CanSwallowOptionalFailure(optionalStep, OperationStatus.Rejected, ErrorCode.ERR_SENSITIVE_TARGET, dispatched: false));
        Assert.False(PhantomWinMcpTools.CanSwallowOptionalFailure(optionalStep, OperationStatus.Rejected, ErrorCode.ERR_CONFIRMATION_REQUIRED, dispatched: false));
        Assert.False(PhantomWinMcpTools.CanSwallowOptionalFailure(optionalStep, OperationStatus.Rejected, ErrorCode.ERR_WRITES_FROZEN, dispatched: false));
        Assert.False(PhantomWinMcpTools.CanSwallowOptionalFailure(optionalStep, OperationStatus.Failed, ErrorCode.ERR_INTERNAL, dispatched: false));

        var mandatoryStep = new PhantomWinMcpTools.FlowStepSpec("find_and_act", Optional: false);
        Assert.False(PhantomWinMcpTools.CanSwallowOptionalFailure(mandatoryStep, OperationStatus.Rejected, ErrorCode.ERR_WINDOW_NOT_FOUND, dispatched: false));
    }

    [Fact]
    public void V41_A6_P27_BatchCoalescing_NeverConvertsUiaElementStepsOrLeadingTrailingWaits()
    {
        // A-6：带 elementRef 的 Invoke/SetText 未显式指定 direct/foreground 时不得折叠成物理点击
        PhantomWinMcpTools.FlowStepSpec[] uiaInvokeThenKey =
        [
            new("act", Action: "Invoke", ElementRef: "s1:e3"),
            new("act", Action: "PressKey", Value: "Enter")
        ];
        Assert.Equal(0, PhantomWinMcpTools.CountCoalescableDirectBatchLength(uiaInvokeThenKey, 0));

        PhantomWinMcpTools.FlowStepSpec[] uiaSetTextThenKey =
        [
            new("act", Action: "SetText", ElementRef: "s1:e4", Value: "hello"),
            new("act", Action: "PressKey", Value: "Enter")
        ];
        Assert.Equal(0, PhantomWinMcpTools.CountCoalescableDirectBatchLength(uiaSetTextThenKey, 0));

        // 真正直达的步骤正常折叠
        PhantomWinMcpTools.FlowStepSpec[] pureDirect =
        [
            new("act", Action: "Click", Adapter: "direct", FrameId: "f1", FrameX: 100, FrameY: 100),
            new("wait_ms", Ms: 40),
            new("act", Action: "SetText", Value: "hi"),
            new("act", Action: "PressKey", Value: "Enter")
        ];
        Assert.Equal(4, PhantomWinMcpTools.CountCoalescableDirectBatchLength(pureDirect, 0));

        // P2-7：前导 wait_ms 不折叠，末尾 wait_ms 自动裁剪
        PhantomWinMcpTools.FlowStepSpec[] leadingWait =
        [
            new("wait_ms", Ms: 100),
            new("act", Action: "PressKey", Value: "Tab"),
            new("act", Action: "PressKey", Value: "Enter")
        ];
        Assert.Equal(0, PhantomWinMcpTools.CountCoalescableDirectBatchLength(leadingWait, 0));

        PhantomWinMcpTools.FlowStepSpec[] trailingWait =
        [
            new("act", Action: "PressKey", Value: "Tab"),
            new("act", Action: "PressKey", Value: "Enter"),
            new("wait_ms", Ms: 500)
        ];
        Assert.Equal(2, PhantomWinMcpTools.CountCoalescableDirectBatchLength(trailingWait, 0));
    }

    [Fact]
    public void V41_A5_LandingPointLabelResolution_CatchesOffsetClickToDestructiveTarget()
    {
        var snapCache = new ObservedSnapshotCache();
        var wref = new WindowRef("w_a5");
        var snap = new ElementSnapshotSummary(
            SnapshotId: "s1",
            SnapshotSeq: 1,
            WindowRef: wref,
            WindowGeneration: 1,
            WorkerEpoch: 1,
            CapturedAtUtc: DateTimeOffset.UtcNow,
            Elements:
            [
                new(new ElementRef(1, 1), new ElementFingerprint([1], "Pane", "pnl", "主面板", "h0", 1, new ScreenRect(0, 0, 800, 600)), true, false, false, [], null),
                new(new ElementRef(1, 2), new ElementFingerprint([2], "Text", "lblNote", "备注", "h1", 1, new ScreenRect(100, 90, 200, 115)), true, false, false, [], null),
                new(new ElementRef(1, 3), new ElementFingerprint([3], "Button", "btnDel", "删除", "h2", 1, new ScreenRect(100, 130, 200, 160)), true, false, false, [ActionKind.Invoke], null)
            ],
            Truncated: false,
            TotalVisited: 3);
        snapCache.Store(wref, snap);

        // 锚点是 "备注" (150, 100)，offsetY=+40 落到 (150, 140) -> 必须反查出 "删除"
        string? resolvedUia = snapCache.TryResolveLabelAtScreenPoint(wref, 1, 1, new ScreenPx(150, 140));
        Assert.Equal("删除", resolvedUia);

        var frameCache = new ObservedFrameCache();
        var geo = new FrameGeometry("f_a5", wref, 1, new ScreenRect(0, 0, 800, 600), new ScreenPx(0, 0), new PixelSize(800, 600), new FramePx(0, 0), 1.0, 96, 96, DpiAwarenessKind.PerMonitorV2);
        frameCache.Store(wref, 1, 1, geo, FrameTrust.Trusted, "hash-a5", ocrLines:
        [
            new CachedOcrLineBounds("备注", new FramePx(100, 90), new FramePx(200, 115)),
            new CachedOcrLineBounds("删除", new FramePx(100, 130), new FramePx(200, 160))
        ]);
        Assert.True(frameCache.TryGet(wref, "f_a5", 1, 1, out CachedObservedFrame? cached, out _));
        Assert.Equal("删除", ObservedFrameCache.TryResolveLabelAtFramePoint(cached, new FramePx(150, 140)));
    }

    [Fact]
    public void V41_A8_A9_LaunchAppHardening_BlocksScriptsAndEnforcesWindowFilterAnd()
    {
        // A-9：脚本文件与脚本宿主无论是否 permissive 均被拒
        Assert.True(ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(@"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe", "powershell.exe", "-Command echo 1", out _));
        Assert.True(ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(@"C:\Windows\System32\cmd.exe", "cmd.exe", "/c dir", out _));
        Assert.True(ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(@"C:\temp\run.bat", "run.bat", null, out _));
        Assert.True(ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(@"C:\temp\payload.ps1", "payload.ps1", null, out _));
        Assert.True(ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(@"C:\Windows\System32\taskmgr.exe", "taskmgr.exe", null, out _));
        // P1-5：文件关联绕过扩展名（msi/msp/jar/py/appref-ms/application/settingcontent-ms/library-ms）一律阻断
        Assert.True(ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(@"C:\temp\setup.msi", "setup.msi", null, out _));
        Assert.True(ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(@"C:\temp\patch.msp", "patch.msp", null, out _));
        Assert.True(ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(@"C:\temp\tool.jar", "tool.jar", null, out _));
        Assert.True(ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(@"C:\temp\script.py", "script.py", null, out _));
        Assert.True(ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(@"C:\temp\clickonce.appref-ms", "clickonce.appref-ms", null, out _));
        Assert.True(ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(@"C:\temp\app.application", "app.application", null, out _));
        Assert.True(ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(@"C:\temp\x.settingcontent-ms", "x.settingcontent-ms", null, out _));
        Assert.True(ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(@"C:\temp\x.library-ms", "x.library-ms", null, out _));

        // 正常 GUI 应用放行
        Assert.False(ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(@"C:\Windows\System32\notepad.exe", "notepad.exe", null, out _));
        Assert.False(ShortcutAndLaunchTargetResolver.IsDeniedOrDangerousLaunchTarget(@"C:\Program Files\FeverGames\FeverGamesLauncher.exe", "FeverGamesLauncher.exe", null, out _));

        // 协议命令行解析
        Assert.Equal(
            @"C:\Program Files\FeverGames\FeverGamesLauncher.exe",
            ShortcutAndLaunchTargetResolver.ExtractExecutableFromCommandLine("\"C:\\Program Files\\FeverGames\\FeverGamesLauncher.exe\" \"%1\""));

        // A-8：windowFilter 是 AND 必要条件，且 pid<=0 无 expectedExeNames / 无 filter 时绝不盲绑任意新弹窗
        WindowSummary wxPopup = new(new WindowRef("w_wx"), "Weixin.exe", "微信消息", WindowVisualState.Visible, true, false);
        WindowSummary mcLobby = new(new WindowRef("w_mc"), "WPFLauncher.exe", "《我的世界》-启动器", WindowVisualState.Visible, true, false);
        WindowSummary mcSplash = new(new WindowRef("w_sp"), "WPFLauncher.exe", "我的世界启动器", WindowVisualState.Visible, true, false);
        var baseline = new HashSet<string>(StringComparer.Ordinal);

        // pid<=0 + 空 expectedExeNames + 无 filter -> 拒绝盲绑微信新弹窗
        Assert.Null(ShortcutAndLaunchTargetResolver.MatchWindowForLaunch([wxPopup], baseline, 0, 0, [], windowFilter: null));

        // windowFilter 必须满足 AND：虽然 mcSplash 的 exe 匹配 WPFLauncher.exe，但标题不含"《我的世界》-启动器"必须跳过，精准命中 mcLobby
        WindowSummary? filtered = ShortcutAndLaunchTargetResolver.MatchWindowForLaunch([mcSplash, mcLobby], baseline, 0, 0, ["WPFLauncher.exe"], windowFilter: "《我的世界》-启动器");
        Assert.NotNull(filtered);
        Assert.Equal("w_mc", filtered!.WindowRef.Value);

        // P2-11：reuseExisting (existingWindowRefs=null) 对解析出预期 exe 的发烧游戏窗口可命中复用
        WindowSummary fever = new(new WindowRef("w_fg"), "FeverGamesInstaller.exe", "网易发烧游戏", WindowVisualState.Visible, true, false);
        WindowSummary? reused = ShortcutAndLaunchTargetResolver.MatchWindowForLaunch([wxPopup, fever], existingWindowRefs: null, 0, 0, ["FeverGamesLauncher.exe", "FeverGamesInstaller.exe"], windowFilter: null);
        Assert.NotNull(reused);
        Assert.Equal("w_fg", reused!.WindowRef.Value);
    }

    [Fact]
    public void V41_A3_A4_A10_DirectInputHardening_Invariants()
    {
        // A-3：精确根窗判定绝不把不相关的非零 HWND 当成目标
        Assert.True(DirectInputFallback.IsExactTargetForeground(new nint(0x1234), new nint(0x1234)));
        Assert.False(DirectInputFallback.IsExactTargetForeground(IntPtr.Zero, new nint(0x1234)));
        Assert.False(DirectInputFallback.IsExactTargetForeground(new nint(0x9999), new nint(0x1234)));

        // A-4：UIA 焦点密码回调返回 true 时必须阻断，且已释放的 UiaEngine 必须 fail-closed 返回 true
        Assert.True(DirectInputFallback.IsFocusedControlPassword(IntPtr.Zero, () => true));
        Assert.False(DirectInputFallback.IsFocusedControlPassword(IntPtr.Zero, () => false));
        using (var disposedUia = new UiaEngine(workerEpoch: 1))
        {
            disposedUia.Dispose();
            Assert.True(disposedUia.IsFocusedElementPassword());
        }

        // A-10：Chromium / Electron / Cef / WebView2 禁用剪贴板 paste 直接返回 false 走纯 Unicode
        Assert.False(DirectClipboardGuard.TryPasteUnicodeWithBackupRestore("hello", WindowFramework.Chromium));
        Assert.False(DirectClipboardGuard.TryPasteUnicodeWithBackupRestore("hello", WindowFramework.Electron));
        Assert.False(DirectClipboardGuard.TryPasteUnicodeWithBackupRestore("hello", WindowFramework.Cef));
        Assert.False(DirectClipboardGuard.TryPasteUnicodeWithBackupRestore("hello", WindowFramework.WebView2));
    }

    [Fact]
    public void P2_12_ExtendedBackgroundInputDispatcher_DragMidSequenceFailure_DispatchesCleanupButtonUp()
    {
        var sentMessages = new List<uint>();
        int moveCount = 0;

        bool FakeSend(uint msg, nuint wp, nint lp, out ErrorCode err, out string detail)
        {
            sentMessages.Add(msg);
            if (msg == PhantomWin.Adapters.Win32Msg.ExtendedBackgroundInputDispatcher.WmMouseMove)
            {
                moveCount++;
                // 初始 WM_MOUSEMOVE 成功，第 2 次拖拽插值 WM_MOUSEMOVE 模拟超时失败
                if (moveCount == 3)
                {
                    err = ErrorCode.ERR_TARGET_HUNG;
                    detail = "simulated mid-drag timeout";
                    return false;
                }
            }

            err = ErrorCode.None;
            detail = string.Empty;
            return true;
        }

        bool ok = PhantomWin.Adapters.Win32Msg.ExtendedBackgroundInputDispatcher.ExecuteMouseSequence(
            ActionKind.Drag,
            startLogical: new TargetLogical(10, 10),
            endLogical: new TargetLogical(100, 100),
            screenPoint: new ScreenPx(10, 10),
            wheelDeltaY: 0,
            wheelDeltaX: 0,
            dragSteps: 4,
            dragDurationMs: 0,
            FakeSend,
            out ErrorCode failErr,
            out _);

        Assert.False(ok);
        Assert.Equal(ErrorCode.ERR_TARGET_HUNG, failErr);
        Assert.Contains(PhantomWin.Adapters.Win32Msg.ExtendedBackgroundInputDispatcher.WmLButtonDown, sentMessages);
        Assert.Equal(PhantomWin.Adapters.Win32Msg.ExtendedBackgroundInputDispatcher.WmLButtonUp, sentMessages[^1]);
    }

    [Theory]
    [InlineData(ActionKind.Click, PhantomWin.Adapters.Win32Msg.ExtendedBackgroundInputDispatcher.WmLButtonDown, PhantomWin.Adapters.Win32Msg.ExtendedBackgroundInputDispatcher.WmLButtonUp)]
    [InlineData(ActionKind.RightClick, PhantomWin.Adapters.Win32Msg.ExtendedBackgroundInputDispatcher.WmRButtonDown, PhantomWin.Adapters.Win32Msg.ExtendedBackgroundInputDispatcher.WmRButtonUp)]
    [InlineData(ActionKind.MiddleClick, PhantomWin.Adapters.Win32Msg.ExtendedBackgroundInputDispatcher.WmMButtonDown, PhantomWin.Adapters.Win32Msg.ExtendedBackgroundInputDispatcher.WmMButtonUp)]
    [InlineData(ActionKind.DoubleClick, PhantomWin.Adapters.Win32Msg.ExtendedBackgroundInputDispatcher.WmLButtonDblClk, PhantomWin.Adapters.Win32Msg.ExtendedBackgroundInputDispatcher.WmLButtonUp)]
    [InlineData(ActionKind.Drag, PhantomWin.Adapters.Win32Msg.ExtendedBackgroundInputDispatcher.WmLButtonDown, PhantomWin.Adapters.Win32Msg.ExtendedBackgroundInputDispatcher.WmLButtonUp)]
    public void P1_2_ExtendedBackgroundInputDispatcher_DownTimeout_AlwaysDispatchesMatchingButtonUp(
        ActionKind action,
        uint failingDownMsg,
        uint expectedUpMsg)
    {
        var sentMessages = new List<uint>();

        bool FakeSend(uint msg, nuint wp, nint lp, out ErrorCode err, out string detail)
        {
            sentMessages.Add(msg);
            if (msg == failingDownMsg)
            {
                err = ErrorCode.ERR_TARGET_HUNG;
                detail = "simulated down timeout";
                return false;
            }

            err = ErrorCode.None;
            detail = string.Empty;
            return true;
        }

        bool ok = PhantomWin.Adapters.Win32Msg.ExtendedBackgroundInputDispatcher.ExecuteMouseSequence(
            action,
            startLogical: new TargetLogical(20, 20),
            endLogical: action == ActionKind.Drag ? new TargetLogical(80, 80) : null,
            screenPoint: new ScreenPx(20, 20),
            wheelDeltaY: 0,
            wheelDeltaX: 0,
            dragSteps: 3,
            dragDurationMs: 0,
            FakeSend,
            out ErrorCode failErr,
            out _);

        Assert.False(ok);
        Assert.Equal(ErrorCode.ERR_TARGET_HUNG, failErr);
        Assert.Contains(failingDownMsg, sentMessages);
        Assert.Equal(expectedUpMsg, sentMessages[^1]);
    }

    [Fact]
    public void P1_1_ActionExecutionRouter_NeverFallsBackToDirectAfterDispatchOrGuardOrPostconditionOrTimeout()
    {
        static OperationResult Make(OperationStatus status, ErrorCode err, bool dispatched)
        {
            var env = new OperationEnvelope(status, err, "op_p1_1", null, 1, 1);
            return new OperationResult(env, dispatched, false, ExecutionTiers.Tier2Win32Msg, GuardVerdict.Clean, "detail");
        }

        // 已派发副作用：绝不允许二次回退 Tier4 重复执行
        Assert.False(ActionExecutionRouter.ShouldFallbackFromTier2ToDirect(
            Make(OperationStatus.UnknownOutcome, ErrorCode.ERR_POSTCONDITION_FAILED, dispatched: true),
            effectiveAllowFocusFallback: true));
        Assert.False(ActionExecutionRouter.ShouldFallbackFromTier2ToDirect(
            Make(OperationStatus.Failed, ErrorCode.ERR_UNSUPPORTED_BACKGROUND, dispatched: true),
            effectiveAllowFocusFallback: true));

        // 守卫拦截 / 后置失败 / 窗口挂起超时：即使未标 dispatched 亦绝不升级为前台输入
        Assert.False(ActionExecutionRouter.ShouldFallbackFromTier2ToDirect(
            Make(OperationStatus.Rejected, ErrorCode.ERR_GUARD_BLOCKED, dispatched: false),
            effectiveAllowFocusFallback: true));
        Assert.False(ActionExecutionRouter.ShouldFallbackFromTier2ToDirect(
            Make(OperationStatus.Rejected, ErrorCode.ERR_POSTCONDITION_FAILED, dispatched: false),
            effectiveAllowFocusFallback: true));
        Assert.False(ActionExecutionRouter.ShouldFallbackFromTier2ToDirect(
            Make(OperationStatus.UnknownOutcome, ErrorCode.ERR_TARGET_HUNG, dispatched: false),
            effectiveAllowFocusFallback: true));

        // 未派发且仅因不支持后台：允许按策略回退 Tier4
        Assert.True(ActionExecutionRouter.ShouldFallbackFromTier2ToDirect(
            Make(OperationStatus.Rejected, ErrorCode.ERR_UNSUPPORTED_BACKGROUND, dispatched: false),
            effectiveAllowFocusFallback: true));
        Assert.False(ActionExecutionRouter.ShouldFallbackFromTier2ToDirect(
            Make(OperationStatus.Rejected, ErrorCode.ERR_UNSUPPORTED_BACKGROUND, dispatched: false),
            effectiveAllowFocusFallback: false));
    }

    private static void AssertRoundTrip<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
    {
        string json = JsonSerializer.Serialize(value, typeInfo);
        T? restored = JsonSerializer.Deserialize(json, typeInfo);
        Assert.NotNull(restored);
        Assert.Equal(json, JsonSerializer.Serialize(restored, typeInfo));
    }
}
