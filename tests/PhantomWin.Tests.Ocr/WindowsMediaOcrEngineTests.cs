using System.Diagnostics;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Interfaces;
using PhantomWin.Contracts.Operations;
using PhantomWin.Ocr;
using Xunit;
using Xunit.Abstractions;

namespace PhantomWin.Tests.Ocr;

public sealed class WindowsMediaOcrEngineTests
{
    private readonly ITestOutputHelper _output;

    public WindowsMediaOcrEngineTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void ProbeLanguage_ZhHansSupported_AndMissingLanguageReturnsErrOcrLanguageMissing()
    {
        OcrLanguageProbeResult zhProbe = WindowsMediaOcrEngine.ProbeLanguage("zh-Hans");
        Assert.True(zhProbe.IsWellFormed);
        Assert.True(zhProbe.IsSupported);
        Assert.True(zhProbe.EngineAvailable);
        Assert.Equal(ErrorCode.None, zhProbe.ErrorCode);
        Assert.True(zhProbe.MaxImageDimension >= 1024);

        string unavailableLang = FindUnavailableWellFormedLanguageTag();
        OcrLanguageProbeResult missingProbe = WindowsMediaOcrEngine.ProbeLanguage(unavailableLang);
        Assert.False(missingProbe.EngineAvailable);
        Assert.Equal(ErrorCode.ERR_OCR_LANGUAGE_MISSING, missingProbe.ErrorCode);

        using var engine = new WindowsMediaOcrEngine();
        OcrOperationException ex = Assert.Throws<OcrOperationException>(() =>
            engine.EnsureLanguageAvailable(unavailableLang));
        Assert.Equal(ErrorCode.ERR_OCR_LANGUAGE_MISSING, ex.ErrorCode);
        Assert.Equal(unavailableLang, ex.LanguageTag);
    }

    [Fact]
    public async Task RecognizeAsync_MissingLanguage_ThrowsErrOcrLanguageMissing()
    {
        string unavailableLang = FindUnavailableWellFormedLanguageTag();
        byte[] pixels = OffscreenBgraTextRenderer.Render(
            320,
            100,
            [new("确定 PhantomWin", 20, 20)]);

        using var engine = new WindowsMediaOcrEngine();
        OcrOperationException ex = await Assert.ThrowsAsync<OcrOperationException>(() =>
            engine.RecognizeAsync(pixels, 320, 100, unavailableLang));

        Assert.Equal(ErrorCode.ERR_OCR_LANGUAGE_MISSING, ex.ErrorCode);
    }

    [Fact]
    public async Task RecognizeAsync_RealMixedChineseAndEnglishImage_NormalizesChineseAndPreservesEnglishSpaces()
    {
        const int width = 760;
        const int height = 240;
        byte[] pixels = OffscreenBgraTextRenderer.Render(
            width,
            height,
            [
                new("确定提交  后台测试  PhantomWin 26100", 24, 36, FontHeightPx: 30),
                new("取消设置  Open Save Button", 24, 128, FontHeightPx: 30)
            ]);

        using var engine = new WindowsMediaOcrEngine();
        IOcrEngine contractEngine = engine;
        IReadOnlyList<(string Text, FramePx TopLeft, FramePx BottomRight)> lines =
            await contractEngine.RecognizeAsync(pixels, width, height, CancellationToken.None);

        Assert.NotEmpty(lines);
        string combined = string.Join('\n', lines.Select(l => l.Text));
        _output.WriteLine($"识别结果:\n{combined}");

        Assert.Contains("确定提交", combined, StringComparison.Ordinal);
        Assert.Contains("后台测试", combined, StringComparison.Ordinal);
        Assert.Contains("PhantomWin 26100", combined, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("取消设置", combined, StringComparison.Ordinal);
        Assert.Contains("Open Save Button", combined, StringComparison.OrdinalIgnoreCase);

        // 确认中文之间不存在伪空格
        Assert.DoesNotContain("确 定", combined, StringComparison.Ordinal);
        Assert.DoesNotContain("后 台", combined, StringComparison.Ordinal);
        Assert.DoesNotContain("中 文", combined, StringComparison.Ordinal);

        foreach ((string text, FramePx tl, FramePx br) in lines)
        {
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.True(tl.X >= 0 && tl.Y >= 0);
            Assert.True(br.X > tl.X && br.Y > tl.Y);
            Assert.True(br.X <= width && br.Y <= height);
        }
    }

    [Fact]
    public async Task RecognizeAsync_AlphaZeroSyntheticBuffer_StillRecognizesWithIgnoreAlphaMode()
    {
        const int width = 520;
        const int height = 140;
        // 故意保留 alpha = 0，验证 BitmapAlphaMode.Ignore 不被透明通道误判为空白图
        byte[] pixels = OffscreenBgraTextRenderer.Render(
            width,
            height,
            [new("后台确认  AlphaZero Test", 24, 42, FontHeightPx: 30)],
            setOpaqueAlpha: false);

        using var engine = new WindowsMediaOcrEngine();
        OcrRecognitionResult result = await engine.RecognizeDetailedAsync(pixels, width, height);

        _output.WriteLine($"AlphaZero 识别结果: {result.NormalizedFullText}");
        Assert.Contains("后台确认", result.NormalizedFullText, StringComparison.Ordinal);
        Assert.Contains("AlphaZero Test", result.NormalizedFullText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RecognizeDetailedAsync_MinimizedAndCaptureProtectedStates_ReturnStructuredErrors()
    {
        byte[] pixels = OffscreenBgraTextRenderer.Render(200, 80, [new("确定", 20, 20)]);
        using var engine = new WindowsMediaOcrEngine();

        OcrOperationException minEx = await Assert.ThrowsAsync<OcrOperationException>(() =>
            engine.RecognizeDetailedAsync(
                pixels,
                200,
                80,
                new OcrInputState(VisualState: WindowVisualState.Minimized)));
        Assert.Equal(ErrorCode.ERR_WINDOW_MINIMIZED, minEx.ErrorCode);

        OcrOperationException protEx = await Assert.ThrowsAsync<OcrOperationException>(() =>
            engine.RecognizeDetailedAsync(
                pixels,
                200,
                80,
                new OcrInputState(CaptureProtected: true)));
        Assert.Equal(ErrorCode.ERR_CAPTURE_PROTECTED, protEx.ErrorCode);

        OcrRecognitionResult untrusted = await engine.RecognizeDetailedAsync(
            pixels,
            200,
            80,
            new OcrInputState(FrameTrust: FrameTrust.UntrustedOccluded));
        Assert.Equal(FrameTrust.UntrustedOccluded, untrusted.FrameTrust);
        Assert.False(untrusted.IsActionableTrust);
    }

    [Fact]
    public async Task RecognizeDetailedAsync_SmallText2xUpscale_ImprovesRecognitionAndRestoresOriginalCoordinates()
    {
        const int width = 640;
        const int height = 220;
        const int smallX = 40;
        const int smallY = 124;

        // 顶部正常字号 + 底部小尺寸高密度文本（14px，1x 识别通常出现漏字或拆偏旁错字，触发 2x 放大重识）
        byte[] pixels = OffscreenBgraTextRenderer.Render(
            width,
            height,
            [
                new("正常标题 Header", 40, 24, FontHeightPx: 30),
                new("提交确认按钮  SmallText 26100", smallX, smallY, FontHeightPx: 14)
            ]);

        using var noUpscaleEngine = new WindowsMediaOcrEngine(new WindowsMediaOcrOptions(EnableAutoSmallTextUpscale: false));
        OcrRecognitionResult raw1x = await noUpscaleEngine.RecognizeDetailedAsync(pixels, width, height);

        using var upscaleEngine = new WindowsMediaOcrEngine(new WindowsMediaOcrOptions(
            EnableAutoSmallTextUpscale: true,
            SmallLineHeightThresholdPx: 22));
        OcrRecognitionResult enhanced = await upscaleEngine.RecognizeDetailedAsync(pixels, width, height);

        _output.WriteLine($"1x 识别结果: {raw1x.NormalizedFullText}");
        _output.WriteLine($"2x 增强识别结果 (UsedUpscale={enhanced.UsedSmallTextUpscale}, Regions={enhanced.UpscaledRegionCount}): {enhanced.NormalizedFullText}");

        Assert.True(enhanced.UsedSmallTextUpscale);
        Assert.True(enhanced.UpscaledRegionCount >= 1);
        Assert.Contains("正常标题", enhanced.NormalizedFullText, StringComparison.Ordinal);
        Assert.Contains("提交", enhanced.NormalizedFullText, StringComparison.Ordinal);
        Assert.Contains("按钮", enhanced.NormalizedFullText, StringComparison.Ordinal);
        Assert.Contains("26100", enhanced.NormalizedFullText, StringComparison.Ordinal);

        // 核验小字坐标必须已准确还原回原图 FramePx（y 应贴近 smallY=124，绝不能被留在 2x 坐标系 ~248）
        OcrLineHit? smallLine = enhanced.Lines.FirstOrDefault(l =>
            l.Text.Contains("提交", StringComparison.Ordinal) ||
            l.Text.Contains("SmallText", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(smallLine);
        Assert.True(smallLine!.WasUpscaled2x);
        Assert.InRange(smallLine.TopLeft.Y, smallY - 12, smallY + 18);
        Assert.InRange(smallLine.BottomRight.Y, smallY + 6, smallY + 32);
        Assert.InRange(smallLine.TopLeft.X, smallX - 16, smallX + 32);

        // 同时验证 ForceUpscale2x 在小字号（15px）小图上的坐标缩放一致性
        byte[] tinyPixels = OffscreenBgraTextRenderer.Render(
            320,
            70,
            [new("确认按钮 Save", 28, 22, FontHeightPx: 15)]);
        OcrRecognitionResult forced = await upscaleEngine.RecognizeDetailedAsync(
            tinyPixels,
            320,
            70,
            new OcrInputState(ForceUpscale2x: true));
        Assert.True(forced.UsedSmallTextUpscale);
        Assert.Contains("按钮", forced.NormalizedFullText, StringComparison.Ordinal);
        Assert.Contains("Save", forced.NormalizedFullText, StringComparison.OrdinalIgnoreCase);
        Assert.All(forced.Lines, line =>
        {
            Assert.True(line.BottomRight.X <= 320);
            Assert.True(line.BottomRight.Y <= 70);
            Assert.InRange(line.TopLeft.Y, 10, 40);
        });
    }

    [Fact]
    public async Task RecognizeDetailedAsync_OversizedImageTiling_MergesCrossTileTextAndDeduplicatesOverlaps()
    {
        const int width = 760;
        const int height = 420;

        // 将一行文本横跨 x=280 瓦片接缝，并在重叠带 y=220~260 与右下角布置额外文本
        byte[] pixels = OffscreenBgraTextRenderer.Render(
            width,
            height,
            [
                new("确定提交  后台测试  PhantomWin", 110, 80, FontHeightPx: 28),
                new("跨块文本  OverlapMerge 26100", 140, 224, FontHeightPx: 28),
                new("右下角按钮  Confirm", 440, 320, FontHeightPx: 28)
            ]);

        // 注入较小的 internal MaxImageDimension=280 与重叠边距 120，在高速下强迫切分多块瓦片
        using var tiledEngine = new WindowsMediaOcrEngine(
            maxImageDimension: 280,
            tileOverlapPx: 120,
            enableAutoSmallTextUpscale: false);

        OcrRecognitionResult result = await tiledEngine.RecognizeDetailedAsync(pixels, width, height);
        _output.WriteLine($"Tiles={result.TileCount}, Lines={result.Lines.Count}, Full:\n{result.NormalizedFullText}");
        foreach (OcrLineHit l in result.Lines)
        {
            _output.WriteLine($"  Line [{l.TopLeft}..{l.BottomRight}] '{l.Text}' Words: {string.Join(" | ", l.Words.Select(w => $"{w.Text}@({w.TopLeft.X},{w.TopLeft.Y}-{w.BottomRight.X},{w.BottomRight.Y})"))}");
        }

        Assert.True(result.UsedTiling);
        Assert.True(result.TileCount >= 6);
        Assert.Contains("确定提交", result.NormalizedFullText, StringComparison.Ordinal);
        Assert.Contains("PhantomWin", result.NormalizedFullText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("跨块文本", result.NormalizedFullText, StringComparison.Ordinal);
        Assert.Contains("OverlapMerge", result.NormalizedFullText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("右下角按钮", result.NormalizedFullText, StringComparison.Ordinal);
        Assert.Contains("Confirm", result.NormalizedFullText, StringComparison.OrdinalIgnoreCase);

        // 重叠去重验证：不应该出现重复的整行或多份 PhantomWin / Confirm
        int confirmLineCount = result.Lines.Count(l => l.Text.Contains("Confirm", StringComparison.OrdinalIgnoreCase));
        int phantomCount = result.Lines.Count(l => l.Text.Contains("PhantomWin", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, confirmLineCount);
        Assert.Equal(1, phantomCount);

        // 坐标还原回原图坐标验证（右下角按钮 y=320 必须 > 280）
        OcrLineHit? bottomRightLine = result.Lines.FirstOrDefault(l => l.Text.Contains("Confirm", StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(bottomRightLine);
        Assert.True(bottomRightLine!.TopLeft.X >= 420);
        Assert.True(bottomRightLine.TopLeft.Y >= 300);
        Assert.True(bottomRightLine.BottomRight.X <= width);
        Assert.True(bottomRightLine.BottomRight.Y <= height);
    }

    [Fact]
    public async Task RecognizeDetailedAsync_RepeatedCalls_ReleaseWinRtResourcesAndRespectDispose()
    {
        const int width = 480;
        const int height = 160;
        byte[] pixels = OffscreenBgraTextRenderer.Render(
            width,
            height,
            [new("后台确认验证 PhantomWin 26100", 24, 52, FontHeightPx: 28)]);

        using var engine = new WindowsMediaOcrEngine();
        // 预热
        _ = await engine.RecognizeDetailedAsync(pixels, width, height);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        using Process proc = Process.GetCurrentProcess();
        proc.Refresh();
        int baselineHandles = proc.HandleCount;

        for (int i = 0; i < 40; i++)
        {
            OcrRecognitionResult res = await engine.RecognizeDetailedAsync(pixels, width, height);
            Assert.Contains("后台确认验证", res.NormalizedFullText, StringComparison.Ordinal);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        proc.Refresh();
        int afterHandles = proc.HandleCount;
        int handleDelta = afterHandles - baselineHandles;
        _output.WriteLine($"40轮 OCR 句柄变化: baseline={baselineHandles}, after={afterHandles}, delta={handleDelta}");
        Assert.True(handleDelta < 64, $"WinRT 资源释放后句柄增长过大: delta={handleDelta}");

        engine.Dispose();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => engine.RecognizeAsync(pixels, width, height, CancellationToken.None));
    }

    [Fact]
    public async Task RecognizeAsync_800x300RegionLatencyBaseline_P50Below150ms()
    {
        const int width = 800;
        const int height = 300;
        byte[] pixels = OffscreenBgraTextRenderer.Render(
            width,
            height,
            [
                new("确定  提交  后台测试  PhantomWin  26100", 32, 48, FontHeightPx: 28),
                new("取消  设置  中文识别验证  Performance", 32, 130, FontHeightPx: 28),
                new("状态: 运行中  Ready", 32, 212, FontHeightPx: 26)
            ]);

        using var engine = new WindowsMediaOcrEngine();
        // 预热 3 次避免冷启动 JIT/WinRT 激活干扰稳态基线
        for (int w = 0; w < 3; w++)
        {
            OcrRecognitionResult warmup = await engine.RecognizeDetailedAsync(pixels, width, height);
            Assert.Contains("确定", warmup.NormalizedFullText, StringComparison.Ordinal);
        }

        const int sampleCount = 25;
        var durationsMs = new double[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            long t0 = Stopwatch.GetTimestamp();
            OcrRecognitionResult res = await engine.RecognizeDetailedAsync(pixels, width, height);
            double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
            durationsMs[i] = ms;
            Assert.Contains("PhantomWin", res.NormalizedFullText, StringComparison.OrdinalIgnoreCase);
        }

        Array.Sort(durationsMs);
        double p50 = durationsMs[sampleCount / 2];
        double p95 = durationsMs[(int)Math.Ceiling(sampleCount * 0.95) - 1];
        _output.WriteLine($"800x300 OCR 稳态耗时基线 (N={sampleCount}): P50={p50:F2}ms, P95={p95:F2}ms, Min={durationsMs[0]:F2}ms, Max={durationsMs[^1]:F2}ms");

        Assert.True(p50 < 150.0, $"800x300 OCR P50={p50:F2}ms 超出终审方案 §3.3 门禁 (< 150ms)。");
    }

    [Fact]
    public async Task RecognizeDetailedAsync_BlankImageCancellationAndInvalidArguments_BehaveSafely()
    {
        using var engine = new WindowsMediaOcrEngine();

        // 1. 纯白空白图像不应误触发 2x 放大且返回空行集合
        byte[] blank = OffscreenBgraTextRenderer.Render(160, 80, []);
        OcrRecognitionResult blankRes = await engine.RecognizeDetailedAsync(blank, 160, 80);
        Assert.Empty(blankRes.Lines);
        Assert.False(blankRes.UsedSmallTextUpscale);
        Assert.Equal(string.Empty, blankRes.NormalizedFullText);

        // 2. 极小 2x2 图像强制 2x 放大不越界不异常
        byte[] tiny2x2 = new byte[2 * 2 * 4];
        Array.Fill(tiny2x2, (byte)255);
        OcrRecognitionResult tinyRes = await engine.RecognizeDetailedAsync(
            tiny2x2, 2, 2, new OcrInputState(ForceUpscale2x: true));
        Assert.Empty(tinyRes.Lines);

        // 3. 取消令牌与非法参数防护
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.RecognizeDetailedAsync(blank, 160, 80, ct: cts.Token));

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            engine.RecognizeDetailedAsync(null!, 10, 10));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            engine.RecognizeDetailedAsync(blank, 0, 80));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            engine.RecognizeDetailedAsync(new byte[16], 100, 100));
    }

    [Fact]
    public void FindMissedTextBands_SplitsHorizontalBlankGapsAndPrunesThinBorders()
    {
        const int width = 1440;
        const int height = 160;
        byte[] pixels = OffscreenBgraTextRenderer.Render(
            width,
            height,
            [
                new("LeftTag 10", 80, 64, FontHeightPx: 12),
                new("RightTag 20", 1140, 64, FontHeightPx: 12)
            ]);

        // 在左右窗口边缘画 2px 垂直深色边框，验证不会被并入大跨度整行条带
        for (int y = 50; y < 90; y++)
        {
            for (int bx = 0; bx < 2; bx++)
            {
                int leftOff = ((y * width) + bx) * 4;
                pixels[leftOff] = 32; pixels[leftOff + 1] = 32; pixels[leftOff + 2] = 32;
                int rightOff = ((y * width) + (width - 1 - bx)) * 4;
                pixels[rightOff] = 32; pixels[rightOff + 1] = 32; pixels[rightOff + 2] = 32;
            }
        }

        List<ImageBufferHelper.PixelRegion> bands = ImageBufferHelper.FindMissedTextBands(
            pixels,
            width,
            height,
            recognizedLines: [],
            smallLineHeightThresholdPx: 22);

        Assert.Equal(2, bands.Count);
        Assert.All(bands, b => Assert.True(b.Width < 360, $"期望拆出紧凑 ROI，实际宽度={b.Width}"));
        Assert.Contains(bands, b => b.X <= 80 && b.X + b.Width >= 140);
        Assert.Contains(bands, b => b.X <= 1140 && b.X + b.Width >= 1200);

        // 若左侧文本块已被 1x 识别覆盖，则仅保留右侧漏识块
        var coveredLeft = new OcrLineHit(
            Text: "LeftTag 10",
            RawText: "LeftTag 10",
            TopLeft: new FramePx(76, 62),
            BottomRight: new FramePx(220, 82),
            Words: []);
        List<ImageBufferHelper.PixelRegion> remaining = ImageBufferHelper.FindMissedTextBands(
            pixels,
            width,
            height,
            recognizedLines: [coveredLeft],
            smallLineHeightThresholdPx: 22);

        Assert.Single(remaining);
        Assert.True(remaining[0].X >= 1000 && remaining[0].Width < 360);
    }

    private static string FindUnavailableWellFormedLanguageTag()
    {
        string[] candidates = ["qaa-Latn", "tlh-Piqd", "fr-FR", "de-DE", "ja-JP", "ko-KR", "ar-SA", "es-ES"];
        foreach (string tag in candidates)
        {
            if (!WindowsMediaOcrEngine.IsLanguageSupported(tag))
            {
                return tag;
            }
        }

        throw new InvalidOperationException("找不到用于验证缺失错误码的未安装 OCR 语言包。");
    }
}
