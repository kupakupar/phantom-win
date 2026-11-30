using System.Diagnostics;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using PhantomWin.Guard;
using PhantomWin.Host.Audit;
using PhantomWin.Host.Ledger;
using PhantomWin.Host.Registry;
using PhantomWin.Host.Supervision;
using PhantomWin.Host.Tools;
using PhantomWin.Policy;
using PhantomWin.Worker;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed class M3HostAndFrameCacheTests : IDisposable
{
    private readonly string _tempDir;

    public M3HostAndFrameCacheTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"phantomwin-m3-unit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public void ObservedFrameCache_Enforces64Fifo_30sTtl_AndEpochGenerationInvalidation()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var cache = new ObservedFrameCache(clock, ObservedFrameCache.DefaultTtl);
        var wref = new WindowRef("w_1");

        // 1. 同窗口上限 64 帧（同一几何版本内），超出按 FIFO 淘汰最早帧
        for (int i = 0; i < 65; i++)
        {
            var geo = CreateTestGeometry(wref, $"f-{i}", version: 1);
            cache.Store(wref, windowGeneration: 1, workerEpoch: 1, geo, FrameTrust.Trusted, $"hash-{i}");
        }

        Assert.False(cache.TryGet(wref, "f-0", currentGeneration: 1, expectedWorkerEpoch: 1, out _, out FrameCacheMissReason miss0));
        Assert.Equal(FrameCacheMissReason.NotFound, miss0);

        Assert.True(cache.TryGet(wref, "f-1", currentGeneration: 1, expectedWorkerEpoch: 1, out CachedObservedFrame? frame1, out _));
        Assert.NotNull(frame1);
        Assert.True(cache.TryGet(wref, "f-64", currentGeneration: 1, expectedWorkerEpoch: 1, out _, out _));

        // 2. 超过 30 秒 TTL 后应过期淘汰
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.False(cache.TryGet(wref, "f-64", currentGeneration: 1, expectedWorkerEpoch: 1, out _, out FrameCacheMissReason missExpired));
        Assert.Equal(FrameCacheMissReason.Expired, missExpired);

        // 3. Generation 变更应导致旧代帧失效
        var gen1Geo = CreateTestGeometry(wref, "f-gen1", version: 10);
        cache.Store(wref, windowGeneration: 1, workerEpoch: 1, gen1Geo, FrameTrust.Trusted, "hash-gen1");
        Assert.False(cache.TryGet(wref, "f-gen1", currentGeneration: 2, expectedWorkerEpoch: 1, out _, out FrameCacheMissReason missGen));
        Assert.Equal(FrameCacheMissReason.GenerationMismatch, missGen);

        // 4. WorkerEpoch 变更及 InvalidateOlderEpochs 淘汰旧代帧
        var ep1Geo = CreateTestGeometry(wref, "f-ep1", version: 11);
        cache.Store(wref, windowGeneration: 2, workerEpoch: 1, ep1Geo, FrameTrust.Trusted, "hash-ep1");
        Assert.False(cache.TryGet(wref, "f-ep1", currentGeneration: 2, expectedWorkerEpoch: 2, out _, out FrameCacheMissReason missEpoch));
        Assert.Equal(FrameCacheMissReason.EpochMismatch, missEpoch);

        cache.Store(wref, windowGeneration: 2, workerEpoch: 2, CreateTestGeometry(wref, "f-ep2", 12), FrameTrust.Trusted, "hash-ep2");
        cache.Store(new WindowRef("w_2"), windowGeneration: 1, workerEpoch: 1, CreateTestGeometry(new WindowRef("w_2"), "f-other", 1), FrameTrust.Trusted, "hash-o");
        cache.InvalidateOlderEpochs(2);
        Assert.False(cache.TryGet(new WindowRef("w_2"), "f-other", currentGeneration: 1, expectedWorkerEpoch: 1, out _, out _));
        Assert.True(cache.TryGet(wref, "f-ep2", currentGeneration: 2, expectedWorkerEpoch: 2, out _, out _));

        cache.Invalidate(wref);
        Assert.False(cache.TryGet(wref, "f-ep2", currentGeneration: 2, expectedWorkerEpoch: 2, out _, out FrameCacheMissReason missAfterInv));
        Assert.Equal(FrameCacheMissReason.NotFound, missAfterInv);

        // 5. P1-07 & P2-01: WorkerEpoch <= 0 拒收、单调 GeometryVersion 淘汰旧版本与 TTL 过期后 FIFO 清理一致性
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            cache.Store(wref, windowGeneration: 2, workerEpoch: 0, CreateTestGeometry(wref, "f-zero-ep", 13), FrameTrust.Trusted, "hz"));

        cache.Store(wref, windowGeneration: 2, workerEpoch: 2, CreateTestGeometry(wref, "f-geo-10", 10), FrameTrust.Trusted, "hg10");
        cache.RecordObservedGeometryVersion(wref, windowGeneration: 2, workerEpoch: 2, geometryVersion: 20);
        Assert.False(cache.TryGet(wref, "f-geo-10", currentGeneration: 2, expectedWorkerEpoch: 2, out _, out FrameCacheMissReason missStaleGeo));
        Assert.True(missStaleGeo is FrameCacheMissReason.NotFound or FrameCacheMissReason.GeometryVersionStale);

        // 过期前存入 40 帧，推进时钟使其过期，再连续存入 64 帧，验证全部 64 个新帧均保留（FIFO 队列无僵尸节点）
        var cleanRef = new WindowRef("w_fifo_clean");
        for (int i = 0; i < 40; i++)
        {
            cache.Store(cleanRef, windowGeneration: 1, workerEpoch: 1, CreateTestGeometry(cleanRef, $"old-{i}", i + 1), FrameTrust.Trusted, $"ho-{i}");
        }

        clock.Advance(TimeSpan.FromSeconds(35));
        for (int i = 0; i < ObservedFrameCache.MaxFramesPerWindow; i++)
        {
            cache.Store(cleanRef, windowGeneration: 1, workerEpoch: 1, CreateTestGeometry(cleanRef, $"new-{i}", version: 100), FrameTrust.Trusted, $"hn-{i}");
        }

        for (int i = 0; i < ObservedFrameCache.MaxFramesPerWindow; i++)
        {
            Assert.True(cache.TryGet(cleanRef, $"new-{i}", currentGeneration: 1, expectedWorkerEpoch: 1, out _, out FrameCacheMissReason m), $"第 {i} 个新帧不应被幽灵 FIFO 提前淘汰: {m}");
        }

        Assert.False(cache.TryGet(cleanRef, "new-0", currentGeneration: 1, expectedWorkerEpoch: 0, out _, out FrameCacheMissReason zeroEpochMiss));
        Assert.Equal(FrameCacheMissReason.EpochMismatch, zeroEpochMiss);
    }

    [Fact]
    public void ManagedBrowserRegistry_EnforcesPidAndStartTimeMatching_PreventingPidReuse()
    {
        var liveStartTicks = new Dictionary<int, long>
        {
            [4001] = 100_000_001L,
            [4002] = 200_000_002L
        };

        var registry = new ManagedBrowserRegistry(pid => liveStartTicks.TryGetValue(pid, out long t) ? t : 0);
        registry.Register(new ManagedBrowserRecord(
            SessionId: "mb_1",
            BrowserPid: 4001,
            BrowserProcessStartTimeUtcTicks: 100_000_001L,
            ExecutablePath: @"C:\Browser\msedge.exe",
            ProfileDirectory: @"C:\Temp\p1",
            TransportMode: "Pipe",
            LoopbackPort: null,
            AllowedOrigins: ["http://127.0.0.1:8080"],
            AllowedHostPatterns: [],
            InitialUrl: "http://127.0.0.1:8080",
            LaunchedAtUtc: DateTimeOffset.UtcNow));

        Assert.True(registry.IsManagedBrowserProcess(0x1234, 4001));
        Assert.False(registry.IsManagedBrowserProcess(0x5678, 4002));
        Assert.Equal(1, registry.ActiveCount);

        var matchingId = new WindowIdentity(SessionId: 1, DesktopName: "Default", Pid: 4001, ProcessStartTimeUtcTicks: 100_000_001L, Hwnd: 0x1234, Generation: 1, HostEpoch: 1);
        Assert.True(registry.TryResolveSessionForWindow(matchingId, out ManagedBrowserRecord? resolved));
        Assert.Equal("mb_1", resolved?.SessionId);

        // 模拟 PID 4001 被操作系统复用为其它进程（启动时间发生变化）
        liveStartTicks[4001] = 999_999_999L;
        Assert.False(registry.IsManagedBrowserProcess(0x1234, 4001));
        Assert.Equal(0, registry.ActiveCount);
        Assert.False(registry.TryResolveSessionForWindow(matchingId, out _));

        // P1-09: 启动时间为 0 的记录与窗口身份严禁通过 PID 回退校验
        Assert.Throws<ArgumentOutOfRangeException>(() => registry.Register(new ManagedBrowserRecord(
            SessionId: "mb_zero_ticks",
            BrowserPid: 4002,
            BrowserProcessStartTimeUtcTicks: 0L,
            ExecutablePath: @"C:\Browser\msedge.exe",
            ProfileDirectory: @"C:\Temp\p2",
            TransportMode: "Pipe",
            LoopbackPort: null,
            AllowedOrigins: ["http://127.0.0.1:8080"],
            AllowedHostPatterns: [],
            InitialUrl: "http://127.0.0.1:8080",
            LaunchedAtUtc: DateTimeOffset.UtcNow)));

        registry.Register(new ManagedBrowserRecord(
            SessionId: "mb_bound_hwnd",
            BrowserPid: 4002,
            BrowserProcessStartTimeUtcTicks: 200_000_002L,
            ExecutablePath: @"C:\Browser\msedge.exe",
            ProfileDirectory: @"C:\Temp\p3",
            TransportMode: "Pipe",
            LoopbackPort: null,
            AllowedOrigins: ["http://127.0.0.1:8080"],
            AllowedHostPatterns: [],
            InitialUrl: "http://127.0.0.1:8080",
            LaunchedAtUtc: DateTimeOffset.UtcNow,
            AssociatedWindowRef: new WindowRef("w_bound"),
            AssociatedHwnd: 0x5678));

        Assert.True(registry.IsManagedBrowserProcess(0x5678, 4002));
        Assert.False(registry.IsManagedBrowserProcess(0x9999, 4002));

        var zeroTickId = new WindowIdentity(SessionId: 1, DesktopName: "Default", Pid: 4002, ProcessStartTimeUtcTicks: 0L, Hwnd: 0x5678, Generation: 1, HostEpoch: 1);
        Assert.False(registry.TryResolveSessionForWindow(zeroTickId, out _));
    }

    [Fact]
    public async Task HostMcpTools_M3SecurityBoundaries_RejectUntrustedFrameStaleWpfAndUnmanagedCdp()
    {
        string policyPath = Path.Combine(_tempDir, "policy.json");
        string edgeExePath = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
        File.WriteAllText(policyPath, """
        {
          "schemaVersion": "1.0",
          "rules": [
            { "exeName": "Fixture.Win32Raw.exe", "scope": "ReadWrite", "allowCapture": true, "allowUnverified": false, "enabled": true, "priority": 100 },
            { "exeName": "Fixture.Wpf.exe", "scope": "ReadWrite", "allowCapture": true, "allowUnverified": true, "enabled": true, "priority": 100 },
            { "exeName": "msedge.exe", "scope": "ReadOnly", "allowCapture": true, "allowUnverified": false, "enabled": true, "priority": 100 }
          ]
        }
        """);

        int sessionId = WindowEnumerator.GetCurrentSessionId();
        string desktopName = WindowEnumerator.GetCurrentDesktopName();
        IntegrityLevel currentIntegrity = WindowIdentityResolver.GetIntegrityLevel(Environment.ProcessId);

        var win32Id = new WindowIdentity(SessionId: sessionId, DesktopName: desktopName, Pid: 5001, ProcessStartTimeUtcTicks: 1111L, Hwnd: 0x10010, Generation: 1, HostEpoch: 1);
        var wpfId = new WindowIdentity(SessionId: sessionId, DesktopName: desktopName, Pid: 5002, ProcessStartTimeUtcTicks: 2222L, Hwnd: 0x20020, Generation: 1, HostEpoch: 1);

        var win32Snap = new EnumeratedWindow(
            Identity: win32Id,
            ExeName: "Fixture.Win32Raw.exe",
            ExePath: @"E:\Apps\Fixture.Win32Raw.exe",
            ExeVersion: "1.0.0",
            Title: "Win32Target",
            ClassName: "PhantomWin32RawClass",
            Framework: WindowFramework.Win32Raw,
            Integrity: currentIntegrity,
            ExtendedFrameBounds: new ScreenRect(100, 100, 700, 500),
            MonitorDpi: 96,
            Awareness: DpiAwarenessKind.PerMonitorV2,
            State: WindowVisualState.Occluded,
            CaptureProtected: false,
            IsManagedBrowser: false);

        var wpfSnap = new EnumeratedWindow(
            Identity: wpfId,
            ExeName: "Fixture.Wpf.exe",
            ExePath: @"E:\Apps\Fixture.Wpf.exe",
            ExeVersion: "1.0.0",
            Title: "WpfTarget",
            ClassName: "HwndWrapper[Fixture.Wpf;;1]",
            Framework: WindowFramework.Wpf,
            Integrity: currentIntegrity,
            ExtendedFrameBounds: new ScreenRect(120, 120, 720, 520),
            MonitorDpi: 96,
            Awareness: DpiAwarenessKind.PerMonitorV2,
            State: WindowVisualState.Occluded,
            CaptureProtected: false,
            IsManagedBrowser: false);

        var registry = new WindowRegistry(
            hostEpoch: 1,
            enumerateWindows: (_, _) => [win32Snap, wpfSnap],
            inspectWindow: (hwnd, _, _) => hwnd == win32Id.Hwnd ? win32Snap : (hwnd == wpfId.Hwnd ? wpfSnap : null),
            isWindowValid: hwnd => hwnd == win32Id.Hwnd || hwnd == wpfId.Hwnd,
            resolveLiveIdentity: (hwnd, _, _) => hwnd == win32Id.Hwnd ? win32Id : (hwnd == wpfId.Hwnd ? wpfId : null));

        IReadOnlyList<WindowRef> refs = registry.RefreshWindows();
        WindowRef win32Ref = refs[0];
        WindowRef wpfRef = refs[1];

        string learnedPath = Path.Combine(_tempDir, "learned.json");
        string ledgerDir = Path.Combine(_tempDir, "ledger");
        string auditFile = Path.Combine(_tempDir, "audit.jsonl");
        Directory.CreateDirectory(ledgerDir);

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var policy = new PolicyEngine(policyPath);
        var confirmTokens = new ConfirmTokenStore(clock);
        var admissions = new AdmissionTable(AdmissionTable.ResolveCapabilitiesPath(null), new LearnedStore(learnedPath));
        var breaker = new CircuitBreaker(admissions, clock);
        using var guardMonitor = new GuardMonitor(breaker);
        var snapshotCache = new ObservedSnapshotCache();
        var frameCache = new ObservedFrameCache(clock);
        var ledger = new OperationLedger(ledgerDir);
        var audit = new AuditLogger(auditFile);
        var managedRegistry = new ManagedBrowserRegistry(_ => 3333L);
        await using var workerSup = new WorkerSupervisor(idleTimeout: TimeSpan.FromMinutes(5));
        await using var browserSup = new ManagedBrowserSupervisor(managedRegistry, workerSup.WorkerExecutablePath, TimeSpan.FromMinutes(5));

        var tools = new PhantomWinMcpTools(
            workerSup,
            registry,
            policy,
            confirmTokens,
            admissions,
            breaker,
            guardMonitor,
            snapshotCache,
            ledger,
            audit,
            frameCache,
            managedRegistry,
            browserSup);

        // 0. Worker 未启动 (CurrentEpoch == 0) 时坐标 Click 必须拒绝 ERR_FRAME_STALE
        frameCache.Store(win32Ref, win32Id.Generation, workerEpoch: 1, CreateTestGeometry(win32Ref, "f-before-ping", 1), FrameTrust.Trusted, "h0");
        using (JsonDocument preEpochDoc = ParseResult(await tools.ActAsync(win32Ref.Value, null, "Click", frameId: "f-before-ping", frameX: 40, frameY: 30)))
        {
            AssertActRejected(preEpochDoc.RootElement, ErrorCode.ERR_FRAME_STALE, "Tier2-Win32Msg");
        }

        // 建立 Worker Epoch=1 后校验其余安全边界
        WorkerCallResult pingCall = await workerSup.SendRequestAsync(IpcMethod.Ping, "init-ping", "{}", ct: default);
        Assert.True(pingCall.Response.Success);
        int liveEpoch = workerSup.CurrentEpoch;
        Assert.True(liveEpoch >= 1);

        // 1. UntrustedOccluded 帧用于 Click -> 必须被拦截并返回 ERR_UNSUPPORTED_BACKGROUND (Dispatched=false) 且不含原始 HWND
        frameCache.Store(win32Ref, win32Id.Generation, workerEpoch: liveEpoch, CreateTestGeometry(win32Ref, "f-untrusted", 2), FrameTrust.UntrustedOccluded, "h1");
        using (JsonDocument untrustedDoc = ParseResult(await tools.ActAsync(win32Ref.Value, null, "Click", frameId: "f-untrusted", frameX: 40, frameY: 30)))
        {
            AssertActRejected(untrustedDoc.RootElement, ErrorCode.ERR_UNSUPPORTED_BACKGROUND, "Tier2-Win32Msg");
            string post = untrustedDoc.RootElement.GetProperty("postcondition").GetString() ?? string.Empty;
            Assert.DoesNotContain("0x", post, StringComparison.OrdinalIgnoreCase);
        }

        // 2. 缺失或过期 frameId -> 必须返回 ERR_FRAME_STALE (Dispatched=false)
        using (JsonDocument missingFrameDoc = ParseResult(await tools.ActAsync(win32Ref.Value, null, "Click", frameId: null, frameX: 40, frameY: 30)))
        {
            AssertActRejected(missingFrameDoc.RootElement, ErrorCode.ERR_FRAME_STALE, "Tier2-Win32Msg");
        }

        frameCache.Store(win32Ref, win32Id.Generation, workerEpoch: liveEpoch, CreateTestGeometry(win32Ref, "f-exp", 3), FrameTrust.Trusted, "h2");
        clock.Advance(TimeSpan.FromSeconds(35));
        using (JsonDocument expiredFrameDoc = ParseResult(await tools.ActAsync(win32Ref.Value, null, "Click", frameId: "f-exp", frameX: 40, frameY: 30)))
        {
            AssertActRejected(expiredFrameDoc.RootElement, ErrorCode.ERR_FRAME_STALE, "Tier2-Win32Msg");
        }

        // 3. WPF 窗口路由到 Click / adapter="win32msg" -> 必须明确拒绝 ERR_UNSUPPORTED_BACKGROUND
        using (JsonDocument wpfClickDoc = ParseResult(await tools.ActAsync(wpfRef.Value, null, "Click", frameId: "f-any", frameX: 20, frameY: 20)))
        {
            AssertActRejected(wpfClickDoc.RootElement, ErrorCode.ERR_UNSUPPORTED_BACKGROUND, "Tier2-Win32Msg");
        }

        using (JsonDocument wpfMsgDoc = ParseResult(await tools.ActAsync(wpfRef.Value, "s1:e1", "Invoke", adapter: "win32msg")))
        {
            AssertActRejected(wpfMsgDoc.RootElement, ErrorCode.ERR_UNSUPPORTED_BACKGROUND, "Tier2-Win32Msg");
        }

        // 4. 非受管窗口企图显式走 adapter="cdp" 或 cssSelector -> 必须拒绝 ERR_NOT_AUTHORIZED
        using (JsonDocument cdpDeniedDoc = ParseResult(await tools.ActAsync(win32Ref.Value, null, "Click", adapter: "cdp", cssSelector: "#btn")))
        {
            AssertActRejected(cdpDeniedDoc.RootElement, ErrorCode.ERR_NOT_AUTHORIZED, "Tier3-ChromiumCDP");
        }

        // 5. launch_managed 空白名单、非白名单 exe、ReadOnly 策略均须拒绝 ERR_NOT_AUTHORIZED
        using (JsonDocument emptyAllowlistDoc = ParseResult(await tools.LaunchManagedAsync("launch", allowedOrigins: [], allowedHostPatterns: [])))
        {
            Assert.Equal("Rejected", emptyAllowlistDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal("ERR_NOT_AUTHORIZED", emptyAllowlistDoc.RootElement.GetProperty("reason").GetString());
            Assert.False(emptyAllowlistDoc.RootElement.GetProperty("dispatched").GetBoolean());
            Assert.True(emptyAllowlistDoc.RootElement.GetProperty("mayAffectForeground").GetBoolean());
            Assert.False(emptyAllowlistDoc.RootElement.GetProperty("countsAgainstZeroIntrusion").GetBoolean());
        }

        using (JsonDocument nonBrowserExeDoc = ParseResult(await tools.LaunchManagedAsync(
            "launch",
            allowedOrigins: ["http://127.0.0.1:8080"],
            executablePath: @"C:\Windows\System32\notepad.exe")))
        {
            Assert.Equal("Rejected", nonBrowserExeDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal("ERR_NOT_AUTHORIZED", nonBrowserExeDoc.RootElement.GetProperty("reason").GetString());
        }

        if (File.Exists(edgeExePath))
        {
            using JsonDocument readOnlyEdgeDoc = ParseResult(await tools.LaunchManagedAsync(
                "launch",
                allowedOrigins: ["http://127.0.0.1:8080"],
                executablePath: edgeExePath));
            Assert.Equal("Rejected", readOnlyEdgeDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal("ERR_NOT_AUTHORIZED", readOnlyEdgeDoc.RootElement.GetProperty("reason").GetString());
        }

        // 6. launch_managed list 可正确查询受管会话
        managedRegistry.Register(new ManagedBrowserRecord(
            SessionId: "mb_unit_1",
            BrowserPid: 6001,
            BrowserProcessStartTimeUtcTicks: 3333L,
            ExecutablePath: edgeExePath,
            ProfileDirectory: Path.Combine(_tempDir, "prof"),
            TransportMode: "Pipe",
            LoopbackPort: null,
            AllowedOrigins: ["http://127.0.0.1:8080"],
            AllowedHostPatterns: [],
            InitialUrl: "http://127.0.0.1:8080",
            LaunchedAtUtc: DateTimeOffset.UtcNow));
        using (JsonDocument listDoc = ParseResult(await tools.LaunchManagedAsync("list")))
        {
            Assert.Equal("Ok", listDoc.RootElement.GetProperty("status").GetString());
            JsonElement sessions = listDoc.RootElement.GetProperty("sessions");
            Assert.Equal(1, sessions.GetArrayLength());
            Assert.Equal("mb_unit_1", sessions[0].GetProperty("sessionId").GetString());
        }

        // 7. 全局熔断冻结后 launch_managed("launch") 必须返回 ERR_WRITES_FROZEN
        var badKey = new AdmissionKey(WindowFramework.Win32Raw, "Button", ActionKind.Invoke, WindowVisualState.Occluded);
        breaker.RecordIntrusion(win32Ref, badKey, "intrusion 1");
        breaker.RecordIntrusion(win32Ref, badKey, "intrusion 2");
        breaker.RecordIntrusion(win32Ref, badKey, "intrusion 3");
        Assert.True(breaker.IsGlobalFrozen);

        using (JsonDocument frozenDoc = ParseResult(await tools.LaunchManagedAsync("launch", allowedOrigins: ["http://127.0.0.1:8080"])))
        {
            Assert.Equal("Rejected", frozenDoc.RootElement.GetProperty("status").GetString());
            Assert.Equal("ERR_WRITES_FROZEN", frozenDoc.RootElement.GetProperty("reason").GetString());
            Assert.False(frozenDoc.RootElement.GetProperty("dispatched").GetBoolean());
        }
    }

    [Fact]
    public async Task HostMcpTools_EnforcesM3Round2HardeningBoundaries_TrustBindingAndTierIsolation()
    {
        string policyPath = Path.Combine(_tempDir, "policy-r2.json");
        string edgeExePath = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
        string fakeTempChromeDir = Path.Combine(Path.GetTempPath(), $"pw-unit-fakechrome-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fakeTempChromeDir);
        string fakeTempChrome = Path.Combine(fakeTempChromeDir, "chrome.exe");

        try
        {
            File.WriteAllText(fakeTempChrome, "fake-chrome-binary");
            File.WriteAllText(policyPath, """
            {
              "schemaVersion": "1.0",
              "rules": [
                { "exeName": "Fixture.Win32Raw.exe", "scope": "ReadWrite", "allowCapture": true, "allowUnverified": false, "enabled": true, "priority": 100 },
                { "exeName": "chrome.exe", "scope": "ReadWrite", "allowCapture": true, "allowUnverified": true, "enabled": true, "priority": 100 },
                { "exeName": "msedge.exe", "scope": "ReadWrite", "allowCapture": true, "allowUnverified": true, "enabled": true, "priority": 100 }
              ]
            }
            """);

            int sessionId = WindowEnumerator.GetCurrentSessionId();
            string desktopName = WindowEnumerator.GetCurrentDesktopName();
            IntegrityLevel currentIntegrity = WindowIdentityResolver.GetIntegrityLevel(Environment.ProcessId);

            var win32Id = new WindowIdentity(SessionId: sessionId, DesktopName: desktopName, Pid: 5101, ProcessStartTimeUtcTicks: 4111L, Hwnd: 0x30010, Generation: 1, HostEpoch: 1);
            var browserId = new WindowIdentity(SessionId: sessionId, DesktopName: desktopName, Pid: 7001, ProcessStartTimeUtcTicks: 7777L, Hwnd: 0x70010, Generation: 1, HostEpoch: 1);

            var win32Snap = new EnumeratedWindow(
                Identity: win32Id,
                ExeName: "Fixture.Win32Raw.exe",
                ExePath: @"E:\Apps\Fixture.Win32Raw.exe",
                ExeVersion: "1.0.0",
                Title: "Win32Target",
                ClassName: "PhantomWin32RawClass",
                Framework: WindowFramework.Win32Raw,
                Integrity: currentIntegrity,
                ExtendedFrameBounds: new ScreenRect(100, 100, 700, 500),
                MonitorDpi: 96,
                Awareness: DpiAwarenessKind.PerMonitorV2,
                State: WindowVisualState.Occluded,
                CaptureProtected: false,
                IsManagedBrowser: false);

            var browserSnap = new EnumeratedWindow(
                Identity: browserId,
                ExeName: "msedge.exe",
                ExePath: edgeExePath,
                ExeVersion: "130.0.0.0",
                Title: "ManagedEdge",
                ClassName: "Chrome_WidgetWin_1",
                Framework: WindowFramework.Chromium,
                Integrity: currentIntegrity,
                ExtendedFrameBounds: new ScreenRect(0, 0, 1280, 800),
                MonitorDpi: 96,
                Awareness: DpiAwarenessKind.PerMonitorV2,
                State: WindowVisualState.Visible,
                CaptureProtected: false,
                IsManagedBrowser: true);

            var managedRegistry = new ManagedBrowserRegistry(_ => 7777L);
            managedRegistry.Register(new ManagedBrowserRecord(
                SessionId: "mb_r2_1",
                BrowserPid: 7001,
                BrowserProcessStartTimeUtcTicks: 7777L,
                ExecutablePath: edgeExePath,
                ProfileDirectory: Path.Combine(_tempDir, "prof-r2"),
                TransportMode: "WebSocket",
                LoopbackPort: 45555,
                AllowedOrigins: ["http://127.0.0.1:8080"],
                AllowedHostPatterns: [],
                InitialUrl: "http://127.0.0.1:8080",
                LaunchedAtUtc: DateTimeOffset.UtcNow,
                AssociatedHwnd: 0x70010));

            var registry = new WindowRegistry(
                hostEpoch: 1,
                enumerateWindows: (_, _) => [win32Snap, browserSnap],
                inspectWindow: (hwnd, _, _) => hwnd == win32Id.Hwnd ? win32Snap : (hwnd == browserId.Hwnd ? browserSnap : null),
                isWindowValid: hwnd => hwnd == win32Id.Hwnd || hwnd == browserId.Hwnd,
                resolveLiveIdentity: (hwnd, _, _) => hwnd == win32Id.Hwnd ? win32Id : (hwnd == browserId.Hwnd ? browserId : null),
                isManagedBrowserPredicate: managedRegistry.IsManagedBrowserProcess);

            IReadOnlyList<WindowRef> refs = registry.RefreshWindows();
            WindowRef win32Ref = refs[0];
            WindowRef browserRef = refs[1];

            var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
            var policy = new PolicyEngine(policyPath);
            var confirmTokens = new ConfirmTokenStore(clock);
            var admissions = new AdmissionTable(AdmissionTable.ResolveCapabilitiesPath(null), new LearnedStore(Path.Combine(_tempDir, "learned-r2.json")));
            var breaker = new CircuitBreaker(admissions, clock);
            using var guardMonitor = new GuardMonitor(breaker);
            var snapshotCache = new ObservedSnapshotCache();
            var frameCache = new ObservedFrameCache(clock);
            string ledgerDir = Path.Combine(_tempDir, "ledger-r2");
            Directory.CreateDirectory(ledgerDir);
            var ledger = new OperationLedger(ledgerDir);
            var audit = new AuditLogger(Path.Combine(_tempDir, "audit-r2.jsonl"));
            await using var workerSup = new WorkerSupervisor(idleTimeout: TimeSpan.FromMinutes(5));
            await using var browserSup = new ManagedBrowserSupervisor(managedRegistry, workerSup.WorkerExecutablePath, TimeSpan.FromMinutes(5));

            await workerSup.SendRequestAsync(IpcMethod.Ping, "r2-ping", "{}", ct: default);
            int liveEpoch = workerSup.CurrentEpoch;

            var tools = new PhantomWinMcpTools(
                workerSup,
                registry,
                policy,
                confirmTokens,
                admissions,
                breaker,
                guardMonitor,
                snapshotCache,
                ledger,
                audit,
                frameCache,
                managedRegistry,
                browserSup);

            // P1-01: %TEMP%\chrome.exe 即使通过 exeName ReadWrite 规则也必须被信任校验拦截 ERR_NOT_AUTHORIZED
            using (JsonDocument tempExeDoc = ParseResult(await tools.LaunchManagedAsync(
                "launch",
                allowedOrigins: ["http://127.0.0.1:8080"],
                executablePath: fakeTempChrome)))
            {
                Assert.Equal("Rejected", tempExeDoc.RootElement.GetProperty("status").GetString());
                Assert.Equal("ERR_NOT_AUTHORIZED", tempExeDoc.RootElement.GetProperty("reason").GetString());
                Assert.False(tempExeDoc.RootElement.GetProperty("dispatched").GetBoolean());
            }

            // P1-02: launch_managed("list") 绝不对外暴露本地 LoopbackPort
            using (JsonDocument listDoc = ParseResult(await tools.LaunchManagedAsync("list")))
            {
                JsonElement session0 = listDoc.RootElement.GetProperty("sessions")[0];
                bool hasNonNullPort = session0.TryGetProperty("loopbackPort", out JsonElement lpEl) &&
                                      lpEl.ValueKind != JsonValueKind.Null;
                Assert.False(hasNonNullPort);
            }

            // P1-03: 受管浏览器严禁退回 Tier1-UIA / Tier2-Win32Msg（哪怕策略 allowUnverified=true）
            using (JsonDocument uiaDenied = ParseResult(await tools.ActAsync(browserRef.Value, "s1:e1", "SetText", value: "abc", adapter: "uia")))
            {
                AssertActRejected(uiaDenied.RootElement, ErrorCode.ERR_UNSUPPORTED_BACKGROUND, "Tier1-UIA");
            }

            using (JsonDocument msgDenied = ParseResult(await tools.ActAsync(browserRef.Value, null, "Click", adapter: "win32msg", frameId: "f1", frameX: 10, frameY: 10)))
            {
                AssertActRejected(msgDenied.RootElement, ErrorCode.ERR_UNSUPPORTED_BACKGROUND, "Tier2-Win32Msg");
            }

            // P1-08: Tier3-ChromiumCDP 必须受 LearnedStore 黑名单门控
            Assert.True(registry.TryResolveAuthorized(browserRef, policy, out _, out AuthorizedWindowInfo? browserAuthInfo, out _));
            admissions.LearnedStore.Record(
                new AdmissionKey(WindowFramework.Chromium, "Browser", ActionKind.Click, browserAuthInfo!.State, "msedge.exe", "130.0.0.0"),
                "unit-test-learned-unsafe-tier3");
            using (JsonDocument learnedDenied = ParseResult(await tools.ActAsync(browserRef.Value, null, "Click", adapter: "cdp", cssSelector: "#btn")))
            {
                AssertActRejected(learnedDenied.RootElement, ErrorCode.ERR_UNSUPPORTED_BACKGROUND, "Tier3-ChromiumCDP");
            }

            // P2-08: elementRef + Click 在 Tier2-Win32Msg 上也必须执行统一实时几何核验（mock hwnd 实时几何 != 缓存 100..700）
            var btnEl = new ObservedElement(
                new ElementRef(1, 1),
                new ElementFingerprint([1], "Button", "btn1", "确定", "h", win32Id.Generation, new ScreenRect(120, 120, 200, 160)),
                IsEnabled: true,
                IsOffscreen: false,
                IsPassword: false,
                SupportedActions: [ActionKind.Invoke]);
            snapshotCache.Store(win32Ref, new ElementSnapshotSummary("s1", 1, win32Ref, win32Id.Generation, liveEpoch, DateTimeOffset.UtcNow, [btnEl], Truncated: false, TotalVisited: 1));
            frameCache.Store(win32Ref, win32Id.Generation, liveEpoch, CreateTestGeometry(win32Ref, "f-stale-geo", 1), FrameTrust.Trusted, "hg");
            using (JsonDocument elemCoordStale = ParseResult(await tools.ActAsync(win32Ref.Value, "s1:e1", "Click", adapter: "win32msg", frameId: "f-stale-geo", frameX: 40, frameY: 30)))
            {
                AssertActRejected(elemCoordStale.RootElement, ErrorCode.ERR_FRAME_STALE, "Tier2-Win32Msg");
            }
        }
        finally
        {
            if (Directory.Exists(fakeTempChromeDir))
            {
                Directory.Delete(fakeTempChromeDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task HostMcpTools_Round3Hardening_EnforcesMixedParamsJunctionFreezeEscapeAndRedaction()
    {
        string policyPath = Path.Combine(_tempDir, "policy-r3.json");
        string edgeExePath = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";
        string fakeTempEdgeDir = Path.Combine(Path.GetTempPath(), $"pw-r3-fakeedge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(fakeTempEdgeDir);
        string fakeTempEdge = Path.Combine(fakeTempEdgeDir, "msedge.exe");
        string nonTempRoot = Path.Combine(AppContext.BaseDirectory, $"pw-r3-junctest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(nonTempRoot);
        string junctionToTempDir = Path.Combine(nonTempRoot, "junction-to-temp");
        string realLocalDir = Path.Combine(nonTempRoot, "real-local");
        Directory.CreateDirectory(realLocalDir);
        string junctionToLocalDir = Path.Combine(nonTempRoot, "junction-to-local");

        try
        {
            File.WriteAllText(fakeTempEdge, "fake-edge-binary");
            File.WriteAllText(Path.Combine(realLocalDir, "msedge.exe"), "fake-local-edge");
            using (var mklinkTemp = Process.Start(new ProcessStartInfo(
                "cmd.exe",
                $"/c mklink /J \"{junctionToTempDir}\" \"{fakeTempEdgeDir}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            }))
            {
                mklinkTemp?.WaitForExit();
            }

            using (var mklinkLocal = Process.Start(new ProcessStartInfo(
                "cmd.exe",
                $"/c mklink /J \"{junctionToLocalDir}\" \"{realLocalDir}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            }))
            {
                mklinkLocal?.WaitForExit();
            }

            // P1-01: 非 Temp 目录下的联接穿透到 Temp 时，必须解析物理路径并在 Fail-Closed 中拒绝
            string junctionTempExe = Path.Combine(junctionToTempDir, "msedge.exe");
            Assert.False(ExecutableTrustValidator.TryResolvePhysicalPath(junctionTempExe, out string resolvedTempPhysical, out string resolveErr));
            Assert.Contains("物理目标路径位于禁止的临时或下载目录", resolveErr, StringComparison.Ordinal);
            Assert.Contains("pw-r3-fakeedge-", resolvedTempPhysical, StringComparison.OrdinalIgnoreCase);
            ExecutableTrustDecision junctionTempDecision = ExecutableTrustValidator.ValidateManagedBrowserExecutable(junctionTempExe, requireStandardInstallLocation: true);
            Assert.False(junctionTempDecision.IsTrusted);

            // P1-01: 非 Temp 目录联接解析后不得保留联接别名且仍拒绝非标准安装目录
            string junctionLocalExe = Path.Combine(junctionToLocalDir, "msedge.exe");
            Assert.True(ExecutableTrustValidator.TryResolvePhysicalPath(junctionLocalExe, out string resolvedLocalPhysical, out string localErr), localErr);
            Assert.DoesNotContain("junction-to-local", resolvedLocalPhysical, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("real-local", resolvedLocalPhysical, StringComparison.OrdinalIgnoreCase);
            ExecutableTrustDecision junctionLocalDecision = ExecutableTrustValidator.ValidateManagedBrowserExecutable(junctionLocalExe, requireStandardInstallLocation: true);
            Assert.False(junctionLocalDecision.IsTrusted);

            // P1-01: RDN 严格解析不得被 CN 内嵌的 "O=Microsoft Corporation" 欺骗
            var spoofDn = new X500DistinguishedName("CN=\"Attacker (O=Microsoft Corporation)\", O=Evil Inc");
            ExecutableTrustValidator.ExtractExactRdnIdentity(spoofDn, out string? parsedCn, out string? parsedOrg);
            Assert.Equal("Evil Inc", parsedOrg);
            Assert.NotEqual("Microsoft Corporation", parsedOrg);
            Assert.Contains("Attacker", parsedCn, StringComparison.Ordinal);

            File.WriteAllText(policyPath, """
            {
              "schemaVersion": "1.0",
              "rules": [
                { "exeName": "Fixture.Win32Raw.exe", "scope": "ReadWrite", "allowCapture": true, "allowUnverified": false, "enabled": true, "priority": 100 },
                { "exeName": "msedge.exe", "scope": "ReadWrite", "allowCapture": true, "allowUnverified": true, "enabled": true, "priority": 100 }
              ]
            }
            """);

            int sessionId = WindowEnumerator.GetCurrentSessionId();
            string desktopName = WindowEnumerator.GetCurrentDesktopName();
            IntegrityLevel currentIntegrity = WindowIdentityResolver.GetIntegrityLevel(Environment.ProcessId);

            var win32Id = new WindowIdentity(SessionId: sessionId, DesktopName: desktopName, Pid: 5201, ProcessStartTimeUtcTicks: 4222L, Hwnd: 0x31010, Generation: 1, HostEpoch: 1);
            var browserId = new WindowIdentity(SessionId: sessionId, DesktopName: desktopName, Pid: 7201, ProcessStartTimeUtcTicks: 7888L, Hwnd: 0x71010, Generation: 1, HostEpoch: 1);

            var win32Snap = new EnumeratedWindow(win32Id, "Fixture.Win32Raw.exe", @"E:\Apps\Fixture.Win32Raw.exe", "1.0.0", "Win32Target", "PhantomWin32RawClass", WindowFramework.Win32Raw, currentIntegrity, new ScreenRect(100, 100, 700, 500), 96, DpiAwarenessKind.PerMonitorV2, WindowVisualState.Occluded, false, false);
            var browserSnap = new EnumeratedWindow(browserId, "msedge.exe", edgeExePath, "130.0.0.0", "ManagedEdge", "Chrome_WidgetWin_1", WindowFramework.Chromium, currentIntegrity, new ScreenRect(0, 0, 1280, 800), 96, DpiAwarenessKind.PerMonitorV2, WindowVisualState.Visible, false, true);

            var managedRegistry = new ManagedBrowserRegistry(_ => 7888L);
            managedRegistry.Register(new ManagedBrowserRecord("mb_r3_1", 7201, 7888L, edgeExePath, Path.Combine(_tempDir, "prof-r3"), "Pipe", null, ["http://127.0.0.1:8080"], [], "http://127.0.0.1:8080", DateTimeOffset.UtcNow, AssociatedHwnd: 0x71010));

            var registry = new WindowRegistry(
                hostEpoch: 1,
                enumerateWindows: (_, _) => [win32Snap, browserSnap],
                inspectWindow: (hwnd, _, _) => hwnd == win32Id.Hwnd ? win32Snap : (hwnd == browserId.Hwnd ? browserSnap : null),
                isWindowValid: hwnd => hwnd == win32Id.Hwnd || hwnd == browserId.Hwnd,
                resolveLiveIdentity: (hwnd, _, _) => hwnd == win32Id.Hwnd ? win32Id : (hwnd == browserId.Hwnd ? browserId : null),
                isManagedBrowserPredicate: managedRegistry.IsManagedBrowserProcess);

            IReadOnlyList<WindowRef> refs = registry.RefreshWindows();
            WindowRef win32Ref = refs[0];
            WindowRef browserRef = refs[1];

            var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
            var policy = new PolicyEngine(policyPath);
            var confirmTokens = new ConfirmTokenStore(clock);
            var admissions = new AdmissionTable(AdmissionTable.ResolveCapabilitiesPath(null), new LearnedStore(Path.Combine(_tempDir, "learned-r3.json")));
            var breaker = new CircuitBreaker(admissions, clock);
            using var guardMonitor = new GuardMonitor(breaker);
            var snapshotCache = new ObservedSnapshotCache();
            var frameCache = new ObservedFrameCache(clock);
            string ledgerDir = Path.Combine(_tempDir, "ledger-r3");
            Directory.CreateDirectory(ledgerDir);
            var ledger = new OperationLedger(ledgerDir);
            var audit = new AuditLogger(Path.Combine(_tempDir, "audit-r3.jsonl"));
            await using var workerSup = new WorkerSupervisor(idleTimeout: TimeSpan.FromMinutes(5));
            await using var browserSup = new ManagedBrowserSupervisor(managedRegistry, workerSup.WorkerExecutablePath, TimeSpan.FromMinutes(5));

            await workerSup.SendRequestAsync(IpcMethod.Ping, "r3-ping", "{}", ct: default);
            int liveEpoch = workerSup.CurrentEpoch;

            var tools = new PhantomWinMcpTools(workerSup, registry, policy, confirmTokens, admissions, breaker, guardMonitor, snapshotCache, ledger, audit, frameCache, managedRegistry, browserSup);

            // P1-A / P1-05: 混合参数 (elementRef+cssSelector / targetUrl+cssSelector / cssSelector+frameX/Y) 必须拒收 ERR_INVALID_ARGUMENT 且 Dispatched=false
            using (JsonDocument mixedElemCss = ParseResult(await tools.ActAsync(browserRef.Value, "s1:e1", "Click", adapter: "cdp", cssSelector: "#btn")))
            {
                AssertActRejected(mixedElemCss.RootElement, ErrorCode.ERR_INVALID_ARGUMENT, "Tier3-ChromiumCDP");
            }

            using (JsonDocument mixedUrlCss = ParseResult(await tools.ActAsync(browserRef.Value, null, "Invoke", adapter: "cdp", targetUrl: "http://127.0.0.1:8080/a", cssSelector: "#btn")))
            {
                AssertActRejected(mixedUrlCss.RootElement, ErrorCode.ERR_INVALID_ARGUMENT, "Tier3-ChromiumCDP");
            }

            using (JsonDocument mixedCssFrame = ParseResult(await tools.ActAsync(browserRef.Value, null, "Click", adapter: "cdp", cssSelector: "#btn", frameId: "f1", frameX: 10, frameY: 10)))
            {
                AssertActRejected(mixedCssFrame.RootElement, ErrorCode.ERR_INVALID_ARGUMENT, "Tier3-ChromiumCDP");
            }

            // P1-B: 全局熔断冻结后 launch_managed("launch") 拦截 ERR_WRITES_FROZEN，但 close 必须豁免冻结以便安全回收浏览器
            var badKey = new AdmissionKey(WindowFramework.Win32Raw, "Button", ActionKind.Invoke, WindowVisualState.Occluded);
            breaker.RecordIntrusion(win32Ref, badKey, "r3-intrusion-1");
            breaker.RecordIntrusion(win32Ref, badKey, "r3-intrusion-2");
            breaker.RecordIntrusion(win32Ref, badKey, "r3-intrusion-3");
            Assert.True(breaker.IsGlobalFrozen);

            using (JsonDocument launchFrozen = ParseResult(await tools.LaunchManagedAsync("launch", allowedOrigins: ["http://127.0.0.1:8080"])))
            {
                Assert.Equal("Rejected", launchFrozen.RootElement.GetProperty("status").GetString());
                Assert.Equal("ERR_WRITES_FROZEN", launchFrozen.RootElement.GetProperty("reason").GetString());
            }

            using (JsonDocument closeAllowed = ParseResult(await tools.LaunchManagedAsync("close", sessionId: "mb_missing_session")))
            {
                Assert.Equal("Rejected", closeAllowed.RootElement.GetProperty("status").GetString());
                Assert.Equal("ERR_WINDOW_NOT_FOUND", closeAllowed.RootElement.GetProperty("reason").GetString());
            }

            // Round-9 (Codex P2-4): 公开 launch_managed(mode="close") 必须显式拒收保留内部前缀 "op:"
            using (JsonDocument closeOpRejected = ParseResult(await tools.LaunchManagedAsync("close", sessionId: "op:spoof-rollback")))
            {
                Assert.Equal("Rejected", closeOpRejected.RootElement.GetProperty("status").GetString());
                Assert.Equal("ERR_INVALID_ARGUMENT", closeOpRejected.RootElement.GetProperty("reason").GetString());
                Assert.False(closeOpRejected.RootElement.GetProperty("dispatched").GetBoolean());
            }

            // Round-10 / Round-11 (Codex P2-2/P2-3/P2-4, Claude P2-2/P2-4):
            // 1) BeforeWriteFrameForTest 与 IpcFramesWrittenForTest 零写入断言（冷实例不拉起、预热实例 Epoch/PID/写帧计数全不变）；
            // 2) 直接实例化 BrowserHostService 验证 op: 在途取消占位、512 LRU 淘汰、失败启动后重复回滚幂等保留 _endedLaunchNodes；
            // 3) 直接调用 tools.HandleFailedLaunchCallAsync 验证真实 OperationLedger 落账（pending_cancel -> UnknownOutcome/Unknown；ERR_WINDOW_NOT_FOUND -> Rejected/Failed）。
            await using (var coldBrowserSup = new ManagedBrowserSupervisor(managedRegistry, workerSup.WorkerExecutablePath, TimeSpan.FromMinutes(5)))
            {
                Assert.Equal(0, coldBrowserSup.CurrentEpoch);
                Assert.Equal(0, coldBrowserSup.IpcFramesWrittenForTest);
                int coldWriteHooks = 0;
                coldBrowserSup.BeforeWriteFrameForTest = () => Interlocked.Increment(ref coldWriteHooks);
                try
                {
                    using var coldPreCanceled = new CancellationTokenSource();
                    coldPreCanceled.Cancel();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        coldBrowserSup.SendRequestAsync(IpcMethod.LaunchManaged, "r11-cold-pre-cancel", "{not-valid-json-must-not-write}", 5000, coldPreCanceled.Token));
                }
                finally
                {
                    coldBrowserSup.BeforeWriteFrameForTest = null;
                }

                Assert.Equal(0, coldBrowserSup.CurrentEpoch);
                Assert.Equal(0, coldWriteHooks);
                Assert.Equal(0, coldBrowserSup.IpcFramesWrittenForTest);
            }

            WorkerCallResult pingBeforeCancel = await browserSup.SendRequestAsync(IpcMethod.Ping, "r11-ping-before", "{}", 5000, CancellationToken.None);
            Assert.True(pingBeforeCancel.Response.Success);
            PhantomWin.Contracts.Ipc.PingResult pingBeforePayload = FrameCodec.DeserializePayload(pingBeforeCancel.Response.PayloadJson, PhantomWinJsonContext.Default.PingResult);
            long framesBeforeWarmCancel = browserSup.IpcFramesWrittenForTest;
            Assert.True(framesBeforeWarmCancel >= 1);

            int warmWriteHooks = 0;
            browserSup.BeforeWriteFrameForTest = () => Interlocked.Increment(ref warmWriteHooks);
            try
            {
                using var preCanceled = new CancellationTokenSource();
                preCanceled.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    browserSup.SendRequestAsync(IpcMethod.ExecuteBrowserAction, "r11-pre-cancel-op", "{not-valid-json-must-not-write}", 5000, preCanceled.Token));
            }
            finally
            {
                browserSup.BeforeWriteFrameForTest = null;
            }

            Assert.Equal(0, warmWriteHooks);
            Assert.Equal(framesBeforeWarmCancel, browserSup.IpcFramesWrittenForTest);

            WorkerCallResult pingAfterCancel = await browserSup.SendRequestAsync(IpcMethod.Ping, "r11-ping-after", "{}", 5000, CancellationToken.None);
            Assert.True(pingAfterCancel.Response.Success);
            PhantomWin.Contracts.Ipc.PingResult pingAfterPayload = FrameCodec.DeserializePayload(pingAfterCancel.Response.PayloadJson, PhantomWinJsonContext.Default.PingResult);
            Assert.Equal(pingBeforeCancel.WorkerEpoch, pingAfterCancel.WorkerEpoch);
            Assert.Equal(pingBeforePayload.WorkerPid, pingAfterPayload.WorkerPid);

            Assert.Equal((OperationStatus.Rejected, LedgerState.Failed, ErrorCode.ERR_TARGET_HUNG),
                PhantomWinMcpTools.ResolveDispatchedLaunchRollbackOutcome(rollbackConfirmed: true, ErrorCode.ERR_TARGET_HUNG));
            Assert.Equal((OperationStatus.UnknownOutcome, LedgerState.Unknown, ErrorCode.ERR_TARGET_HUNG),
                PhantomWinMcpTools.ResolveDispatchedLaunchRollbackOutcome(rollbackConfirmed: false, ErrorCode.ERR_TARGET_HUNG));

            // 直接实例化 BrowserHostService 验证 _canceledLaunchNodes / _endedLaunchNodes 状态、512 淘汰与重复重试
            await using (var hostService = new BrowserHostService())
            using (var hostShutdownCts = new CancellationTokenSource())
            {
                string opCancelJson = FrameCodec.SerializePayload(new CloseManagedPayload("op:r11-inflight-1"), PhantomWinJsonContext.Default.CloseManagedPayload);
                IpcResponse pendingResp = await hostService.HandleRequestAsync(
                    new IpcRequest("r11-req-1", "r11-op-1", IpcMethod.CloseManaged, 5000, opCancelJson),
                    epoch: 1,
                    DateTimeOffset.UtcNow,
                    hostShutdownCts,
                    CancellationToken.None);
                Assert.True(pendingResp.Success);
                CloseManagedResult pendingRes = FrameCodec.DeserializePayload(pendingResp.PayloadJson, PhantomWinJsonContext.Default.CloseManagedResult);
                Assert.False(pendingRes.Closed);
                Assert.Contains("pending_cancel:", pendingRes.Detail, StringComparison.Ordinal);
                Assert.True(hostService.HasPendingCancelForTest("r11-inflight-1"));
                Assert.Equal((1, 0), hostService.GetLaunchCancelQueueCountsForTest());

                for (int k = 0; k < 520; k++)
                {
                    string kJson = FrameCodec.SerializePayload(new CloseManagedPayload($"op:r11-evict-{k}"), PhantomWinJsonContext.Default.CloseManagedPayload);
                    IpcResponse kResp = await hostService.HandleRequestAsync(
                        new IpcRequest($"req-k-{k}", $"op-k-{k}", IpcMethod.CloseManaged, 5000, kJson),
                        epoch: 1,
                        DateTimeOffset.UtcNow,
                        hostShutdownCts,
                        CancellationToken.None);
                    Assert.True(kResp.Success);
                }

                Assert.Equal((512, 0), hostService.GetLaunchCancelQueueCountsForTest());
                Assert.False(hostService.HasPendingCancelForTest("r11-inflight-1"));
                Assert.False(hostService.HasPendingCancelForTest("r11-evict-7"));
                Assert.True(hostService.HasPendingCancelForTest("r11-evict-8"));
                Assert.True(hostService.HasPendingCancelForTest("r11-evict-519"));

                string directBadLaunchJson = FrameCodec.SerializePayload(
                    new LaunchManagedPayload("chrome.exe", InitialUrl: null, AllowedOrigins: [], AllowedHostPatterns: []),
                    PhantomWinJsonContext.Default.LaunchManagedPayload);
                IpcResponse directBadLaunch = await hostService.HandleRequestAsync(
                    new IpcRequest("r11-req-bad-launch", "r11-direct-failed-op", IpcMethod.LaunchManaged, 5000, directBadLaunchJson),
                    epoch: 1,
                    DateTimeOffset.UtcNow,
                    hostShutdownCts,
                    CancellationToken.None);
                Assert.False(directBadLaunch.Success);
                Assert.Equal((512, 1), hostService.GetLaunchCancelQueueCountsForTest());
                Assert.False(hostService.HasPendingCancelForTest("r11-direct-failed-op"));

                string directLateCloseJson = FrameCodec.SerializePayload(new CloseManagedPayload("op:r11-direct-failed-op"), PhantomWinJsonContext.Default.CloseManagedPayload);
                IpcResponse retry1 = await hostService.HandleRequestAsync(
                    new IpcRequest("r11-req-late-1", "r11-req-late-1", IpcMethod.CloseManaged, 5000, directLateCloseJson),
                    epoch: 1,
                    DateTimeOffset.UtcNow,
                    hostShutdownCts,
                    CancellationToken.None);
                Assert.False(retry1.Success);
                Assert.Equal(ErrorCode.ERR_WINDOW_NOT_FOUND, retry1.Error);

                IpcResponse retry2 = await hostService.HandleRequestAsync(
                    new IpcRequest("r11-req-late-2", "r11-req-late-2", IpcMethod.CloseManaged, 5000, directLateCloseJson),
                    epoch: 1,
                    DateTimeOffset.UtcNow,
                    hostShutdownCts,
                    CancellationToken.None);
                Assert.False(retry2.Success);
                Assert.Equal(ErrorCode.ERR_WINDOW_NOT_FOUND, retry2.Error);
                Assert.Equal((512, 1), hostService.GetLaunchCancelQueueCountsForTest());
            }

            // 通过真实 browserSup + tools.HandleFailedLaunchCallAsync + OperationLedger 验证失败落账语义
            const string pendingHlcOp = "r11-hlc-pending-op";
            ledger.Create(pendingHlcOp, new OperationEnvelope(OperationStatus.UnknownOutcome, ErrorCode.None, pendingHlcOp, null, 0, browserSup.CurrentEpoch));
            ledger.MarkDispatched(pendingHlcOp, browserSup.CurrentEpoch);
            using (JsonDocument hlcPendingDoc = ParseResult(await tools.HandleFailedLaunchCallAsync(
                pendingHlcOp,
                "msedge.exe",
                "http://127.0.0.1:8080",
                new WorkerCallResult(
                    new IpcResponse("r11-hlc-req-1", false, ErrorCode.ERR_TARGET_HUNG, "launch wait timed out", Dispatched: true, PayloadJson: null),
                    browserSup.CurrentEpoch,
                    TimedOut: true,
                    WorkerRestarted: false),
                1500,
                Stopwatch.StartNew(),
                CancellationToken.None)))
            {
                Assert.Equal("UnknownOutcome", hlcPendingDoc.RootElement.GetProperty("status").GetString());
                Assert.Equal("ERR_TARGET_HUNG", hlcPendingDoc.RootElement.GetProperty("reason").GetString());
            }
            Assert.True(ledger.TryGet(pendingHlcOp, out OperationLedgerEntry? pendingLedgerEntry));
            Assert.NotNull(pendingLedgerEntry);
            Assert.Equal(LedgerState.Unknown, pendingLedgerEntry.State);
            Assert.True(pendingLedgerEntry.Dispatched);
            Assert.Equal(OperationStatus.UnknownOutcome, pendingLedgerEntry.Envelope.Status);
            Assert.Equal(ErrorCode.ERR_TARGET_HUNG, pendingLedgerEntry.Envelope.Reason);

            const string endedHlcOp = "r11-hlc-ended-op";
            string badLaunchJson = FrameCodec.SerializePayload(
                new LaunchManagedPayload("chrome.exe", InitialUrl: null, AllowedOrigins: [], AllowedHostPatterns: []),
                PhantomWinJsonContext.Default.LaunchManagedPayload);
            WorkerCallResult badLaunchCall = await browserSup.SendRequestAsync(IpcMethod.LaunchManaged, endedHlcOp, badLaunchJson, 5000, CancellationToken.None);
            Assert.False(badLaunchCall.Response.Success);

            ledger.Create(endedHlcOp, new OperationEnvelope(OperationStatus.UnknownOutcome, ErrorCode.None, endedHlcOp, null, 0, browserSup.CurrentEpoch));
            ledger.MarkDispatched(endedHlcOp, browserSup.CurrentEpoch);
            using (JsonDocument hlcEndedDoc = ParseResult(await tools.HandleFailedLaunchCallAsync(
                endedHlcOp,
                "msedge.exe",
                "http://127.0.0.1:8080",
                new WorkerCallResult(
                    new IpcResponse("r11-hlc-req-2", false, ErrorCode.ERR_TARGET_HUNG, "launch wait timed out", Dispatched: true, PayloadJson: null),
                    browserSup.CurrentEpoch,
                    TimedOut: true,
                    WorkerRestarted: false),
                1500,
                Stopwatch.StartNew(),
                CancellationToken.None)))
            {
                Assert.Equal("Rejected", hlcEndedDoc.RootElement.GetProperty("status").GetString());
                Assert.Equal("ERR_TARGET_HUNG", hlcEndedDoc.RootElement.GetProperty("reason").GetString());
            }
            Assert.True(ledger.TryGet(endedHlcOp, out OperationLedgerEntry? confirmedLedgerEntry));
            Assert.NotNull(confirmedLedgerEntry);
            Assert.Equal(LedgerState.Failed, confirmedLedgerEntry.State);
            Assert.Equal(OperationStatus.Rejected, confirmedLedgerEntry.Envelope.Status);
            Assert.Equal(ErrorCode.ERR_TARGET_HUNG, confirmedLedgerEntry.Envelope.Reason);

            // 确认真实 browser-host 对 op: 已结束占位可重复幂等返回 ERR_WINDOW_NOT_FOUND
            string lateCancelJson = FrameCodec.SerializePayload(new CloseManagedPayload($"op:{endedHlcOp}"), PhantomWinJsonContext.Default.CloseManagedPayload);
            WorkerCallResult lateCancelRetryCall = await browserSup.SendRequestAsync(IpcMethod.CloseManaged, "r11-late-close-retry", lateCancelJson, 5000, CancellationToken.None);
            Assert.False(lateCancelRetryCall.Response.Success);
            Assert.Equal(ErrorCode.ERR_WINDOW_NOT_FOUND, lateCancelRetryCall.Response.Error);

            // P1-07: Invalidate 后 RecordObservedGeometryVersion 必须持久化最大几何版本拦截旧版本回写
            frameCache.Store(win32Ref, win32Id.Generation, liveEpoch, CreateTestGeometry(win32Ref, "f-r3-50", 50), FrameTrust.Trusted, "h50");
            frameCache.Invalidate(win32Ref);
            frameCache.RecordObservedGeometryVersion(win32Ref, win32Id.Generation, liveEpoch, 50);
            frameCache.Store(win32Ref, win32Id.Generation, liveEpoch, CreateTestGeometry(win32Ref, "f-r3-49", 49), FrameTrust.Trusted, "h49");
            Assert.False(frameCache.TryGet(win32Ref, "f-r3-49", win32Id.Generation, liveEpoch, out _, out _));
            frameCache.Store(win32Ref, win32Id.Generation, liveEpoch, CreateTestGeometry(win32Ref, "f-r3-51", 51), FrameTrust.Trusted, "h51");
            Assert.True(frameCache.TryGet(win32Ref, "f-r3-51", win32Id.Generation, liveEpoch, out _, out _));

            // P2-04: MCP 文本与 GuardEvents 脱敏（移除 0x 句柄与回环调试 URI，清零 Hwnd/HCursor）
            string redacted = PhantomWinMcpTools.SanitizeMcpDiagnosticText("hwnd=0x1234ABCD ws://127.0.0.1:9222/devtools/browser/abc https://[::1]:5001/x");
            Assert.DoesNotContain("0x1234ABCD", redacted, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("127.0.0.1:9222", redacted, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("[::1]:5001", redacted, StringComparison.OrdinalIgnoreCase);

            GuardEventRecord[]? sanitizedEvents = PhantomWinMcpTools.SanitizeGuardEventsForMcp(
            [
                new GuardEventRecord(1, DateTimeOffset.UtcNow, 100, GuardEventKind.FocusChanged, 123, 0x998877, "msedge", 1, 2, 0x443322, "prev=0x112233 http://127.0.0.1:45555/ok")
            ]);
            GuardEventRecord sanEv = Assert.Single(sanitizedEvents!);
            Assert.Equal(0L, sanEv.Hwnd);
            Assert.Equal(0L, sanEv.HCursor);
            Assert.DoesNotContain("0x112233", sanEv.Detail!, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("127.0.0.1:45555", sanEv.Detail!, StringComparison.OrdinalIgnoreCase);

            // P1-05: BrowserHostService 副作用后非 Ok 退出强制归一化为 UnknownOutcome + Dispatched=true + Confirmed=false
            var rejectedAfterSideEffect = new OperationResult(
                new OperationEnvelope(OperationStatus.Rejected, ErrorCode.ERR_STALE_TARGET, "op-se", browserRef, browserId.Generation, liveEpoch),
                Dispatched: false,
                Confirmed: false,
                Tier: "Tier3-ChromiumCDP",
                Guard: GuardVerdict.Clean);
            OperationResult unchanged = PhantomWin.Worker.BrowserHostService.EnforceSideEffectInvariant(rejectedAfterSideEffect, hasExecutedSideEffect: false);
            Assert.Equal(OperationStatus.Rejected, unchanged.Envelope.Status);
            Assert.False(unchanged.Dispatched);

            OperationResult enforced = PhantomWin.Worker.BrowserHostService.EnforceSideEffectInvariant(rejectedAfterSideEffect, hasExecutedSideEffect: true);
            Assert.Equal(OperationStatus.UnknownOutcome, enforced.Envelope.Status);
            Assert.Equal(ErrorCode.ERR_STALE_TARGET, enforced.Envelope.Reason);
            Assert.True(enforced.Dispatched);
            Assert.False(enforced.Confirmed);
        }
        finally
        {
            foreach (string junc in new[] { junctionToTempDir, junctionToLocalDir })
            {
                if (Directory.Exists(junc))
                {
                    try
                    {
                        Directory.Delete(junc, recursive: false);
                    }
                    catch
                    {
                    }
                }
            }

            if (Directory.Exists(nonTempRoot))
            {
                try
                {
                    Directory.Delete(nonTempRoot, recursive: true);
                }
                catch
                {
                }
            }

            if (Directory.Exists(fakeTempEdgeDir))
            {
                Directory.Delete(fakeTempEdgeDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task HostMcpTools_Round4Hardening_EnforcesNavActionKeyRdnShaBindingMonotonicVersionAndOperationStatusRedaction()
    {
        string policyPath = Path.Combine(_tempDir, "policy-r4.json");
        string edgeExePath = @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe";

        // P1-03: 重复 CN / O RDN 必须按 fail-closed 拒绝；IsSameOrDescendantProcess 启动时间为 0 时必须拒绝
        var dupRdn = new X500DistinguishedName("CN=First, CN=Microsoft Corporation, O=Microsoft Corporation");
        Assert.False(ExecutableTrustValidator.TryExtractExactRdnIdentity(dupRdn, out string? dupCn, out string? dupOrg));
        Assert.Null(dupCn);
        Assert.Null(dupOrg);
        Assert.False(WindowIdentityResolver.IsSameOrDescendantProcess(Environment.ProcessId, 0L, Environment.ProcessId));

        if (File.Exists(edgeExePath))
        {
            ExecutableTrustDecision edgeTrust = ExecutableTrustValidator.ValidateManagedBrowserExecutable(edgeExePath, requireStandardInstallLocation: true);
            Assert.True(edgeTrust.IsTrusted, edgeTrust.Reason);
            Assert.False(string.IsNullOrWhiteSpace(edgeTrust.FileSha256));
            Assert.Equal(64, edgeTrust.FileSha256!.Length);
        }

        File.WriteAllText(policyPath, """
        {
          "schemaVersion": "1.0",
          "rules": [
            { "exeName": "Fixture.Win32Raw.exe", "scope": "ReadWrite", "allowCapture": true, "allowUnverified": false, "enabled": true, "priority": 100 },
            { "exeName": "msedge.exe", "scope": "ReadWrite", "allowCapture": true, "allowUnverified": true, "enabled": true, "priority": 100 }
          ]
        }
        """);

        int sessionId = WindowEnumerator.GetCurrentSessionId();
        string desktopName = WindowEnumerator.GetCurrentDesktopName();
        IntegrityLevel currentIntegrity = WindowIdentityResolver.GetIntegrityLevel(Environment.ProcessId);

        var win32Id = new WindowIdentity(SessionId: sessionId, DesktopName: desktopName, Pid: 5301, ProcessStartTimeUtcTicks: 4333L, Hwnd: 0x32010, Generation: 1, HostEpoch: 1);
        var browserId = new WindowIdentity(SessionId: sessionId, DesktopName: desktopName, Pid: 7301, ProcessStartTimeUtcTicks: 7999L, Hwnd: 0x72010, Generation: 1, HostEpoch: 1);
        var unboundBrowserId = new WindowIdentity(SessionId: sessionId, DesktopName: desktopName, Pid: 7302, ProcessStartTimeUtcTicks: 7998L, Hwnd: 0x72020, Generation: 1, HostEpoch: 1);

        var win32Snap = new EnumeratedWindow(win32Id, "Fixture.Win32Raw.exe", @"E:\Apps\Fixture.Win32Raw.exe", "1.0.0", "Win32Target", "PhantomWin32RawClass", WindowFramework.Win32Raw, currentIntegrity, new ScreenRect(100, 100, 700, 500), 96, DpiAwarenessKind.PerMonitorV2, WindowVisualState.Occluded, false, false);
        var browserSnap = new EnumeratedWindow(browserId, "msedge.exe", edgeExePath, "130.0.0.0", "ManagedEdge", "Chrome_WidgetWin_1", WindowFramework.Chromium, currentIntegrity, new ScreenRect(0, 0, 1280, 800), 96, DpiAwarenessKind.PerMonitorV2, WindowVisualState.Visible, false, true);
        var unboundSnap = new EnumeratedWindow(unboundBrowserId, "msedge.exe", edgeExePath, "130.0.0.0", "UnboundEdge", "Chrome_WidgetWin_1", WindowFramework.Chromium, currentIntegrity, new ScreenRect(0, 0, 1280, 800), 96, DpiAwarenessKind.PerMonitorV2, WindowVisualState.Visible, false, true);

        var managedRegistry = new ManagedBrowserRegistry(pid => pid == 7301 ? 7999L : (pid == 7302 ? 7998L : 0L));
        managedRegistry.Register(new ManagedBrowserRecord("mb_r4_1", 7301, 7999L, edgeExePath, Path.Combine(_tempDir, "prof-r4"), "Pipe", null, ["http://127.0.0.1:8080"], [], "http://127.0.0.1:8080", DateTimeOffset.UtcNow, AssociatedHwnd: 0x72010));
        managedRegistry.Register(new ManagedBrowserRecord("mb_r4_unbound", 7302, 7998L, edgeExePath, Path.Combine(_tempDir, "prof-r4-ub"), "Pipe", null, ["http://127.0.0.1:8080"], [], "http://127.0.0.1:8080", DateTimeOffset.UtcNow, AssociatedHwnd: 0));

        var registry = new WindowRegistry(
            hostEpoch: 1,
            enumerateWindows: (_, _) => [win32Snap, browserSnap, unboundSnap],
            inspectWindow: (hwnd, _, _) => hwnd == win32Id.Hwnd ? win32Snap : (hwnd == browserId.Hwnd ? browserSnap : (hwnd == unboundBrowserId.Hwnd ? unboundSnap : null)),
            isWindowValid: hwnd => hwnd == win32Id.Hwnd || hwnd == browserId.Hwnd || hwnd == unboundBrowserId.Hwnd,
            resolveLiveIdentity: (hwnd, _, _) => hwnd == win32Id.Hwnd ? win32Id : (hwnd == browserId.Hwnd ? browserId : (hwnd == unboundBrowserId.Hwnd ? unboundBrowserId : null)),
            isManagedBrowserPredicate: managedRegistry.IsManagedBrowserProcess);

        IReadOnlyList<WindowRef> refs = registry.RefreshWindows();
        WindowRef win32Ref = refs[0];
        WindowRef browserRef = refs[1];
        WindowRef unboundRef = refs[2];

        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 27, 0, 0, 0, TimeSpan.Zero));
        var policy = new PolicyEngine(policyPath);
        var confirmTokens = new ConfirmTokenStore(clock);
        var admissions = new AdmissionTable(AdmissionTable.ResolveCapabilitiesPath(null), new LearnedStore(Path.Combine(_tempDir, "learned-r4.json")));
        var breaker = new CircuitBreaker(admissions, clock);
        using var guardMonitor = new GuardMonitor(breaker);
        var snapshotCache = new ObservedSnapshotCache();
        var frameCache = new ObservedFrameCache(clock);
        string ledgerDir = Path.Combine(_tempDir, "ledger-r4");
        Directory.CreateDirectory(ledgerDir);
        var ledger = new OperationLedger(ledgerDir);
        var audit = new AuditLogger(Path.Combine(_tempDir, "audit-r4.jsonl"));
        await using var workerSup = new WorkerSupervisor(idleTimeout: TimeSpan.FromMinutes(5));
        await using var browserSup = new ManagedBrowserSupervisor(managedRegistry, workerSup.WorkerExecutablePath, TimeSpan.FromMinutes(5));

        await workerSup.SendRequestAsync(IpcMethod.Ping, "r4-ping", "{}", ct: default);
        int liveEpoch = workerSup.CurrentEpoch;

        var tools = new PhantomWinMcpTools(workerSup, registry, policy, confirmTokens, admissions, breaker, guardMonitor, snapshotCache, ledger, audit, frameCache, managedRegistry, browserSup);

        // P1-02: 携带 targetUrl 时，Click 与 SetText 必须统一被拒收 ERR_INVALID_ARGUMENT（禁止用非 Invoke 绕过学习键）
        using (JsonDocument clickUrlDenied = ParseResult(await tools.ActAsync(browserRef.Value, null, "Click", adapter: "cdp", targetUrl: "http://127.0.0.1:8080/next")))
        {
            AssertActRejected(clickUrlDenied.RootElement, ErrorCode.ERR_INVALID_ARGUMENT, "Tier3-ChromiumCDP");
        }

        using (JsonDocument setTextUrlDenied = ParseResult(await tools.ActAsync(browserRef.Value, null, "SetText", value: "x", adapter: "cdp", targetUrl: "http://127.0.0.1:8080/next")))
        {
            AssertActRejected(setTextUrlDenied.RootElement, ErrorCode.ERR_INVALID_ARGUMENT, "Tier3-ChromiumCDP");
        }

        // P1-05: AssociatedHwnd == 0 未绑定主窗口句柄时严禁执行 Tier3 写操作
        using (JsonDocument unboundDenied = ParseResult(await tools.ActAsync(unboundRef.Value, null, "Click", adapter: "cdp", cssSelector: "#btn")))
        {
            AssertActRejected(unboundDenied.RootElement, ErrorCode.ERR_STALE_WINDOW, "Tier3-ChromiumCDP");
        }

        // P1-08: 单锁单调版本淘汰 —— 先存较新版本 60，再到达迟到失败版本 50 绝不可误删 60 或回退最高版本，且 49 仍被拒收
        frameCache.Store(win32Ref, win32Id.Generation, liveEpoch, CreateTestGeometry(win32Ref, "f-r4-60", 60), FrameTrust.Trusted, "h60");
        frameCache.InvalidateStaleOrUpdateMaxGeometryVersion(win32Ref, win32Id.Generation, liveEpoch, 50);
        Assert.True(frameCache.TryGet(win32Ref, "f-r4-60", win32Id.Generation, liveEpoch, out _, out _));
        frameCache.Store(win32Ref, win32Id.Generation, liveEpoch, CreateTestGeometry(win32Ref, "f-r4-49", 49), FrameTrust.Trusted, "h49");
        Assert.False(frameCache.TryGet(win32Ref, "f-r4-49", win32Id.Generation, liveEpoch, out _, out _));

        // P2-01: operation_status 返回账本中的 lateGuardEvents 必须清零 Hwnd / HCursor 并脱敏 0x 与回环 URL
        var opEnv = new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, "op-r4-status", win32Ref, win32Id.Generation, liveEpoch);
        ledger.Create("op-r4-status", opEnv, globalFrozen: false);
        ledger.MarkDispatched("op-r4-status", liveEpoch, globalFrozen: false);
        ledger.Complete("op-r4-status", LedgerState.Confirmed, opEnv, dispatched: true, confirmed: true, guardEvents: null, globalFrozen: false);
        ledger.AppendLateGuardEvents("op-r4-status",
        [
            new GuardEventRecord(99, DateTimeOffset.UtcNow, 500, GuardEventKind.FocusChanged, 123, 0xAABBCC, "msedge", 1, 2, 0xDDEEFF, "hwnd=0x1F ws://127.0.0.1:9333/devtools/page/1")
        ], globalFrozen: false);

        using JsonDocument statusDoc = ParseResult(tools.OperationStatusTool("op-r4-status"));
        JsonElement lateEv = Assert.Single(statusDoc.RootElement.GetProperty("lateGuardEvents").EnumerateArray());
        Assert.Equal(0L, lateEv.GetProperty("hwnd").GetInt64());
        Assert.Equal(0L, lateEv.GetProperty("hCursor").GetInt64());
        string lateDetail = lateEv.GetProperty("detail").GetString() ?? string.Empty;
        Assert.DoesNotContain("0x1F", lateDetail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("127.0.0.1:9333", lateDetail, StringComparison.OrdinalIgnoreCase);

        // Round-5 (R4-P1-07): ObservedFrameCache 在帧过期/淘汰归零与 InvalidateOlderEpochs 后仍保留 MaxGeometryVersion 与 MaxEpochSeen 单调水位
        frameCache.Store(win32Ref, win32Id.Generation, liveEpoch, CreateTestGeometry(win32Ref, "f-r5-ttl", 70), FrameTrust.Trusted, "h70");
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(frameCache.TryGet(win32Ref, "f-r5-ttl", win32Id.Generation, liveEpoch, out _, out FrameCacheMissReason ttlReason));
        Assert.Equal(FrameCacheMissReason.Expired, ttlReason);
        frameCache.Store(win32Ref, win32Id.Generation, liveEpoch, CreateTestGeometry(win32Ref, "f-r5-stale-69", 69), FrameTrust.Trusted, "h69");
        Assert.False(frameCache.TryGet(win32Ref, "f-r5-stale-69", win32Id.Generation, liveEpoch, out _, out _));

        frameCache.InvalidateOlderEpochs(liveEpoch + 3);
        frameCache.Store(win32Ref, win32Id.Generation, liveEpoch + 2, CreateTestGeometry(win32Ref, "f-r5-old-epoch", 99), FrameTrust.Trusted, "h99");
        Assert.False(frameCache.TryGet(win32Ref, "f-r5-old-epoch", win32Id.Generation, liveEpoch + 2, out _, out _));

        // Round-6 (R5-P1-1): Worker 换代 InvalidateOlderEpochs(epoch2) 后，新进程 GeometryVersion=1 必须成功入库且命中，旧 Epoch 仍永久拒收
        int r6Epoch1 = liveEpoch + 10;
        int r6Epoch2 = r6Epoch1 + 1;
        var r6Ref = new WindowRef("win:r6:epoch-geo-reset");
        frameCache.Store(r6Ref, 42, r6Epoch1, CreateTestGeometry(r6Ref, "f-r6-e1", 5), FrameTrust.Trusted, "h5");
        Assert.True(frameCache.TryGet(r6Ref, "f-r6-e1", 42, r6Epoch1, out _, out _));

        frameCache.InvalidateOlderEpochs(r6Epoch2);
        frameCache.Store(r6Ref, 42, r6Epoch2, CreateTestGeometry(r6Ref, "f-r6-e2-v1", 1), FrameTrust.Trusted, "h2v1");
        Assert.True(frameCache.TryGet(r6Ref, "f-r6-e2-v1", 42, r6Epoch2, out CachedObservedFrame? r6Hit, out FrameCacheMissReason r6Miss));
        Assert.NotNull(r6Hit);
        Assert.Equal(FrameCacheMissReason.None, r6Miss);
        Assert.Equal("f-r6-e2-v1", r6Hit!.Geometry.FrameId);

        frameCache.Store(r6Ref, 42, r6Epoch1, CreateTestGeometry(r6Ref, "f-r6-e1-late", 6), FrameTrust.Trusted, "h6");
        Assert.False(frameCache.TryGet(r6Ref, "f-r6-e1-late", 42, r6Epoch1, out _, out _));

        // Round-6 (Claude P2-05): ObservedFrameCache 对 _byWindow 设置上限 (512)，超限时仅淘汰最久未活跃且无有效帧的条目，保留当前活跃有效帧
        for (int idx = 0; idx < ObservedFrameCache.MaxTrackedWindows + 20; idx++)
        {
            var bulkRef = new WindowRef($"win:r6:bulk-{idx}");
            frameCache.Store(bulkRef, 1, 1, CreateTestGeometry(bulkRef, $"f-bulk-{idx}", 1), FrameTrust.Trusted, $"hb{idx}");
            if (idx == 0)
            {
                clock.Advance(TimeSpan.FromMinutes(1));
                frameCache.Store(r6Ref, 42, r6Epoch2, CreateTestGeometry(r6Ref, "f-r6-active-keep", 2), FrameTrust.Trusted, "hkeep");
            }
        }

        Assert.True(frameCache.TryGet(r6Ref, "f-r6-active-keep", 42, r6Epoch2, out _, out _));

        // Round-5 (R4-P1-03): 统一基于同一份 CDP 矩形校验双侧 ±14px 窗口（均在 16px 容差内同时命中，防止互相比对差 28px 漏判）
        var cdpBounds = new ScreenRect(100, 100, 1060, 800);
        Assert.True(WindowIdentityResolver.MatchesChromiumDipBounds(cdpBounds, new ScreenRect(114, 100, 1074, 800), monitorDpi: 96, tolerancePx: 16.0));
        Assert.True(WindowIdentityResolver.MatchesChromiumDipBounds(cdpBounds, new ScreenRect(86, 100, 1046, 800), monitorDpi: 96, tolerancePx: 16.0));
    }

    [Fact]
    public void Round7_FrameCacheEvictionWatermark_RegistryDescendantPid_AndLongConfirmLabel()
    {
        // 1. Codex P2-1 / Claude P2-2: 超过 512 个未过期窗口时强制执行硬上限淘汰，且通过墓碑表保留历史 GeometryVersion/Epoch 水印防止回退污染
        var cacheClock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 27, 2, 0, 0, TimeSpan.Zero));
        var fc = new ObservedFrameCache(cacheClock, ObservedFrameCache.DefaultTtl);
        var firstRef = new WindowRef("win:r7:first");
        fc.Store(firstRef, windowGeneration: 1, workerEpoch: 2, CreateTestGeometry(firstRef, "f-first-50", 50), FrameTrust.Trusted, "h50");

        for (int i = 0; i < ObservedFrameCache.MaxTrackedWindows; i++)
        {
            cacheClock.Advance(TimeSpan.FromMilliseconds(10));
            var extraRef = new WindowRef($"win:r7:active-{i}");
            fc.Store(extraRef, windowGeneration: 1, workerEpoch: 2, CreateTestGeometry(extraRef, $"f-act-{i}", 1), FrameTrust.Trusted, $"ha{i}");
        }

        Assert.False(fc.TryGet(firstRef, "f-first-50", currentGeneration: 1, expectedWorkerEpoch: 2, out _, out _));

        // 已淘汰窗口遭遇更低 GeometryVersion (10 <= 50) 乱序写回时，墓碑水印必须继续拦截
        fc.Store(firstRef, windowGeneration: 1, workerEpoch: 2, CreateTestGeometry(firstRef, "f-first-stale-10", 10), FrameTrust.Trusted, "h10");
        Assert.False(fc.TryGet(firstRef, "f-first-stale-10", currentGeneration: 1, expectedWorkerEpoch: 2, out _, out _));

        // 严格更高的 GeometryVersion=51 允许接收
        fc.Store(firstRef, windowGeneration: 1, workerEpoch: 2, CreateTestGeometry(firstRef, "f-first-51", 51), FrameTrust.Trusted, "h51");
        Assert.True(fc.TryGet(firstRef, "f-first-51", currentGeneration: 1, expectedWorkerEpoch: 2, out _, out _));

        // 2. Codex P2-3: ManagedBrowserRegistry 必须识别托管浏览器进程及其存活后代 PID，同时拒收无关 PID
        var registry = new ManagedBrowserRegistry(
            getProcessStartTimeUtcTicks: pid => pid switch
            {
                1001 => 111111L,
                2002 => 222222L,
                3003 => 333333L,
                _ => 0L
            },
            isSameOrDescendantProcess: (ancestorPid, ancestorTicks, candidatePid) =>
                ancestorPid == 1001 && ancestorTicks == 111111L && (candidatePid == 1001 || candidatePid == 2002));

        registry.Register(new ManagedBrowserRecord(
            SessionId: "s-desc-r7",
            BrowserPid: 1001,
            BrowserProcessStartTimeUtcTicks: 111111L,
            ExecutablePath: @"C:\browser\chrome.exe",
            ProfileDirectory: @"C:\tmp\prof-r7",
            TransportMode: "pipe",
            LoopbackPort: null,
            AllowedOrigins: ["http://127.0.0.1:8080"],
            AllowedHostPatterns: [],
            InitialUrl: "http://127.0.0.1:8080/",
            LaunchedAtUtc: DateTimeOffset.UtcNow));

        Assert.True(registry.IsManagedBrowserProcess(0, 2002));
        Assert.False(registry.IsManagedBrowserProcess(0, 3003));

        var descendantIdentity = new WindowIdentity(
            SessionId: 1,
            DesktopName: "Default",
            Pid: 2002,
            ProcessStartTimeUtcTicks: 222222L,
            Hwnd: 0x777700,
            Generation: 1,
            HostEpoch: 1,
            ContentPid: 2002,
            ContentHwnd: 0x777701);
        Assert.True(registry.TryResolveSessionForWindow(descendantIdentity, out ManagedBrowserRecord? resolvedDesc));
        Assert.Equal("s-desc-r7", resolvedDesc?.SessionId);

        var unrelatedIdentity = descendantIdentity with { Pid = 3003, ProcessStartTimeUtcTicks = 333333L, ContentPid = 3003 };
        Assert.False(registry.TryResolveSessionForWindow(unrelatedIdentity, out _));

        // 3. R6-P1-1: ConfirmTokenStore 必须保留超长目标标签 (>600 字符) 尾部差异，不可因 UI 截断失真
        var tokenClock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 27, 3, 0, 0, TimeSpan.Zero));
        var store = new ConfirmTokenStore(tokenClock);
        string longDangerLabel = new string('A', 620) + " 删除账户";
        string longOtherTailLabel = new string('A', 620) + " 仅查看";
        var tokWin = new WindowRef("win:r7:tok");
        var tokEl = new ElementRef(1, 0);

        string tok1 = store.IssueToken(tokWin, tokEl, ActionKind.Click, longDangerLabel, 1, 1, "fp-r7-long", "act-r7-long");
        Assert.False(store.TryConsumeToken(tok1, tokWin, tokEl, ActionKind.Click, longOtherTailLabel, 1, 1, "fp-r7-long", "act-r7-long", out _));

        string tok2 = store.IssueToken(tokWin, tokEl, ActionKind.Click, longDangerLabel, 1, 1, "fp-r7-long", "act-r7-long");
        Assert.True(store.TryConsumeToken(tok2, tokWin, tokEl, ActionKind.Click, longDangerLabel, 1, 1, "fp-r7-long", "act-r7-long", out string? consumeErr));
        Assert.Null(consumeErr);

        // 4. Round-8 (Codex P2-1 / Claude N-2): 同窗口反复驱逐 -> 恢复 -> 再驱逐后即使填满墓碑队列，旧节点也不得提前误删新墓碑
        var churnClock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 27, 4, 0, 0, TimeSpan.Zero));
        var churnCache = new ObservedFrameCache(churnClock, ObservedFrameCache.DefaultTtl);
        var churnRef = new WindowRef("win:r8:churn");
        churnCache.Store(churnRef, windowGeneration: 1, workerEpoch: 2, CreateTestGeometry(churnRef, "f-churn-50", 50), FrameTrust.Trusted, "hc50");

        for (int i = 0; i < ObservedFrameCache.MaxTrackedWindows; i++)
        {
            churnClock.Advance(TimeSpan.FromMilliseconds(1));
            var fillRef = new WindowRef($"win:r8:fill-a-{i}");
            churnCache.Store(fillRef, windowGeneration: 1, workerEpoch: 2, CreateTestGeometry(fillRef, $"fa-{i}", 1), FrameTrust.Trusted, $"hfa-{i}");
        }

        // 第一次驱逐后恢复并推进到 version=51，再推 512 个活跃窗口使 churnRef 第二次进入墓碑
        churnClock.Advance(TimeSpan.FromMilliseconds(1));
        churnCache.Store(churnRef, windowGeneration: 1, workerEpoch: 2, CreateTestGeometry(churnRef, "f-churn-51", 51), FrameTrust.Trusted, "hc51");
        Assert.True(churnCache.TryGet(churnRef, "f-churn-51", currentGeneration: 1, expectedWorkerEpoch: 2, out _, out _));

        for (int i = 0; i < ObservedFrameCache.MaxTrackedWindows; i++)
        {
            churnClock.Advance(TimeSpan.FromMilliseconds(1));
            var fillBRef = new WindowRef($"win:r8:fill-b-{i}");
            churnCache.Store(fillBRef, windowGeneration: 1, workerEpoch: 2, CreateTestGeometry(fillBRef, $"fb-{i}", 1), FrameTrust.Trusted, $"hfb-{i}");
        }

        // churnRef 此时再次进入墓碑（若队列未清理旧条目则会残留 2 份）
        Assert.False(churnCache.TryGet(churnRef, "f-churn-51", currentGeneration: 1, expectedWorkerEpoch: 2, out _, out _));

        // 连续注入 MaxEvictedWatermarkTombstones - 2 个额外窗口墓碑（为后续 Store(churnRef) 触发预淘汰留出 1 槽余量），旧节点已提前移除故 churnRef 新墓碑绝不被误删
        for (int i = 0; i < ObservedFrameCache.MaxEvictedWatermarkTombstones - 2; i++)
        {
            churnClock.Advance(TimeSpan.FromMilliseconds(1));
            var tombFillRef = new WindowRef($"win:r8:tomb-{i}");
            churnCache.Store(tombFillRef, windowGeneration: 1, workerEpoch: 2, CreateTestGeometry(tombFillRef, $"ft-{i}", 1), FrameTrust.Trusted, $"hft-{i}");
        }

        churnClock.Advance(TimeSpan.FromMilliseconds(1));
        churnCache.Store(churnRef, windowGeneration: 1, workerEpoch: 2, CreateTestGeometry(churnRef, "f-churn-stale-20", 20), FrameTrust.Trusted, "hc20");
        Assert.False(churnCache.TryGet(churnRef, "f-churn-stale-20", currentGeneration: 1, expectedWorkerEpoch: 2, out _, out _));

        churnCache.Store(churnRef, windowGeneration: 1, workerEpoch: 2, CreateTestGeometry(churnRef, "f-churn-52", 52), FrameTrust.Trusted, "hc52");
        Assert.True(churnCache.TryGet(churnRef, "f-churn-52", currentGeneration: 1, expectedWorkerEpoch: 2, out _, out _));
    }

    private static FrameGeometry CreateTestGeometry(WindowRef wref, string frameId, long version) =>
        new(
            FrameId: frameId,
            WindowRef: wref,
            GeometryVersion: version,
            ExtFrameBounds: new ScreenRect(100, 100, 700, 500),
            ClientOrigin: new ScreenPx(100, 150),
            ContentSize: new PixelSize(600, 400),
            CropOrigin: new FramePx(0, 0),
            Scale: 1.0,
            MonitorDpi: 96,
            SystemDpi: 96,
            TargetAwareness: DpiAwarenessKind.PerMonitorV2);

    private static JsonDocument ParseResult(CallToolResult result)
    {
        var textBlock = Assert.IsType<TextContentBlock>(Assert.Single(result.Content));
        return JsonDocument.Parse(textBlock.Text);
    }

    private static void AssertActRejected(JsonElement root, ErrorCode expectedError, string expectedTier)
    {
        JsonElement env = root.GetProperty("envelope");
        Assert.Equal("Rejected", env.GetProperty("status").GetString());
        Assert.Equal(expectedError.ToString(), env.GetProperty("reason").GetString());
        Assert.False(root.GetProperty("dispatched").GetBoolean());
        Assert.False(root.GetProperty("confirmed").GetBoolean());
        Assert.Equal(expectedTier, root.GetProperty("tier").GetString());
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
