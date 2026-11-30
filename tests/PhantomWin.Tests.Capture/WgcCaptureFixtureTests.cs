using System.Diagnostics;
using PhantomWin.Capture;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Interfaces;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Geometry;
using Xunit;
using Xunit.Abstractions;

namespace PhantomWin.Tests.Capture;

[Collection("CaptureSequential")]
public sealed class WgcCaptureFixtureTests
{
    private readonly ITestOutputHelper _output;

    public WgcCaptureFixtureTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task CaptureAsync_OffscreenFixtureWpf_ReturnsValidPngBase64HashBorderAndGeometry()
    {
        nint fgBefore = TestWin32.GetForegroundWindow();

        await using var wpf = await OffscreenFixtureWpfSession.StartAsync(
            title: "M2-Capture-Wpf-Offscreen",
            state: "normal",
            bounds: "-2400,-2400,520,400");

        using var engine = new WgcCaptureEngine();
        ICaptureEngine contractEngine = engine;

        CaptureFrameResult result = await contractEngine.CaptureAsync(wpf.Identity, null, CancellationToken.None);

        Assert.NotNull(result.ImageBase64Png);
        Assert.StartsWith("sha256-", result.FrameHash, StringComparison.Ordinal);
        Assert.Equal(71, result.FrameHash.Length);
        Assert.Equal(FrameTrust.Trusted, result.Trust);
        Assert.True(result.Border is BorderStatus.None or BorderStatus.System, $"预期明确 BorderStatus，实际为 {result.Border}");
        Assert.Equal(1, result.Geometry.GeometryVersion);
        Assert.Equal(new FramePx(0, 0), result.Geometry.CropOrigin);
        Assert.True(result.Geometry.MonitorDpi > 0);
        Assert.True(result.Geometry.SystemDpi > 0);
        Assert.Equal(DpiAwarenessKind.PerMonitorV2, result.Geometry.TargetAwareness);

        (int pngW, int pngH, byte[] pngBgra) = await PngTestDecoder.DecodeBase64PngAsync(result.ImageBase64Png!);
        Assert.Equal(result.Geometry.ContentSize.Width, pngW);
        Assert.Equal(result.Geometry.ContentSize.Height, pngH);
        Assert.True(pngW >= 480 && pngH >= 360, $"WPF 抓帧尺寸异常: {pngW}x{pngH}");
        Assert.True(PngTestDecoder.HasNonUniformPixels(pngBgra), "离线 WPF 窗口抓帧像素不应为纯色");

        Assert.Equal(fgBefore, TestWin32.GetForegroundWindow());
        _output.WriteLine($"Offscreen Fixture.Wpf: size={pngW}x{pngH}, border={result.Border}, hash={result.FrameHash[..18]}...");
    }

    [Fact]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task CaptureBgraAsync_DirectOcrPipelineBuffer_MatchesPngDecodedPixelsAndCropRegion()
    {
        await using var wpf = await OffscreenFixtureWpfSession.StartAsync(
            title: "M2-Capture-Wpf-Crop",
            state: "normal",
            bounds: "-2400,-2400,520,400");

        using var engine = new WgcCaptureEngine();

        CapturedBgraFrame fullBgra = await engine.CaptureBgraAsync(wpf.Identity);
        Assert.Equal(fullBgra.Width * fullBgra.Height * 4, fullBgra.BgraPixels.Length);
        Assert.Equal(fullBgra.Width, fullBgra.Geometry.ContentSize.Width);
        Assert.Equal(fullBgra.Height, fullBgra.Geometry.ContentSize.Height);
        Assert.True(PngTestDecoder.HasNonUniformPixels(fullBgra.BgraPixels));

        ScreenRect ext = fullBgra.Geometry.ExtFrameBounds;
        var cropRegion = new ScreenRect(ext.Left + 48, ext.Top + 64, ext.Left + 268, ext.Top + 214);

        CaptureFrameResult croppedPngResult = await engine.CaptureAsync(wpf.Identity, cropRegion, CancellationToken.None);
        CapturedBgraFrame croppedBgraResult = await engine.CaptureBgraAsync(wpf.Identity, cropRegion);

        Assert.Equal(new PixelSize(220, 150), croppedPngResult.Geometry.ContentSize);
        Assert.Equal(new FramePx(48, 64), croppedPngResult.Geometry.CropOrigin);
        Assert.Equal(croppedBgraResult.FrameHash, croppedPngResult.FrameHash);

        (int pngW, int pngH, byte[] decodedCropPixels) = await PngTestDecoder.DecodeBase64PngAsync(croppedPngResult.ImageBase64Png!);
        Assert.Equal(220, pngW);
        Assert.Equal(150, pngH);
        Assert.Equal(croppedBgraResult.BgraPixels, decodedCropPixels);

        // 验证 FramePx <-> ScreenPx 裁剪坐标精准换算
        ScreenPx topLeftScreen = CoordinateConverter.FrameToScreen(new FramePx(0, 0), croppedPngResult.Geometry);
        ScreenPx bottomRightScreen = CoordinateConverter.FrameToScreen(new FramePx(220, 150), croppedPngResult.Geometry);
        Assert.Equal(new ScreenPx(cropRegion.Left, cropRegion.Top), topLeftScreen);
        Assert.Equal(new ScreenPx(cropRegion.Right, cropRegion.Bottom), bottomRightScreen);
        Assert.Equal(new FramePx(0, 0), CoordinateConverter.ScreenToFrame(topLeftScreen, croppedPngResult.Geometry));

        // 核对裁剪像素内容与全帧对应子矩形逐字节一致（若窗口静止）
        if (croppedBgraResult.Freshness == FrameFreshnessStatus.NoNewFrameDirtyUnchanged)
        {
            int fullStride = fullBgra.Width * 4;
            int cropStride = 220 * 4;
            for (int row = 0; row < 150; row++)
            {
                ReadOnlySpan<byte> expectedRow = fullBgra.BgraPixels.AsSpan(((64 + row) * fullStride) + (48 * 4), cropStride);
                ReadOnlySpan<byte> actualRow = croppedBgraResult.BgraPixels.AsSpan(row * cropStride, cropStride);
                Assert.True(expectedRow.SequenceEqual(actualRow), $"裁剪图像第 {row} 行像素与全帧子矩形不一致");
            }
        }

        // 超出窗口范围的无交集裁剪请求必须返回 ERR_INVALID_ARGUMENT
        var disjointRegion = new ScreenRect(ext.Right + 100, ext.Bottom + 100, ext.Right + 200, ext.Bottom + 200);
        CaptureOperationException badRegionEx = await Assert.ThrowsAsync<CaptureOperationException>(
            () => engine.CaptureAsync(wpf.Identity, disjointRegion, CancellationToken.None));
        Assert.Equal(ErrorCode.ERR_INVALID_ARGUMENT, badRegionEx.ErrorCode);
    }

    [Fact]
    public async Task CaptureAsync_MinimizedFixtureWpf_ReturnsErrWindowMinimized()
    {
        nint fgBefore = TestWin32.GetForegroundWindow();

        await using var wpf = await OffscreenFixtureWpfSession.StartAsync(
            title: "M2-Capture-Wpf-Minimized",
            state: "minimized",
            bounds: "-2400,-2400,520,400");

        using var engine = new WgcCaptureEngine();
        var sw = Stopwatch.StartNew();
        CaptureOperationException ex = await Assert.ThrowsAsync<CaptureOperationException>(
            () => engine.CaptureAsync(wpf.Identity, null, CancellationToken.None));
        sw.Stop();

        Assert.Equal(ErrorCode.ERR_WINDOW_MINIMIZED, ex.ErrorCode);
        Assert.True(sw.ElapsedMilliseconds < 250, $"最小化检测应在未等待超时前快速失败，实际耗时 {sw.ElapsedMilliseconds}ms");
        Assert.Equal(fgBefore, TestWin32.GetForegroundWindow());
    }

    [Fact]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task CaptureAsync_ClosedFixtureWpf_ReturnsErrStaleWindow()
    {
        await using var wpf = await OffscreenFixtureWpfSession.StartAsync(
            title: "M2-Capture-Wpf-Stale",
            state: "normal",
            bounds: "-2400,-2400,520,400");

        using var engine = new WgcCaptureEngine();
        _ = await engine.CaptureBgraAsync(wpf.Identity);
        Assert.True(engine.SessionPool.ContainsSession(wpf.Hwnd));

        await wpf.StopAndWaitAsync();

        CaptureOperationException ex = await Assert.ThrowsAsync<CaptureOperationException>(
            () => engine.CaptureAsync(wpf.Identity, null, CancellationToken.None));
        Assert.Equal(ErrorCode.ERR_STALE_WINDOW, ex.ErrorCode);

        // 进程 PID 不匹配也必须判定为 ERR_STALE_WINDOW
        var mismatchedPid = wpf.Identity with { Pid = wpf.Identity.Pid + 999999 };
        CaptureOperationException mismatchEx = await Assert.ThrowsAsync<CaptureOperationException>(
            () => engine.CaptureAsync(mismatchedPid, null, CancellationToken.None));
        Assert.Equal(ErrorCode.ERR_STALE_WINDOW, mismatchEx.ErrorCode);
    }

    [Fact]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task PerformanceBaseline_And_100ConsecutiveCaptures_ZeroHandleAndMemoryLeak()
    {
        await using var wpf = await OffscreenFixtureWpfSession.StartAsync(
            title: "M2-Capture-Wpf-Perf",
            state: "normal",
            bounds: "-2400,-2400,520,400");

        // 1. 冷启动首帧 P95 < 300ms 验证（12 轮独立冷会话）
        var coldLatenciesMs = new List<double>(12);
        for (int i = 0; i < 12; i++)
        {
            using var coldEngine = new WgcCaptureEngine();
            var sw = Stopwatch.StartNew();
            CapturedBgraFrame first = await coldEngine.CaptureBgraAsync(wpf.Identity);
            sw.Stop();
            Assert.True(first.Width > 0 && first.Height > 0);
            coldLatenciesMs.Add(sw.Elapsed.TotalMilliseconds);
        }

        double coldP50 = PngTestDecoder.Percentile(coldLatenciesMs, 0.50);
        double coldP95 = PngTestDecoder.Percentile(coldLatenciesMs, 0.95);
        _output.WriteLine($"Cold First Frame (12 runs): P50={coldP50:F2}ms, P95={coldP95:F2}ms");
        Assert.True(coldP95 < 300.0, $"冷首帧 P95 超标: {coldP95:F2}ms >= 300ms");

        // 2. 已建立会话连续 100 次抓帧性能与零泄漏基线
        using var warmEngine = new WgcCaptureEngine();
        for (int w = 0; w < 5; w++)
        {
            _ = await warmEngine.CaptureBgraAsync(wpf.Identity);
        }

        ForceGcStabilize();
        Process proc = Process.GetCurrentProcess();
        proc.Refresh();
        int baselineHandles = proc.HandleCount;
        long baselinePrivateBytes = proc.PrivateMemorySize64;
        uint baselineGdi = TestWin32.GetGuiResources(proc.Handle, TestWin32.GrGdiObjects);
        uint baselineUser = TestWin32.GetGuiResources(proc.Handle, TestWin32.GrUserObjects);

        var warmLatenciesMs = new List<double>(100);
        for (int i = 0; i < 100; i++)
        {
            var sw = Stopwatch.StartNew();
            CapturedBgraFrame frame = await warmEngine.CaptureBgraAsync(wpf.Identity);
            sw.Stop();
            warmLatenciesMs.Add(sw.Elapsed.TotalMilliseconds);
            Assert.Equal(FrameTrust.Trusted, frame.Trust);
            Assert.NotEmpty(frame.BgraPixels);
        }

        double warmP50 = PngTestDecoder.Percentile(warmLatenciesMs, 0.50);
        double warmP95 = PngTestDecoder.Percentile(warmLatenciesMs, 0.95);
        _output.WriteLine($"Warm Session (100 BGRA readbacks): P50={warmP50:F2}ms, P95={warmP95:F2}ms");
        Assert.True(warmP50 < 40.0, $"已建立会话取帧 P50 超标: {warmP50:F2}ms >= 40ms");

        CapturePoolDiagnostics midDiag = warmEngine.GetDiagnostics();
        Assert.Equal(1, midDiag.ActiveSessions);
        Assert.Equal(1, midDiag.ActiveFramePools);
        Assert.Equal(1, midDiag.ActiveWgcCaptureSessions);
        Assert.True(midDiag.FramesConsumedAndDisposed >= 1);

        warmEngine.Dispose();
        ForceGcStabilize();

        proc.Refresh();
        int afterHandles = proc.HandleCount;
        long afterPrivateBytes = proc.PrivateMemorySize64;
        uint afterGdi = TestWin32.GetGuiResources(proc.Handle, TestWin32.GrGdiObjects);
        uint afterUser = TestWin32.GetGuiResources(proc.Handle, TestWin32.GrUserObjects);

        CapturePoolDiagnostics endDiag = warmEngine.GetDiagnostics();
        Assert.Equal(0, endDiag.ActiveSessions);
        Assert.Equal(0, endDiag.ActiveD3dDevices);
        Assert.Equal(0, endDiag.ActiveWinrtDevices);
        Assert.Equal(0, endDiag.ActiveCaptureItems);
        Assert.Equal(0, endDiag.ActiveFramePools);
        Assert.Equal(0, endDiag.ActiveWgcCaptureSessions);
        Assert.Equal(0, endDiag.ActiveGpuTextures);

        int handleDelta = afterHandles - baselineHandles;
        long privateDeltaBytes = afterPrivateBytes - baselinePrivateBytes;
        long maxAllowedPrivateDelta = Math.Max(12L * 1024 * 1024, (long)(baselinePrivateBytes * 0.10));

        _output.WriteLine(
            $"Leak Check: Handles {baselineHandles}->{afterHandles} (delta={handleDelta}), " +
            $"GDI {baselineGdi}->{afterGdi}, USER {baselineUser}->{afterUser}, " +
            $"PrivateBytes {baselinePrivateBytes / (1024.0 * 1024.0):F2}MB->{afterPrivateBytes / (1024.0 * 1024.0):F2}MB (delta={privateDeltaBytes / 1024.0:F1}KB)");

        Assert.True(handleDelta <= 10, $"100 次连续抓帧后句柄数发生泄漏: {baselineHandles} -> {afterHandles} (delta={handleDelta})");
        Assert.True((int)afterGdi - (int)baselineGdi <= 2, $"GDI 对象数泄漏: {baselineGdi} -> {afterGdi}");
        Assert.True((int)afterUser - (int)baselineUser <= 2, $"USER 对象数泄漏: {baselineUser} -> {afterUser}");
        Assert.True(privateDeltaBytes <= maxAllowedPrivateDelta,
            $"私有内存超出基线容限: {baselinePrivateBytes} -> {afterPrivateBytes} (delta={privateDeltaBytes}, limit={maxAllowedPrivateDelta})");
    }

    private static void ForceGcStabilize()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }
}
