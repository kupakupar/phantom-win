using PhantomWin.Capture;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using Xunit;

namespace PhantomWin.Tests.Capture;

[Collection("CaptureSequential")]
public sealed class WgcSessionPoolAndLifecycleTests
{
    [Fact]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task SessionPool_MaxCapacity4_EvictsLruSessionAndReleasesResources()
    {
        var fgBefore = TestWin32.GetForegroundWindow();

        using var w1 = await OffscreenTestWindow.CreateAsync(title: "Pool-W1", x: -2400, y: -2400, width: 320, height: 240);
        using var w2 = await OffscreenTestWindow.CreateAsync(title: "Pool-W2", x: -2400, y: -2100, width: 320, height: 240);
        using var w3 = await OffscreenTestWindow.CreateAsync(title: "Pool-W3", x: -2400, y: -1800, width: 320, height: 240);
        using var w4 = await OffscreenTestWindow.CreateAsync(title: "Pool-W4", x: -2400, y: -1500, width: 320, height: 240);
        using var w5 = await OffscreenTestWindow.CreateAsync(title: "Pool-W5", x: -2400, y: -1200, width: 320, height: 240);

        using var engine = new WgcCaptureEngine(new CaptureOptions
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

        // 重新访问 w1，使 w2 成为最久未使用（LRU）会话
        _ = await engine.CaptureBgraAsync(w1.Identity);

        // 插入第 5 个窗口，应淘汰 w2，并保持池上限为 4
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
        Assert.Equal(4, diag.ActiveCaptureItems);
        Assert.Equal(4, diag.ActiveFramePools);
        Assert.Equal(4, diag.ActiveWgcCaptureSessions);
        Assert.Equal(1, diag.DisposedCaptureItems);
        Assert.Equal(1, diag.DisposedFramePools);
        Assert.Equal(1, diag.DisposedWgcCaptureSessions);

        engine.Dispose();
        CapturePoolDiagnostics afterDispose = engine.GetDiagnostics();
        Assert.Equal(0, afterDispose.ActiveSessions);
        Assert.Equal(0, afterDispose.ActiveD3dDevices);
        Assert.Equal(0, afterDispose.ActiveWinrtDevices);
        Assert.Equal(0, afterDispose.ActiveCaptureItems);
        Assert.Equal(0, afterDispose.ActiveFramePools);
        Assert.Equal(0, afterDispose.ActiveWgcCaptureSessions);
        Assert.Equal(0, afterDispose.ActiveGpuTextures);

        Assert.Equal(fgBefore, TestWin32.GetForegroundWindow());
    }

    [Fact]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task SessionPool_Idle30Seconds_AutoReclaimsSessionsAndDevices()
    {
        var manualTime = new ManualTimeProvider();
        using var window = await OffscreenTestWindow.CreateAsync(title: "Idle-30s-Test");

        using var engine = new WgcCaptureEngine(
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
        Assert.Equal(1, engine.GetDiagnostics().ActiveD3dDevices);

        // 前进 29 秒（未到 30 秒阈值），会话必须继续保留
        manualTime.Advance(TimeSpan.FromSeconds(29));
        Assert.Equal(1, engine.SessionPool.PoolCount);
        Assert.Equal(1, engine.GetDiagnostics().ActiveD3dDevices);

        // 再前进 2 秒（累计 31 秒 >= 30 秒），后台扫描定时器触发回收全部会话与设备
        manualTime.Advance(TimeSpan.FromSeconds(2));

        CapturePoolDiagnostics afterIdle = engine.GetDiagnostics();
        Assert.Equal(0, engine.SessionPool.PoolCount);
        Assert.Equal(0, afterIdle.ActiveSessions);
        Assert.Equal(1, afterIdle.IdleReclaimedSessions);
        Assert.Equal(0, afterIdle.ActiveD3dDevices);
        Assert.Equal(0, afterIdle.ActiveWinrtDevices);
        Assert.Equal(0, afterIdle.ActiveCaptureItems);
        Assert.Equal(0, afterIdle.ActiveFramePools);
        Assert.Equal(0, afterIdle.ActiveWgcCaptureSessions);
        Assert.Equal(0, afterIdle.ActiveGpuTextures);
    }

    [Fact]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task SessionPool_RealTimerSweep_ReclaimsExpiredIdleSessionAutomatically()
    {
        using var window = await OffscreenTestWindow.CreateAsync(title: "Idle-RealTimer-Test");
        using var engine = new WgcCaptureEngine(new CaptureOptions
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
        Assert.Equal(0, diag.ActiveD3dDevices);
        Assert.Equal(0, diag.ActiveGpuTextures);
    }

    [Fact]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task CaptureAsync_WindowDisplayAffinityProtected_ReturnsErrCaptureProtected()
    {
        using var window = await OffscreenTestWindow.CreateAsync(title: "Protected-Test");
        using var engine = new WgcCaptureEngine();

        // 基线：未开启保护时正常抓帧
        CaptureFrameResult ok = await engine.CaptureAsync(window.Identity, null, CancellationToken.None);
        Assert.False(string.IsNullOrEmpty(ok.ImageBase64Png));

        // 设置 WDA_EXCLUDEFROMCAPTURE (0x11)
        bool setExcludeOk = await window.SetDisplayAffinityAsync(OffscreenTestWindow.WdaExcludeFromCapture);
        Assert.True(setExcludeOk);

        CaptureOperationException exExclude = await Assert.ThrowsAsync<CaptureOperationException>(
            () => engine.CaptureAsync(window.Identity, null, CancellationToken.None));
        Assert.Equal(ErrorCode.ERR_CAPTURE_PROTECTED, exExclude.ErrorCode);

        // 设置 WDA_MONITOR (0x01)
        bool setMonitorOk = await window.SetDisplayAffinityAsync(OffscreenTestWindow.WdaMonitor);
        Assert.True(setMonitorOk);

        CaptureOperationException exMonitor = await Assert.ThrowsAsync<CaptureOperationException>(
            () => engine.CaptureAsync(window.Identity, null, CancellationToken.None));
        Assert.Equal(ErrorCode.ERR_CAPTURE_PROTECTED, exMonitor.ErrorCode);

        // 解除保护后恢复可抓取
        Assert.True(await window.SetDisplayAffinityAsync(OffscreenTestWindow.WdaNone));
        CaptureFrameResult recovered = await engine.CaptureAsync(window.Identity, null, CancellationToken.None);
        Assert.Equal(320, recovered.Geometry.ContentSize.Width);
    }

    [Fact]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task CaptureAsync_MoveAndResize_IncrementsGeometryVersion_RecreatesFramePool_AndMarksOldFrameStale()
    {
        using var window = await OffscreenTestWindow.CreateAsync(
            title: "MoveResize-Test",
            x: -2400,
            y: -2400,
            width: 320,
            height: 240);
        using var engine = new WgcCaptureEngine();

        CapturedBgraFrame frame1 = await engine.CaptureBgraAsync(window.Identity);
        Assert.Equal(1, frame1.Geometry.GeometryVersion);
        Assert.Equal(320, frame1.Width);
        Assert.Equal(240, frame1.Height);
        engine.EnsureFrameFresh(frame1.Geometry, window.Identity);

        // 移动窗口位置 -> 旧帧应立即失效 (ERR_FRAME_STALE)，新捕获版本号严格递增
        Assert.True(await window.MoveAndResizeAsync(-2520, -2460, 320, 240));
        await Task.Delay(50);

        CaptureOperationException staleAfterMove = Assert.Throws<CaptureOperationException>(
            () => engine.EnsureFrameFresh(frame1.Geometry, window.Identity));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, staleAfterMove.ErrorCode);

        CapturedBgraFrame frame2 = await engine.CaptureBgraAsync(window.Identity);
        Assert.True(frame2.Geometry.GeometryVersion > frame1.Geometry.GeometryVersion,
            $"期望移动后 GeometryVersion 递增: before={frame1.Geometry.GeometryVersion}, after={frame2.Geometry.GeometryVersion}");
        Assert.Equal(-2520, frame2.Geometry.ExtFrameBounds.Left);
        Assert.Equal(-2460, frame2.Geometry.ExtFrameBounds.Top);

        // 缩放窗口尺寸 -> 触发 ContentSize 变化重建帧池，版本号继续严格递增
        Assert.True(await window.MoveAndResizeAsync(-2520, -2460, 480, 320));
        await Task.Delay(80);

        CapturedBgraFrame frame3 = await engine.CaptureBgraAsync(window.Identity);
        Assert.True(frame3.Geometry.GeometryVersion > frame2.Geometry.GeometryVersion,
            $"期望缩放后 GeometryVersion 递增: before={frame2.Geometry.GeometryVersion}, after={frame3.Geometry.GeometryVersion}");
        Assert.Equal(480, frame3.Width);
        Assert.Equal(320, frame3.Height);
        Assert.Equal(new PixelSize(480, 320), frame3.Geometry.ContentSize);
        Assert.True(engine.GetDiagnostics().FramePoolRecreateCount >= 1, "缩放后应触发 FramePool.Recreate 重建帧池");

        CaptureOperationException staleAfterResize = Assert.Throws<CaptureOperationException>(
            () => engine.EnsureFrameFresh(frame2.Geometry, window.Identity));
        Assert.Equal(ErrorCode.ERR_FRAME_STALE, staleAfterResize.ErrorCode);
    }

    [Fact]
    [Trait("Category", "RequiresDefaultDesktop")]
    public async Task CaptureAsync_ChromiumClassAutoDetection_AndExplicitElectronWebView2_ForceUntrustedOccluded()
    {
        using var chromeWindow = await OffscreenTestWindow.CreateAsync(
            className: "Chrome_WidgetWin_1",
            title: "Unmanaged-Chromium-Surface");
        using var engine = new WgcCaptureEngine();

        // 通过真实窗口类名自动识别为 WindowFramework.Chromium，必须强制标记 UntrustedOccluded
        CaptureFrameResult chromeResult = await engine.CaptureAsync(chromeWindow.Identity, null, CancellationToken.None);
        Assert.Equal(FrameTrust.UntrustedOccluded, chromeResult.Trust);

        // 显式指定非托管 Electron 与 WebView2 同样强制标记 UntrustedOccluded
        CapturedBgraFrame electronFrame = await engine.CaptureBgraAsync(
            chromeWindow.Identity,
            knownFramework: WindowFramework.Electron,
            isManagedBrowser: false);
        Assert.Equal(FrameTrust.UntrustedOccluded, electronFrame.Trust);

        CapturedBgraFrame webView2Frame = await engine.CaptureBgraAsync(
            chromeWindow.Identity,
            knownFramework: WindowFramework.WebView2,
            isManagedBrowser: false);
        Assert.Equal(FrameTrust.UntrustedOccluded, webView2Frame.Trust);

        // 托管实例则允许为 Trusted
        CapturedBgraFrame managedFrame = await engine.CaptureBgraAsync(
            chromeWindow.Identity,
            knownFramework: WindowFramework.Chromium,
            isManagedBrowser: true);
        Assert.Equal(FrameTrust.Trusted, managedFrame.Trust);
    }
}
