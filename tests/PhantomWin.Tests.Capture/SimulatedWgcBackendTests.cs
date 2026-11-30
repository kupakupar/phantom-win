using System.Collections.Concurrent;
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

/// <summary>
/// 基于内部 <see cref="IWgcCaptureBackend"/> 替身与真实离屏 Win32/Fixture.Wpf 窗口的 Wave-1 确定性集成测试集：
/// 覆盖会话池容量 4 LRU 淘汰、30s 空闲回收、ContentSize 重建、geometryVersion 递增与 ERR_FRAME_STALE、
/// ERR_STALE_WINDOW、ERR_CAPTURE_TIMEOUT、Chromium UntrustedOccluded、区域裁剪与百次抓帧零泄漏基线。
/// </summary>
[Collection("CaptureSequential")]
public sealed class SimulatedWgcBackendTests
{
    private readonly ITestOutputHelper _output;

    public SimulatedWgcBackendTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public async Task SimulatedBackend_SessionPool_MaxCapacity4_EvictsLruAndDisposesSession()
    {
        nint fgBefore = TestWin32.GetForegroundWindow();

        using var w1 = await OffscreenTestWindow.CreateAsync(title: "SimPool-W1", x: -2400, y: -2400, width: 320, height: 240);
        using var w2 = await OffscreenTestWindow.CreateAsync(title: "SimPool-W2", x: -2400, y: -2100, width: 320, height: 240);
        using var w3 = await OffscreenTestWindow.CreateAsync(title: "SimPool-W3", x: -2400, y: -1800, width: 320, height: 240);
        using var w4 = await OffscreenTestWindow.CreateAsync(title: "SimPool-W4", x: -2400, y: -1500, width: 320, height: 240);
        using var w5 = await OffscreenTestWindow.CreateAsync(title: "SimPool-W5", x: -2400, y: -1200, width: 320, height: 240);

        using var backend = new SimulatedWgcCaptureBackend();
        using var engine = new WgcCaptureEngine(
            backend,
            new CaptureOptions
            {
                MaxPoolSize = 4,
                IdleTimeout = TimeSpan.FromSeconds(30),
                SweepInterval = TimeSpan.FromSeconds(10)
            });

        _ = await engine.CaptureBgraAsync(w1.Identity);
        _ = await engine.CaptureBgraAsync(w2.Identity);
        _ = await engine.CaptureBgraAsync(w3.Identity);
        _ = await engine.CaptureBgraAsync(w4.Identity);

        Assert.Equal(4, engine.SessionPool.PoolCount);
        Assert.Equal(4, backend.ActiveSessionCount);

        // 再次访问 w1，使 w2 成为最久未使用（LRU）
        _ = await engine.CaptureBgraAsync(w1.Identity);

        // 第 5 个窗口进入池中，应淘汰 w2
        _ = await engine.CaptureBgraAsync(w5.Identity);

        Assert.Equal(4, engine.SessionPool.PoolCount);
        Assert.False(engine.SessionPool.ContainsSession(w2.Hwnd));
        Assert.True(engine.SessionPool.ContainsSession(w1.Hwnd));
        Assert.True(engine.SessionPool.ContainsSession(w3.Hwnd));
        Assert.True(engine.SessionPool.ContainsSession(w4.Hwnd));
        Assert.True(engine.SessionPool.ContainsSession(w5.Hwnd));

        CapturePoolDiagnostics diag = engine.GetDiagnostics();
        Assert.Equal(4, diag.ActiveSessions);
        Assert.Equal(1, diag.LruEvictedSessions);
        Assert.Equal(4, backend.ActiveSessionCount);
        Assert.Equal(1, backend.DisposedSessionCount);

        engine.Dispose();
        Assert.Equal(0, engine.SessionPool.PoolCount);
        Assert.Equal(0, backend.ActiveSessionCount);
        Assert.Equal(5, backend.DisposedSessionCount);
        Assert.Equal(fgBefore, TestWin32.GetForegroundWindow());
    }

    [Fact]
    public async Task SimulatedBackend_SessionPool_Idle30Seconds_AutoReclaimsAndResetsDevice()
    {
        var manualTime = new ManualTimeProvider();
        using var window = await OffscreenTestWindow.CreateAsync(title: "SimIdle-30s");
        using var backend = new SimulatedWgcCaptureBackend();

        using var engine = new WgcCaptureEngine(
            backend,
            new CaptureOptions
            {
                MaxPoolSize = 4,
                IdleTimeout = TimeSpan.FromSeconds(30),
                SweepInterval = TimeSpan.FromSeconds(5)
            },
            timeProvider: manualTime);

        CapturedBgraFrame frame = await engine.CaptureBgraAsync(window.Identity);
        Assert.Equal(320, frame.Width);
        Assert.Equal(240, frame.Height);
        Assert.Equal(1, engine.SessionPool.PoolCount);
        Assert.Equal(1, backend.ActiveSessionCount);
        Assert.Equal(0, backend.DeviceResetCount);

        // 前进 29s（未满 30s），会话必须保持活跃
        manualTime.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(1, engine.SessionPool.PoolCount);
        Assert.Equal(1, backend.ActiveSessionCount);

        // 再前进 2s（累计 31s >= 30s），定时扫描触发自动回收并释放设备
        manualTime.Advance(TimeSpan.FromSeconds(2));

        CapturePoolDiagnostics afterIdle = engine.GetDiagnostics();
        Assert.Equal(0, engine.SessionPool.PoolCount);
        Assert.Equal(0, afterIdle.ActiveSessions);
        Assert.Equal(1, afterIdle.IdleReclaimedSessions);
        Assert.Equal(0, backend.ActiveSessionCount);
        Assert.Equal(1, backend.DisposedSessionCount);
        Assert.True(backend.DeviceResetCount >= 1);
    }

    [Fact]
    public async Task SimulatedBackend_SessionPool_RealTimerSweep_ReclaimsExpiredIdleSession()
    {
        using var window = await OffscreenTestWindow.CreateAsync(title: "SimIdle-RealTimer");
        using var backend = new SimulatedWgcCaptureBackend();

        using var engine = new WgcCaptureEngine(
            backend,
            new CaptureOptions
            {
                MaxPoolSize = 4,
                IdleTimeout = TimeSpan.FromMilliseconds(150),
                SweepInterval = TimeSpan.FromMilliseconds(40)
            });

        _ = await engine.CaptureBgraAsync(window.Identity);
        Assert.Equal(1, engine.SessionPool.PoolCount);

        await Task.Delay(350);

        CapturePoolDiagnostics diag = engine.GetDiagnostics();
        Assert.Equal(0, engine.SessionPool.PoolCount);
        Assert.Equal(0, diag.ActiveSessions);
        Assert.Equal(1, diag.IdleReclaimedSessions);
        Assert.Equal(0, backend.ActiveSessionCount);
        Assert.True(backend.DeviceResetCount >= 1);
    }

    [Fact]
    public async Task SimulatedBackend_MoveAndResize_IncrementsGeometryVersion_RecreatesPool_AndMarksOldFrameStale()
    {
        using var window = await OffscreenTestWindow.CreateAsync(
            title: "SimMoveResize",
            x: -2400,
            y: -2400,
            width: 320,
            height: 240);
        using var backend = new SimulatedWgcCaptureBackend();
        using var engine = new WgcCaptureEngine(backend);

        CapturedBgraFrame frame1 = await engine.CaptureBgraAsync(window.Identity);
        Assert.Equal(1, frame1.Geometry.GeometryVersion);
        Assert.Equal(320, frame1.Width);
        Assert.Equal(240, frame1.Height);
        engine.EnsureFrameFresh(frame1.Geometry, window.Identity);

        // 移动真实离屏 HWND 位置 -> 旧帧失效 (ERR_FRAME_STALE)，新捕获几何版本严格递增
        Assert.True(await window.MoveAndResizeAsync(-2520, -2460, 320, 240));
        await Task.Delay(40);

        CaptureOperationException staleMove = Assert.Throws<CaptureOperationException>(
            () => engine.EnsureFrameFresh(frame1.Geometry, window.Identity));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, staleMove.ErrorCode);

        CapturedBgraFrame frame2 = await engine.CaptureBgraAsync(window.Identity);
        Assert.True(frame2.Geometry.GeometryVersion > frame1.Geometry.GeometryVersion);
        Assert.Equal(-2520, frame2.Geometry.ExtFrameBounds.Left);
        Assert.Equal(-2460, frame2.Geometry.ExtFrameBounds.Top);

        // 缩放真实离屏 HWND 尺寸 -> 触发 ContentSize 变化重建帧池，版本号继续递增
        Assert.True(await window.MoveAndResizeAsync(-2520, -2460, 480, 320));
        await Task.Delay(40);

        CapturedBgraFrame frame3 = await engine.CaptureBgraAsync(window.Identity);
        Assert.True(frame3.Geometry.GeometryVersion > frame2.Geometry.GeometryVersion);
        Assert.Equal(480, frame3.Width);
        Assert.Equal(320, frame3.Height);
        Assert.Equal(new PixelSize(480, 320), frame3.Geometry.ContentSize);
        Assert.True(engine.GetDiagnostics().FramePoolRecreateCount >= 1, "尺寸变化应触发帧池重建");

        CaptureOperationException staleResize = Assert.Throws<CaptureOperationException>(
            () => engine.EnsureFrameFresh(frame2.Geometry, window.Identity));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, staleResize.ErrorCode);
    }

    [Fact]
    public async Task SimulatedBackend_ClosedFixtureWpf_ReturnsErrStaleWindow_AndEvictsSession()
    {
        await using var wpf = await OffscreenFixtureWpfSession.StartAsync(
            title: "M2-Sim-Closed-Wpf",
            state: "normal",
            bounds: "-2400,-2400,520,400");

        using var backend = new SimulatedWgcCaptureBackend();
        using var engine = new WgcCaptureEngine(backend);

        CapturedBgraFrame initial = await engine.CaptureBgraAsync(wpf.Identity);
        Assert.True(initial.Width >= 480 && initial.Height >= 360);
        Assert.True(engine.SessionPool.ContainsSession(wpf.Hwnd));

        await wpf.StopAndWaitAsync();

        CaptureOperationException staleEx = await Assert.ThrowsAsync<CaptureOperationException>(
            () => engine.CaptureAsync(wpf.Identity, null, CancellationToken.None));
        Assert.Equal(ErrorCode.ERR_STALE_WINDOW, staleEx.ErrorCode);

        engine.SweepIdleSessions();
        Assert.Equal(0, engine.SessionPool.PoolCount);
        Assert.Equal(0, backend.ActiveSessionCount);

        var badPidIdentity = wpf.Identity with { Pid = wpf.Identity.Pid + 999999 };
        CaptureOperationException badPidEx = await Assert.ThrowsAsync<CaptureOperationException>(
            () => engine.CaptureAsync(badPidIdentity, null, CancellationToken.None));
        Assert.Equal(ErrorCode.ERR_STALE_WINDOW, badPidEx.ErrorCode);
    }

    [Fact]
    public async Task SimulatedBackend_FirstFrameTimeout_MapsToErrCaptureTimeout_WithoutFallback()
    {
        using var window = await OffscreenTestWindow.CreateAsync(title: "SimTimeout-Test");
        using var backend = new SimulatedWgcCaptureBackend
        {
            SimulateFirstFrameTimeout = true
        };
        using var engine = new WgcCaptureEngine(backend);

        CaptureOperationException ex = await Assert.ThrowsAsync<CaptureOperationException>(
            () => engine.CaptureAsync(window.Identity, null, CancellationToken.None));
        Assert.Equal(ErrorCode.ERR_CAPTURE_TIMEOUT, ex.ErrorCode);
    }

    [Fact]
    public async Task SimulatedBackend_DistinguishesDirtyRegionUnchanged_FromFreshFrame()
    {
        using var window = await OffscreenTestWindow.CreateAsync(title: "SimDirtyRegion-Test");
        using var backend = new SimulatedWgcCaptureBackend();
        using var engine = new WgcCaptureEngine(backend);

        CapturedBgraFrame first = await engine.CaptureBgraAsync(window.Identity);
        Assert.Equal(FrameFreshnessStatus.FreshFrame, first.Freshness);
        Assert.Equal(FrameTrust.Trusted, first.Trust);
        Assert.Equal(1, first.DirtyRegionCount);

        // 第二次无画面变化：DirtyRegion 未变 -> NoNewFrameDirtyUnchanged 且保持 Trusted（不误标 Frozen）
        CapturedBgraFrame unchanged = await engine.CaptureBgraAsync(window.Identity);
        Assert.Equal(FrameFreshnessStatus.NoNewFrameDirtyUnchanged, unchanged.Freshness);
        Assert.Equal(FrameTrust.Trusted, unchanged.Trust);
        Assert.Equal(0, unchanged.DirtyRegionCount);
        Assert.Equal(first.FrameHash, unchanged.FrameHash);

        // 画面发生更新：再次获得 FreshFrame 与全新 FrameHash
        backend.BumpContentRevision();
        CapturedBgraFrame updated = await engine.CaptureBgraAsync(window.Identity);
        Assert.Equal(FrameFreshnessStatus.FreshFrame, updated.Freshness);
        Assert.Equal(FrameTrust.Trusted, updated.Trust);
        Assert.Equal(1, updated.DirtyRegionCount);
        Assert.NotEqual(first.FrameHash, updated.FrameHash);
    }

    [Fact]
    public async Task SimulatedBackend_ChromiumClassAutoDetection_AndExplicitElectronWebView2_ForceUntrustedOccluded()
    {
        using var chromeWindow = await OffscreenTestWindow.CreateAsync(
            className: "Chrome_WidgetWin_1",
            title: "Sim-Chromium-AutoDetect");
        using var backend = new SimulatedWgcCaptureBackend();
        using var engine = new WgcCaptureEngine(backend);

        // 不传 knownFramework，验证真实窗口类名 Chrome_WidgetWin_1 自动判为 Chromium 并标 UntrustedOccluded
        CaptureFrameResult chromeRes = await engine.CaptureAsync(chromeWindow.Identity, null, CancellationToken.None);
        Assert.Equal(FrameTrust.UntrustedOccluded, chromeRes.Trust);

        CapturedBgraFrame electronRes = await engine.CaptureBgraAsync(
            chromeWindow.Identity,
            knownFramework: WindowFramework.Electron,
            isManagedBrowser: false);
        Assert.Equal(FrameTrust.UntrustedOccluded, electronRes.Trust);

        CapturedBgraFrame webView2Res = await engine.CaptureBgraAsync(
            chromeWindow.Identity,
            knownFramework: WindowFramework.WebView2,
            isManagedBrowser: false);
        Assert.Equal(FrameTrust.UntrustedOccluded, webView2Res.Trust);

        CapturedBgraFrame managedRes = await engine.CaptureBgraAsync(
            chromeWindow.Identity,
            knownFramework: WindowFramework.Chromium,
            isManagedBrowser: true);
        Assert.Equal(FrameTrust.Trusted, managedRes.Trust);
    }

    [Fact]
    public async Task SimulatedBackend_OffscreenFixtureWpf_RegionCropCoordinatesAndPngHashMatch()
    {
        nint fgBefore = TestWin32.GetForegroundWindow();

        await using var wpf = await OffscreenFixtureWpfSession.StartAsync(
            title: "M2-Sim-Wpf-Crop",
            state: "normal",
            bounds: "-2400,-2400,520,400");

        using var backend = new SimulatedWgcCaptureBackend();
        using var engine = new WgcCaptureEngine(backend);
        ICaptureEngine contractEngine = engine;

        CapturedBgraFrame fullBgra = await engine.CaptureBgraAsync(wpf.Identity);
        Assert.Equal(fullBgra.Width * fullBgra.Height * 4, fullBgra.BgraPixels.Length);
        Assert.Equal(BorderStatus.None, fullBgra.Border);
        Assert.Equal(FrameTrust.Trusted, fullBgra.Trust);

        ScreenRect ext = fullBgra.Geometry.ExtFrameBounds;
        var cropRegion = new ScreenRect(ext.Left + 48, ext.Top + 64, ext.Left + 268, ext.Top + 214);

        CaptureFrameResult croppedPng = await contractEngine.CaptureAsync(wpf.Identity, cropRegion, CancellationToken.None);
        CapturedBgraFrame croppedBgra = await engine.CaptureBgraAsync(wpf.Identity, cropRegion);

        Assert.Equal(new PixelSize(220, 150), croppedPng.Geometry.ContentSize);
        Assert.Equal(new FramePx(48, 64), croppedPng.Geometry.CropOrigin);
        Assert.Equal(croppedBgra.FrameHash, croppedPng.FrameHash);

        (int pngW, int pngH, byte[] decodedPixels) = await PngTestDecoder.DecodeBase64PngAsync(croppedPng.ImageBase64Png!);
        Assert.Equal(220, pngW);
        Assert.Equal(150, pngH);
        Assert.Equal(croppedBgra.BgraPixels, decodedPixels);

        ScreenPx topLeft = CoordinateConverter.FrameToScreen(new FramePx(0, 0), croppedPng.Geometry);
        ScreenPx bottomRight = CoordinateConverter.FrameToScreen(new FramePx(220, 150), croppedPng.Geometry);
        Assert.Equal(new ScreenPx(cropRegion.Left, cropRegion.Top), topLeft);
        Assert.Equal(new ScreenPx(cropRegion.Right, cropRegion.Bottom), bottomRight);
        Assert.Equal(new FramePx(0, 0), CoordinateConverter.ScreenToFrame(topLeft, croppedPng.Geometry));

        int fullStride = fullBgra.Width * 4;
        int cropStride = 220 * 4;
        for (int row = 0; row < 150; row++)
        {
            ReadOnlySpan<byte> expectedRow = fullBgra.BgraPixels.AsSpan(((64 + row) * fullStride) + (48 * 4), cropStride);
            ReadOnlySpan<byte> actualRow = croppedBgra.BgraPixels.AsSpan(row * cropStride, cropStride);
            Assert.True(expectedRow.SequenceEqual(actualRow), $"裁剪图像第 {row} 行像素不一致");
        }

        var disjointRegion = new ScreenRect(ext.Right + 100, ext.Bottom + 100, ext.Right + 200, ext.Bottom + 200);
        CaptureOperationException badRegionEx = await Assert.ThrowsAsync<CaptureOperationException>(
            () => contractEngine.CaptureAsync(wpf.Identity, disjointRegion, CancellationToken.None));
        Assert.Equal(ErrorCode.ERR_INVALID_ARGUMENT, badRegionEx.ErrorCode);

        Assert.Equal(fgBefore, TestWin32.GetForegroundWindow());
    }

    [Fact]
    public async Task SimulatedBackend_PerformanceBaselineAnd100ConsecutiveCaptures_ZeroHandleAndMemoryLeak()
    {
        await using var wpf = await OffscreenFixtureWpfSession.StartAsync(
            title: "M2-Sim-Wpf-Perf",
            state: "normal",
            bounds: "-2400,-2400,520,400");

        // 1. 冷首帧 P95 基线
        var coldSamples = new List<double>(12);
        for (int i = 0; i < 12; i++)
        {
            using var coldBackend = new SimulatedWgcCaptureBackend();
            using var coldEngine = new WgcCaptureEngine(coldBackend);
            var sw = Stopwatch.StartNew();
            CapturedBgraFrame first = await coldEngine.CaptureBgraAsync(wpf.Identity);
            sw.Stop();
            Assert.True(first.Width > 0 && first.Height > 0);
            coldSamples.Add(sw.Elapsed.TotalMilliseconds);
        }

        double coldP50 = PngTestDecoder.Percentile(coldSamples, 0.50);
        double coldP95 = PngTestDecoder.Percentile(coldSamples, 0.95);
        _output.WriteLine($"Simulated Cold First Frame (12 runs): P50={coldP50:F2}ms, P95={coldP95:F2}ms");
        Assert.True(coldP95 < 300.0, $"冷首帧 P95 超标: {coldP95:F2}ms");

        // 2. 连续 100 次 BGRA + 20 次 PNG 编解码零泄漏检查
        using var backend = new SimulatedWgcCaptureBackend();
        using var engine = new WgcCaptureEngine(backend);
        for (int i = 0; i < 5; i++)
        {
            _ = await engine.CaptureAsync(wpf.Identity, null, CancellationToken.None);
        }

        ForceGcStabilize();
        Process proc = Process.GetCurrentProcess();
        proc.Refresh();
        int baselineHandles = proc.HandleCount;
        long baselinePrivate = proc.PrivateMemorySize64;
        uint baselineGdi = TestWin32.GetGuiResources(proc.Handle, TestWin32.GrGdiObjects);
        uint baselineUser = TestWin32.GetGuiResources(proc.Handle, TestWin32.GrUserObjects);

        var warmBgraSamples = new List<double>(100);
        for (int i = 0; i < 100; i++)
        {
            var sw = Stopwatch.StartNew();
            CapturedBgraFrame f = await engine.CaptureBgraAsync(wpf.Identity);
            sw.Stop();
            warmBgraSamples.Add(sw.Elapsed.TotalMilliseconds);
            Assert.NotEmpty(f.BgraPixels);
        }

        var warmPngSamples = new List<double>(20);
        for (int i = 0; i < 20; i++)
        {
            var sw = Stopwatch.StartNew();
            CaptureFrameResult png = await engine.CaptureAsync(wpf.Identity, null, CancellationToken.None);
            sw.Stop();
            warmPngSamples.Add(sw.Elapsed.TotalMilliseconds);
            Assert.False(string.IsNullOrEmpty(png.ImageBase64Png));
        }

        double bgraP50 = PngTestDecoder.Percentile(warmBgraSamples, 0.50);
        double pngP50 = PngTestDecoder.Percentile(warmPngSamples, 0.50);
        _output.WriteLine($"Warm 100 BGRA P50={bgraP50:F2}ms; 20 PNG P50={pngP50:F2}ms");
        Assert.True(bgraP50 < 40.0, $"BGRA 抓帧 P50 超标: {bgraP50:F2}ms");
        Assert.True(pngP50 < 40.0, $"PNG 抓帧 P50 超标: {pngP50:F2}ms");

        engine.Dispose();
        ForceGcStabilize();

        proc.Refresh();
        int afterHandles = proc.HandleCount;
        long afterPrivate = proc.PrivateMemorySize64;
        uint afterGdi = TestWin32.GetGuiResources(proc.Handle, TestWin32.GrGdiObjects);
        uint afterUser = TestWin32.GetGuiResources(proc.Handle, TestWin32.GrUserObjects);

        Assert.Equal(0, backend.ActiveSessionCount);
        Assert.Equal(0, engine.SessionPool.PoolCount);

        int handleDelta = afterHandles - baselineHandles;
        long privateDelta = afterPrivate - baselinePrivate;
        long privateLimit = Math.Max(12L * 1024 * 1024, (long)(baselinePrivate * 0.10));

        _output.WriteLine(
            $"Sim Leak Check: Handles {baselineHandles}->{afterHandles} (delta={handleDelta}), " +
            $"GDI {baselineGdi}->{afterGdi}, USER {baselineUser}->{afterUser}, " +
            $"PrivateDelta={privateDelta / 1024.0:F1}KB");

        Assert.True(handleDelta <= 10, $"句柄泄漏: delta={handleDelta}");
        Assert.True((int)afterGdi - (int)baselineGdi <= 2, $"GDI 对象泄漏: {baselineGdi}->{afterGdi}");
        Assert.True((int)afterUser - (int)baselineUser <= 2, $"USER 对象泄漏: {baselineUser}->{afterUser}");
        Assert.True(privateDelta <= privateLimit, $"私有内存超限: delta={privateDelta}, limit={privateLimit}");
    }

    [Fact]
    public async Task SimulatedBackend_HiddenWindow_And_EqualSizeMoveDuringReadback_ProperlyRejected()
    {
        using var window = await OffscreenTestWindow.CreateAsync(
            title: "SimHiddenAndMove",
            x: -2400,
            y: -2400,
            width: 320,
            height: 240);

        Func<Task>? hook = null;
        using var backend = new SimulatedWgcCaptureBackend
        {
            OnBeforeReturnAsync = () => hook is not null ? hook() : Task.CompletedTask
        };
        using var engine = new WgcCaptureEngine(backend);

        // 1. 建立热会话首帧
        CapturedBgraFrame frame1 = await engine.CaptureBgraAsync(window.Identity);
        Assert.Equal(FrameTrust.Trusted, frame1.Trust);
        Assert.Equal(1, frame1.Geometry.GeometryVersion);

        // 2. 隐藏窗口后即使存在热会话也绝不复用旧帧，必须返回 ERR_UNSUPPORTED_BACKGROUND
        Assert.True(await window.SetVisibleAsync(false));
        await Task.Delay(30);
        CaptureOperationException hiddenEx = await Assert.ThrowsAsync<CaptureOperationException>(
            () => engine.CaptureBgraAsync(window.Identity));
        Assert.Equal(ErrorCode.ERR_UNSUPPORTED_BACKGROUND, hiddenEx.ErrorCode);

        // 恢复可见后再次正常采集
        Assert.True(await window.SetVisibleAsync(true));
        await Task.Delay(30);
        CapturedBgraFrame frame2 = await engine.CaptureBgraAsync(window.Identity);
        Assert.Equal(FrameTrust.Trusted, frame2.Trust);

        // 3. 抓帧读回期间发生等尺寸平移 -> 必须递增 GeometryVersion 并抛出 ERR_FRAME_STALE
        bool movedOnce = false;
        hook = async () =>
        {
            if (!movedOnce)
            {
                movedOnce = true;
                await window.MoveAndResizeAsync(-2340, -2360, 320, 240);
                await Task.Delay(20);
            }
        };

        CaptureOperationException staleMoveEx = await Assert.ThrowsAsync<CaptureOperationException>(
            () => engine.CaptureBgraAsync(window.Identity));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, staleMoveEx.ErrorCode);
        hook = null;

        CapturedBgraFrame frame3 = await engine.CaptureBgraAsync(window.Identity);
        Assert.True(frame3.Geometry.GeometryVersion > frame2.Geometry.GeometryVersion);
        CaptureOperationException oldFrameStale = Assert.Throws<CaptureOperationException>(
            () => engine.EnsureFrameFresh(frame2.Geometry, window.Identity));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, oldFrameStale.ErrorCode);
        Assert.Equal(-2340, frame3.Geometry.ExtFrameBounds.Left);
        Assert.Equal(-2360, frame3.Geometry.ExtFrameBounds.Top);
    }

    private static void ForceGcStabilize()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private sealed class SimulatedWgcCaptureBackend : IWgcCaptureBackend
    {
        private readonly ConcurrentDictionary<nint, SimulatedWgcSession> _sessions = new();
        private int _activeSessionCount;
        private int _createdSessionCount;
        private int _disposedSessionCount;
        private int _deviceResetCount;
        private int _contentRevision = 1;

        public bool SimulateFirstFrameTimeout { get; init; }

        public Func<Task>? OnBeforeReturnAsync { get; init; }

        public int ActiveSessionCount => Volatile.Read(ref _activeSessionCount);

        public int CreatedSessionCount => Volatile.Read(ref _createdSessionCount);

        public int DisposedSessionCount => Volatile.Read(ref _disposedSessionCount);

        public int DeviceResetCount => Volatile.Read(ref _deviceResetCount);

        public int ContentRevision => Volatile.Read(ref _contentRevision);

        public void BumpContentRevision() => Interlocked.Increment(ref _contentRevision);

        public bool IsDeviceHealthy() => true;

        public void ResetDeviceIfUnused(Func<bool> isPoolEmpty)
        {
            if (isPoolEmpty())
            {
                Interlocked.Increment(ref _deviceResetCount);
            }
        }

        public void ForceResetDevice() => Interlocked.Increment(ref _deviceResetCount);

        public IWgcCaptureSession CreateSession(
            WindowIdentity target,
            CaptureOptions options,
            CaptureDiagnosticsTracker tracker,
            TimeProvider timeProvider,
            StalenessDetector stalenessDetector)
        {
            Interlocked.Increment(ref _createdSessionCount);
            Interlocked.Increment(ref _activeSessionCount);
            var session = new SimulatedWgcSession(this, target, tracker, timeProvider, stalenessDetector);
            _sessions[(nint)target.Hwnd] = session;
            return session;
        }

        internal void NotifySessionDisposed(long hwnd)
        {
            _sessions.TryRemove((nint)hwnd, out _);
            Interlocked.Decrement(ref _activeSessionCount);
            Interlocked.Increment(ref _disposedSessionCount);
        }

        public void Dispose()
        {
            foreach (SimulatedWgcSession s in _sessions.Values)
            {
                s.Dispose();
            }

            _sessions.Clear();
        }
    }

    private sealed class SimulatedWgcSession : IWgcCaptureSession
    {
        private readonly SimulatedWgcCaptureBackend _backend;
        private readonly CaptureDiagnosticsTracker _tracker;
        private readonly TimeProvider _timeProvider;
        private readonly StalenessDetector _stalenessDetector;
        private PixelSize _lastSize;
        private int _lastRevision;
        private long _lastFrameTicks;
        private bool _hasFrame;
        private int _disposed;

        public SimulatedWgcSession(
            SimulatedWgcCaptureBackend backend,
            WindowIdentity identity,
            CaptureDiagnosticsTracker tracker,
            TimeProvider timeProvider,
            StalenessDetector stalenessDetector)
        {
            _backend = backend;
            Identity = identity;
            _tracker = tracker;
            _timeProvider = timeProvider;
            _stalenessDetector = stalenessDetector;
        }

        public long Hwnd => Identity.Hwnd;

        public WindowIdentity Identity { get; }

        public bool IsClosedOrDisposed => Volatile.Read(ref _disposed) != 0;

        public async Task<FrameReadbackData> CaptureFrameAsync(
            ScreenRect extBounds,
            ScreenRect? cropRegion,
            CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ct.ThrowIfCancellationRequested();

            if (_backend.OnBeforeReturnAsync is not null)
            {
                await _backend.OnBeforeReturnAsync().ConfigureAwait(false);
            }

            _stalenessDetector.ValidateBeforeCapture(Identity);

            FramePoolOwner.CropBounds crop = FramePoolOwner.ComputeCropBounds(
                extBounds,
                extBounds.Width,
                extBounds.Height,
                cropRegion);

            if (_backend.SimulateFirstFrameTimeout && !_hasFrame)
            {
                throw _stalenessDetector.MapFailureException(
                    Identity,
                    timedOut: true,
                    $"窗口 0x{Hwnd:X} 模拟首帧超时。");
            }

            int fullW = extBounds.Width;
            int fullH = extBounds.Height;
            int currentRevision = _backend.ContentRevision;
            bool sizeChanged = _hasFrame && (_lastSize.Width != fullW || _lastSize.Height != fullH);
            if (sizeChanged)
            {
                Interlocked.Increment(ref _tracker.FramePoolRecreateCount);
            }

            bool newFrameArrived = !_hasFrame || sizeChanged || currentRevision != _lastRevision;
            TimeSpan sinceLast = _hasFrame ? _timeProvider.GetElapsedTime(_lastFrameTicks) : TimeSpan.Zero;

            byte[] cropped = RenderCroppedPattern(fullW, fullH, crop.SourceX, crop.SourceY, crop.Width, crop.Height, currentRevision);

            _hasFrame = true;
            _lastSize = new PixelSize(fullW, fullH);
            _lastRevision = currentRevision;
            _lastFrameTicks = _timeProvider.GetTimestamp();
            Interlocked.Increment(ref _tracker.FramesConsumedAndDisposed);

            return new FrameReadbackData(
                BgraPixels: cropped,
                Width: crop.Width,
                Height: crop.Height,
                FullFrameSize: _lastSize,
                CropOrigin: crop.CropOrigin,
                Scale: crop.Scale,
                Border: BorderStatus.None,
                HasEverReceivedFrame: true,
                NewFrameArrived: newFrameArrived,
                DirtyRegionsSupported: true,
                DirtyRegionsCount: newFrameArrived ? 1 : 0,
                HasNonEmptyDirtyRegion: newFrameArrived,
                TimeSinceLastFrame: sinceLast);
        }

        private static byte[] RenderCroppedPattern(
            int fullW,
            int fullH,
            int srcX,
            int srcY,
            int copyW,
            int copyH,
            int revision)
        {
            byte[] pixels = new byte[copyW * copyH * 4];
            byte revSalt = (byte)((revision * 37) & 0xFF);
            for (int y = 0; y < copyH; y++)
            {
                int absY = srcY + y;
                for (int x = 0; x < copyW; x++)
                {
                    int absX = srcX + x;
                    int idx = ((y * copyW) + x) * 4;
                    pixels[idx + 0] = (byte)((absX * 3 + revSalt) & 0xFF);
                    pixels[idx + 1] = (byte)((absY * 5 + revSalt) & 0xFF);
                    pixels[idx + 2] = (byte)(((absX + absY + fullW + fullH) ^ revSalt) & 0xFF);
                    pixels[idx + 3] = 255;
                }
            }

            return pixels;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _backend.NotifySessionDisposed(Hwnd);
            }
        }
    }
}
