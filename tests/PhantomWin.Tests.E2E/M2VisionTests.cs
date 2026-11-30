using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace PhantomWin.Tests.E2E;

[Collection(E2ETestCollection.Name)]
public sealed class M2VisionTests(ITestOutputHelper output)
{
    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    [Fact]
    [Trait("Category", "M2")]
    public async Task T201_ObserveImageAndOcr_DeniedWithoutAllowCapturePolicy_And_AllowedOnHotReload()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe", allowCapture: false));

        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T201-Wpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T201-Wpf", ct: cts.Token);

        McpInspectProfileResponse profileBefore = await client.InspectWindowProfileAsync(win.WindowRef, cts.Token);
        Assert.NotNull(profileBefore.Profile);
        Assert.False(profileBefore.Profile!.AllowCapture);

        McpObserveResponse treeObs = await client.ObserveAsync(win.WindowRef, mode: "tree", ct: cts.Token);
        Assert.Equal("Ok", treeObs.Status);
        Assert.NotNull(treeObs.Snapshot);

        McpObserveResponse deniedImage = await client.ObserveAsync(win.WindowRef, mode: "image", ct: cts.Token);
        Assert.Equal("Rejected", deniedImage.Status);
        Assert.Equal("ERR_NOT_AUTHORIZED", deniedImage.Reason);
        Assert.Null(deniedImage.ImageBase64Png);

        McpObserveResponse deniedOcr = await client.ObserveAsync(win.WindowRef, mode: "ocr", ct: cts.Token);
        Assert.Equal("Rejected", deniedOcr.Status);
        Assert.Equal("ERR_NOT_AUTHORIZED", deniedOcr.Reason);
        Assert.Null(deniedOcr.ImageBase64Png);

        // 热更新开启 allowCapture=true 后应立即放行（不再报 ERR_NOT_AUTHORIZED）
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe", allowCapture: true));
        await Task.Delay(120, cts.Token);

        McpInspectProfileResponse profileAfter = await client.InspectWindowProfileAsync(win.WindowRef, cts.Token);
        Assert.NotNull(profileAfter.Profile);
        Assert.True(profileAfter.Profile!.AllowCapture);

        McpObserveResponse afterImage = await client.ObserveAsync(win.WindowRef, mode: "image", ct: cts.Token);
        Assert.NotEqual("ERR_NOT_AUTHORIZED", afterImage.Reason);

        McpObserveResponse afterOcr = await client.ObserveAsync(win.WindowRef, mode: "ocr", ct: cts.Token);
        Assert.NotEqual("ERR_NOT_AUTHORIZED", afterOcr.Reason);
        Assert.Null(afterOcr.ImageBase64Png);

        if (sandbox.IsInteractiveDefaultDesktop)
        {
            Assert.Equal("Ok", afterImage.Status);
            Assert.False(string.IsNullOrWhiteSpace(afterImage.FrameId));
            Assert.False(string.IsNullOrWhiteSpace(afterImage.ImageBase64Png));

            Assert.Equal("Ok", afterOcr.Status);
            Assert.False(string.IsNullOrWhiteSpace(afterOcr.FrameId));
            Assert.NotNull(afterOcr.Untrusted);
        }
        else
        {
            Assert.True(
                afterImage.Status == "Ok" ||
                afterImage.Reason == "ERR_CAPTURE_TIMEOUT" ||
                (afterImage.Reason == "ERR_INTERNAL" && afterImage.Detail?.Contains("非 WinSta0\\Default", StringComparison.Ordinal) == true),
                $"非默认桌面预期穿过 Host 策略门禁并返回 Ok / ERR_CAPTURE_TIMEOUT / 非默认桌面合成提示，实际：{afterImage.Status}/{afterImage.Reason} ({afterImage.Detail})");

            Assert.True(
                afterOcr.Status == "Ok" ||
                afterOcr.Reason == "ERR_CAPTURE_TIMEOUT" ||
                (afterOcr.Reason == "ERR_INTERNAL" && afterOcr.Detail?.Contains("非 WinSta0\\Default", StringComparison.Ordinal) == true),
                $"非默认桌面 OCR 预期穿过 Host 策略门禁并返回 Ok / ERR_CAPTURE_TIMEOUT / 非默认桌面合成提示，实际：{afterOcr.Status}/{afterOcr.Reason} ({afterOcr.Detail})");
        }

        output.WriteLine($"[T201] Desktop={sandbox.CurrentDesktopName}, AfterAllowCapture={afterImage.Status}/{afterImage.Reason}");
    }

    [Fact]
    [Trait("Category", "M2")]
    public async Task T202_ObserveImageAndOcr_MinimizedWindow_ReturnsErrWindowMinimized()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe", allowCapture: true));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T202-Sentinel", captureEvents: true, ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync(
            "Wpf",
            "E2E-T202-Wpf-Min",
            state: "minimized",
            ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T202-Wpf-Min", ct: cts.Token);
        await Task.Delay(200, cts.Token);
        int sentinelBefore = sentinel.ReadEvents().Count;

        var swImg = Stopwatch.StartNew();
        McpObserveResponse minImage = await client.ObserveAsync(win.WindowRef, mode: "image", ct: cts.Token);
        swImg.Stop();
        Assert.Equal("Rejected", minImage.Status);
        Assert.Equal("ERR_WINDOW_MINIMIZED", minImage.Reason);
        Assert.Null(minImage.ImageBase64Png);
        Assert.True(swImg.ElapsedMilliseconds < 500, $"最小化检测应快速拦截，实际 {swImg.ElapsedMilliseconds}ms");

        var swOcr = Stopwatch.StartNew();
        McpObserveResponse minOcr = await client.ObserveAsync(win.WindowRef, mode: "ocr", ct: cts.Token);
        swOcr.Stop();
        Assert.Equal("Rejected", minOcr.Status);
        Assert.Equal("ERR_WINDOW_MINIMIZED", minOcr.Reason);
        Assert.Null(minOcr.ImageBase64Png);
        Assert.True(swOcr.ElapsedMilliseconds < 500, $"最小化 OCR 检测应快速拦截，实际 {swOcr.ElapsedMilliseconds}ms");

        int sentinelDelta = sentinel.ReadEvents().Count - sentinelBefore;
        Assert.Equal(0, sentinelDelta);
    }

    [Fact]
    [Trait("Category", "M2")]
    public async Task T203_ObserveImageAndOcr_CaptureProtectedWindow_ReturnsErrCaptureProtected()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe", allowCapture: true));

        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync(
            "Wpf",
            "E2E-T203-Protected",
            behavior: "capture-protected",
            ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T203-Protected", ct: cts.Token);
        McpInspectProfileResponse profile = await client.InspectWindowProfileAsync(win.WindowRef, cts.Token);
        Assert.NotNull(profile.Profile);
        Assert.True(profile.Profile!.CaptureProtected);

        McpObserveResponse protectedImage = await client.ObserveAsync(win.WindowRef, mode: "image", ct: cts.Token);
        Assert.Equal("Rejected", protectedImage.Status);
        Assert.Equal("ERR_CAPTURE_PROTECTED", protectedImage.Reason);
        Assert.Null(protectedImage.ImageBase64Png);

        McpObserveResponse protectedOcr = await client.ObserveAsync(win.WindowRef, mode: "ocr", ct: cts.Token);
        Assert.Equal("Rejected", protectedOcr.Status);
        Assert.Equal("ERR_CAPTURE_PROTECTED", protectedOcr.Reason);
        Assert.Null(protectedOcr.ImageBase64Png);
    }

    [Fact]
    [Trait("Category", "M2")]
    public async Task T204_ObserveVision_InvalidArgumentsAndRegion_RejectedCleanly()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe", allowCapture: true));

        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T204-Args", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T204-Args", ct: cts.Token);

        McpObserveResponse badMode = await client.ObserveAsync(win.WindowRef, mode: "video", ct: cts.Token);
        Assert.Equal("Rejected", badMode.Status);
        Assert.Equal("ERR_INVALID_ARGUMENT", badMode.Reason);

        McpObserveResponse treeWithRegion = await client.ObserveAsync(win.WindowRef, mode: "tree", region: "100,100,300,300", ct: cts.Token);
        Assert.Equal("Rejected", treeWithRegion.Status);
        Assert.Equal("ERR_INVALID_ARGUMENT", treeWithRegion.Reason);

        foreach (string badRegion in new[]
                 {
                     "invalid",
                     "100,100,50,50",
                     "100,100,100,200",
                     "{}",
                     "{\"x\":2147483600,\"y\":100,\"width\":200,\"height\":50}"
                 })
        {
            McpObserveResponse badRegResp = await client.ObserveAsync(win.WindowRef, mode: "image", region: badRegion, ct: cts.Token);
            Assert.Equal("Rejected", badRegResp.Status);
            Assert.Equal("ERR_INVALID_ARGUMENT", badRegResp.Reason);
        }

        McpObserveResponse ocrWithScope = await client.ObserveAsync(win.WindowRef, mode: "ocr", elementRef: "s1:e1", ct: cts.Token);
        Assert.Equal("Rejected", ocrWithScope.Status);
        Assert.Equal("ERR_INVALID_ARGUMENT", ocrWithScope.Reason);

        McpObserveResponse ocrWithSince = await client.ObserveAsync(win.WindowRef, mode: "ocr", sinceSnapshotId: "s1", ct: cts.Token);
        Assert.Equal("Rejected", ocrWithSince.Status);
        Assert.Equal("ERR_INVALID_ARGUMENT", ocrWithSince.Reason);
    }

    [Fact]
    [Trait("Category", "M2")]
    public async Task T205_ObserveVision_DoesNotBreakWorkerOrTreeModeSemantics()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe", allowCapture: true));

        HashSet<int> baselineWorkers = E2ETestSandbox.SnapshotWorkerPids();
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T205-Resilience", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T205-Resilience", ct: cts.Token);

        McpObserveResponse obsTree1 = await client.ObserveAsync(win.WindowRef, mode: "tree", ct: cts.Token);
        Assert.Equal("Ok", obsTree1.Status);
        int epochBefore = obsTree1.Snapshot!.WorkerEpoch;

        McpObserveResponse ocrResp = await client.ObserveAsync(win.WindowRef, mode: "ocr", ct: cts.Token);
        Assert.Null(ocrResp.ImageBase64Png);
        if (sandbox.IsInteractiveDefaultDesktop)
        {
            Assert.Equal("Ok", ocrResp.Status);
            Assert.NotNull(ocrResp.Untrusted);
            Assert.False(string.IsNullOrWhiteSpace(ocrResp.FrameId));
        }
        else
        {
            Assert.True(
                ocrResp.Status == "Ok" ||
                ocrResp.Reason == "ERR_CAPTURE_TIMEOUT" ||
                (ocrResp.Reason == "ERR_INTERNAL" && ocrResp.Detail?.Contains("非 WinSta0\\Default", StringComparison.Ordinal) == true),
                $"非默认桌面预期为 Ok / ERR_CAPTURE_TIMEOUT / 非默认桌面合成提示，实际：{ocrResp.Status}/{ocrResp.Reason} ({ocrResp.Detail})");
        }

        // 视觉请求结束后，同一 Worker 必须立即继续稳定支撑 tree + act 语义操作（无挂死、无崩溃）
        McpObserveResponse obsTree2 = await client.ObserveAsync(win.WindowRef, mode: "tree", ct: cts.Token);
        Assert.Equal("Ok", obsTree2.Status);
        Assert.Equal(epochBefore, obsTree2.Snapshot!.WorkerEpoch);

        McpObservedElement input = obsTree2.Snapshot.RequireByName("输入框", "Edit");
        McpActResponse act = await client.ActAsync(win.WindowRef, input.Ref, "SetText", value: "M2-Resilience-OK", ct: cts.Token);
        Assert.Equal("Ok", act.Envelope.Status);
        Assert.True(act.Confirmed);

        List<Process> workers = E2ETestSandbox.FindNewWorkerProcesses(baselineWorkers);
        Assert.Single(workers);
        Assert.False(workers[0].HasExited);
        workers[0].Dispose();
    }

    [Fact]
    [Trait("Category", "M2")]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task T210_Interactive_ObserveImage_OccludedSentinel_10Rounds_ReturnsTrustedPngAndZeroIntrusion()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var sandbox = new E2ETestSandbox();
        Assert.True(
            sandbox.IsInteractiveDefaultDesktop,
            $"该用例要求在 WinSta0\\Default 真实交互桌面下执行，当前桌面='{sandbox.CurrentDesktopName}'。");

        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe", allowCapture: true));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T210-Sentinel", bounds: "60,60,960,720", captureEvents: true, ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T210-Wpf", bounds: "120,120,520,400", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T210-Wpf", ct: cts.Token);
        await Task.Delay(300, cts.Token);
        int sentinelBefore = sentinel.ReadEvents().Count;

        var frameIds = new HashSet<string>(StringComparer.Ordinal);
        for (int round = 0; round < 10; round++)
        {
            McpObserveResponse obs = await client.ObserveAsync(win.WindowRef, mode: "image", ct: cts.Token);
            Assert.Equal("Ok", obs.Status);
            Assert.Equal("None", obs.Reason);
            Assert.Equal("image", obs.Mode);
            Assert.Null(obs.Snapshot);
            Assert.False(string.IsNullOrWhiteSpace(obs.FrameId));
            Assert.True(frameIds.Add(obs.FrameId!), $"Round {round} 出现了重复 FrameId={obs.FrameId}");
            Assert.Equal("Trusted", obs.FrameTrust);
            Assert.True(obs.Border is "None" or "System", $"非预期 BorderStatus={obs.Border}");
            Assert.False(string.IsNullOrWhiteSpace(obs.FrameHash));
            Assert.False(string.IsNullOrWhiteSpace(obs.ImageBase64Png));

            byte[] pngBytes = Convert.FromBase64String(obs.ImageBase64Png!);
            Assert.True(pngBytes.Length > PngSignature.Length + 16);
            Assert.Equal(PngSignature, pngBytes[..PngSignature.Length]);
        }

        // 验证 region 裁剪返回有效局部 PNG
        McpObserveResponse cropped = await client.ObserveAsync(
            win.WindowRef,
            mode: "image",
            region: "160,160,360,300",
            ct: cts.Token);
        Assert.Equal("Ok", cropped.Status);
        Assert.False(string.IsNullOrWhiteSpace(cropped.ImageBase64Png));
        byte[] croppedPng = Convert.FromBase64String(cropped.ImageBase64Png!);
        Assert.Equal(PngSignature, croppedPng[..PngSignature.Length]);

        (int cropW, int cropH) = ReadPngDimensions(croppedPng);
        Assert.InRange(cropW, 180, 200);
        Assert.InRange(cropH, 120, 140);

        int sentinelDelta = sentinel.ReadEvents().Count - sentinelBefore;
        Assert.Equal(0, sentinelDelta);

        output.WriteLine($"[T210] 10轮 WGC 抓取均通过，SentinelDelta={sentinelDelta}, Cropped={cropW}x{cropH}");
    }

    [Fact]
    [Trait("Category", "M2")]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task T211_Interactive_ObserveOcr_CrossConfirmsUia_NoBigImage_And_ActsCleanly()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var sandbox = new E2ETestSandbox();
        Assert.True(
            sandbox.IsInteractiveDefaultDesktop,
            $"该用例要求在 WinSta0\\Default 真实交互桌面下执行，当前桌面='{sandbox.CurrentDesktopName}'。");

        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe", allowCapture: true));

        // 将置顶哨兵放到 WPF 邻近右侧并行区（不遮挡目标控件），验证真实桌面下 OCR -> UIA 交叉点位探测、Toggle 与零侵入
        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T211-Sentinel", bounds: "820,120,360,520", captureEvents: true, ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T211-Wpf", bounds: "120,120,680,520", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T211-Wpf", ct: cts.Token);
        await Task.Delay(300, cts.Token);
        int sentinelBefore = sentinel.ReadEvents().Count;

        McpObserveResponse ocrObs = await client.ObserveAsync(win.WindowRef, mode: "ocr", ct: cts.Token);
        Assert.Equal("Ok", ocrObs.Status);
        Assert.Equal("ocr", ocrObs.Mode);
        Assert.Null(ocrObs.Snapshot);
        Assert.Null(ocrObs.ImageBase64Png); // 裁决 #2.3：ocr 模式绝对禁止返回整帧 PNG 大图
        Assert.Equal("Trusted", ocrObs.FrameTrust);
        Assert.False(string.IsNullOrWhiteSpace(ocrObs.FrameId));
        Assert.Contains("UNTRUSTED_WINDOW_CONTENT", ocrObs.UntrustedBanner, StringComparison.Ordinal);
        Assert.NotNull(ocrObs.Untrusted);
        Assert.NotEmpty(ocrObs.Untrusted!.Lines);
        Assert.NotEmpty(ocrObs.Untrusted.Targets);

        // 强制命中“启用选项” CheckBox 并真实执行 Toggle 语义闭环（不接受未执行动作直接通过）
        McpOcrTargetSummary actionableCheck = ocrObs.Untrusted.Targets.FirstOrDefault(t =>
            t.IsActionable &&
            !string.IsNullOrWhiteSpace(t.ElementRef) &&
            string.Equals(t.ControlType, "CheckBox", StringComparison.Ordinal) &&
            t.Text.Contains("启用选项", StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"未找到经 UIA 交叉确认的目标 CheckBox('启用选项')。FullText={ocrObs.Untrusted.FullText}");

        Assert.NotEmpty(actionableCheck.SupportedActions);
        output.WriteLine($"[T211] OCR 交叉绑定目标: Text='{actionableCheck.Text}', Ref={actionableCheck.ElementRef}, ControlType={actionableCheck.ControlType}");

        McpActResponse act = await client.ActAsync(
            win.WindowRef,
            actionableCheck.ElementRef!,
            "Toggle",
            toggleState: true,
            ct: cts.Token);
        Assert.Equal("Ok", act.Envelope.Status);
        Assert.True(act.Confirmed);
        Assert.Equal("Clean", act.Guard);

        // 截断快照外元素守卫：maxNodes=1 时仅根窗口入快照，其余 OCR 控件绝不允许携带占位引用成为 IsActionable=true
        McpObserveResponse truncatedOcr = await client.ObserveAsync(win.WindowRef, mode: "ocr", maxNodes: 1, ct: cts.Token);
        Assert.Equal("Ok", truncatedOcr.Status);
        Assert.Null(truncatedOcr.ImageBase64Png);
        Assert.NotNull(truncatedOcr.Untrusted);
        Assert.NotEmpty(truncatedOcr.Untrusted!.Lines);
        Assert.Contains(truncatedOcr.Untrusted.Lines, l => l.Text.Contains("启用选项", StringComparison.Ordinal));
        Assert.NotEmpty(truncatedOcr.Untrusted.Targets);
        Assert.Contains(truncatedOcr.Untrusted.Targets, t => t.Text.Contains("启用选项", StringComparison.Ordinal) && !t.IsActionable);
        Assert.All(truncatedOcr.Untrusted.Targets, t => Assert.False(t.IsActionable, $"截断快照外控件 '{t.Text}' 不得标为可操作 (Ref={t.ElementRef})"));

        int sentinelDelta = sentinel.ReadEvents().Count - sentinelBefore;
        Assert.Equal(0, sentinelDelta);
    }

    [Fact]
    [Trait("Category", "M2")]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task T212_Interactive_ObserveOcr_ThreeDpiFixtures_CoordinateAccuracyWithin1Px()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var sandbox = new E2ETestSandbox();
        Assert.True(
            sandbox.IsInteractiveDefaultDesktop,
            $"该用例要求在 WinSta0\\Default 真实交互桌面下执行，当前桌面='{sandbox.CurrentDesktopName}'。");

        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Canvas.exe", allowCapture: true));
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        foreach (string dpiMode in new[] { "unaware", "system", "pmv2" })
        {
            string title = $"E2E-T212-Canvas-{dpiMode}";
            await using FixtureProcessSession canvas = await sandbox.StartFixtureAsync(
                "Canvas",
                title,
                bounds: "140,140,560,420",
                dpi: dpiMode,
                ct: cts.Token);

            FixtureReadyPayload? ready = canvas.ReadyPayload;
            Assert.NotNull(ready);
            Assert.NotNull(ready!.ExpectedTexts);
            Assert.NotEmpty(ready.ExpectedTexts!);

            McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Canvas.exe", title, ct: cts.Token);
            await Task.Delay(250, cts.Token);

            McpObserveResponse ocrFull = await client.ObserveAsync(win.WindowRef, mode: "ocr", ct: cts.Token);
            Assert.Equal("Ok", ocrFull.Status);
            Assert.Null(ocrFull.ImageBase64Png);
            Assert.NotNull(ocrFull.Untrusted);
            Assert.NotEmpty(ocrFull.Untrusted!.Targets);

            // Canvas 自绘文本无 UIA 控件支撑，绝不可生成可操作目标
            Assert.All(ocrFull.Untrusted.Targets, t => Assert.False(t.IsActionable));

            // 以区域裁剪还原验证 FrameGeometry 多坐标系换算偏差 <= 1 物理像素
            FixtureCanvasExpectedText anchor = ready.ExpectedTexts![0];
            McpOcrTargetSummary matchedFull = ocrFull.Untrusted.Targets
                .FirstOrDefault(t => t.Text.Replace(" ", string.Empty, StringComparison.Ordinal)
                    .Contains("PhantomWin", StringComparison.OrdinalIgnoreCase))
                ?? ocrFull.Untrusted.Targets[0];

            int cropLeft = Math.Max(0, matchedFull.ScreenLeft - 24);
            int cropTop = Math.Max(0, matchedFull.ScreenTop - 16);
            int cropRight = matchedFull.ScreenRight + 24;
            int cropBottom = matchedFull.ScreenBottom + 16;

            McpObserveResponse ocrCropped = await client.ObserveAsync(
                win.WindowRef,
                mode: "ocr",
                region: $"{cropLeft},{cropTop},{cropRight},{cropBottom}",
                ct: cts.Token);
            Assert.Equal("Ok", ocrCropped.Status);
            Assert.Null(ocrCropped.ImageBase64Png);
            Assert.NotNull(ocrCropped.Untrusted);
            Assert.NotEmpty(ocrCropped.Untrusted!.Targets);

            McpOcrTargetSummary matchedCropped = ocrCropped.Untrusted.Targets
                .FirstOrDefault(t => t.Text.Replace(" ", string.Empty, StringComparison.Ordinal)
                    .Contains("PhantomWin", StringComparison.OrdinalIgnoreCase))
                ?? ocrCropped.Untrusted.Targets[0];

            int dx = Math.Abs(matchedCropped.ScreenCenterX - matchedFull.ScreenCenterX);
            int dy = Math.Abs(matchedCropped.ScreenCenterY - matchedFull.ScreenCenterY);
            Assert.True(
                dx <= 1 && dy <= 1,
                $"DPI={dpiMode} 裁剪与整帧坐标投影偏差超限 (>1px): dx={dx}, dy={dy}");

            // 并确认 OCR 中心点落入 Canvas ExpectedText 真实物理屏幕矩形中（允许 1px 抗锯齿边缘容差）
            Assert.InRange(matchedFull.ScreenCenterX, anchor.ScreenRect.X - 1, anchor.ScreenRect.X + anchor.ScreenRect.Width + 1);
            Assert.InRange(matchedFull.ScreenCenterY, anchor.ScreenRect.Y - 1, anchor.ScreenRect.Y + anchor.ScreenRect.Height + 1);

            output.WriteLine($"[T212] DPI={dpiMode} ({ready.Dpi}dpi) Full=({matchedFull.ScreenCenterX},{matchedFull.ScreenCenterY}) Cropped=({matchedCropped.ScreenCenterX},{matchedCropped.ScreenCenterY}) delta=({dx},{dy})");
        }
    }

    [Fact]
    [Trait("Category", "M2")]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task T213_Interactive_20RoundsVisionAndTree_WorkerHandlesAndMemoryStable()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await using var sandbox = new E2ETestSandbox();
        Assert.True(
            sandbox.IsInteractiveDefaultDesktop,
            $"该用例要求在 WinSta0\\Default 真实交互桌面下执行，当前桌面='{sandbox.CurrentDesktopName}'。");

        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe", allowCapture: true));

        HashSet<int> preExistingWorkers = E2ETestSandbox.SnapshotWorkerPids();
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T213-VisionMem", bounds: "140,140,620,460", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T213-VisionMem", ct: cts.Token);

        // 预热
        for (int i = 0; i < 3; i++)
        {
            Assert.Equal("Ok", (await client.ObserveAsync(win.WindowRef, mode: "image", ct: cts.Token)).Status);
            Assert.Equal("Ok", (await client.ObserveAsync(win.WindowRef, mode: "ocr", ct: cts.Token)).Status);
        }

        List<Process> workers = E2ETestSandbox.FindNewWorkerProcesses(preExistingWorkers);
        Assert.Single(workers);
        using Process worker = workers[0];

        worker.Refresh();
        int baseHandles = worker.HandleCount;
        long basePrivate = worker.PrivateMemorySize64;

        for (int round = 0; round < 20; round++)
        {
            McpObserveResponse imgObs = await client.ObserveAsync(win.WindowRef, mode: "image", ct: cts.Token);
            Assert.Equal("Ok", imgObs.Status);
            Assert.False(string.IsNullOrWhiteSpace(imgObs.ImageBase64Png));

            McpObserveResponse ocrObs = await client.ObserveAsync(win.WindowRef, mode: "ocr", ct: cts.Token);
            Assert.Equal("Ok", ocrObs.Status);
            Assert.Null(ocrObs.ImageBase64Png);
        }

        await Task.Delay(500, cts.Token);
        worker.Refresh();
        Assert.False(worker.HasExited);

        int finalHandles = worker.HandleCount;
        long finalPrivate = worker.PrivateMemorySize64;
        long maxHandles = Math.Max((long)Math.Ceiling(baseHandles * 1.25), baseHandles + 40L);
        long maxPrivate = Math.Max((long)(basePrivate * 1.5), basePrivate + (64L * 1024 * 1024));

        Assert.True(finalHandles <= maxHandles, $"视觉压测后句柄异常增长: {baseHandles} -> {finalHandles} (limit {maxHandles})");
        Assert.True(finalPrivate <= maxPrivate, $"视觉压测后私有内存异常增长: {basePrivate} -> {finalPrivate} (limit {maxPrivate})");

        output.WriteLine($"[T213] Worker Handles: {baseHandles}->{finalHandles}, PrivateBytes: {basePrivate / 1024.0 / 1024.0:F2}MB->{finalPrivate / 1024.0 / 1024.0:F2}MB");
    }

    private static (int Width, int Height) ReadPngDimensions(byte[] pngBytes)
    {
        if (pngBytes.Length < 24)
        {
            throw new InvalidDataException("PNG 字节长度不足。");
        }

        int width = (pngBytes[16] << 24) | (pngBytes[17] << 16) | (pngBytes[18] << 8) | pngBytes[19];
        int height = (pngBytes[20] << 24) | (pngBytes[21] << 16) | (pngBytes[22] << 8) | pngBytes[23];
        return (width, height);
    }
}
