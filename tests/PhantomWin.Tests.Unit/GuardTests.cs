using System.IO;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Guard;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed class GuardTests : IDisposable
{
    private readonly string _tempDir;

    public GuardTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"PhantomWin.GuardTests.{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch
            {
            }
        }
    }

    private string CreateStorePath(string fileName = "learned.json") =>
        Path.Combine(_tempDir, "nested", fileName);

    private static string FindCapabilitiesJsonPath()
    {
        string repoRoot = TestRepoLocator.FindRepoRoot();
        string path = Path.Combine(repoRoot, "src", "PhantomWin.Guard", "capabilities.json");
        Assert.True(File.Exists(path), $"找不到 capabilities.json: {path}");
        return path;
    }

    [Fact]
    public void AdmissionTable_ReadsRealCapabilitiesJson_MatchesExpectedBaselineMatrix()
    {
        var store = new LearnedStore(CreateStorePath());
        var table = new AdmissionTable(FindCapabilitiesJsonPath(), store);

        Assert.Equal(
            AdmissionState.Admitted,
            table.Check(new AdmissionKey(WindowFramework.Wpf, "Button", ActionKind.Invoke, WindowVisualState.Occluded)));
        Assert.Equal(
            AdmissionState.Admitted,
            table.Check(new AdmissionKey(WindowFramework.Wpf, "Edit", ActionKind.SetText, WindowVisualState.Minimized)));

        Assert.Equal(
            AdmissionState.Rejected,
            table.Check(new AdmissionKey(WindowFramework.WinForms, "ListItem", ActionKind.Select, WindowVisualState.Occluded)));
        Assert.Equal(
            AdmissionState.Rejected,
            table.Check(new AdmissionKey(WindowFramework.WinForms, "ComboBox", ActionKind.Expand, WindowVisualState.Minimized)));

        Assert.Equal(
            AdmissionState.Rejected,
            table.Check(new AdmissionKey(WindowFramework.Win32Raw, "Button", ActionKind.Invoke, WindowVisualState.Occluded)));
        Assert.Equal(
            AdmissionState.Admitted,
            table.Check(new AdmissionKey(WindowFramework.Win32Raw, "Button", ActionKind.Click, WindowVisualState.Occluded)));
        Assert.Equal(
            AdmissionState.Admitted,
            table.Check(new AdmissionKey(WindowFramework.Win32Raw, "Edit", ActionKind.Click, WindowVisualState.Occluded)));
        Assert.Equal(
            AdmissionState.Admitted,
            table.Check(new AdmissionKey(WindowFramework.Win32Raw, "Button", ActionKind.Invoke, WindowVisualState.Minimized)));

        Assert.Equal(
            AdmissionState.Unverified,
            table.Check(new AdmissionKey(WindowFramework.WinUi3, "Button", ActionKind.Invoke, WindowVisualState.Visible)));
        Assert.Equal(
            AdmissionState.Unverified,
            table.Check(new AdmissionKey(WindowFramework.Wpf, "Slider", ActionKind.ScrollIntoView, WindowVisualState.Visible)));
    }

    [Fact]
    public void LearnedStore_AtomicWriteAndReload_OverridesAdmittedAndIsolatesExeVersions()
    {
        string storePath = CreateStorePath("learned-persist.json");
        string capPath = FindCapabilitiesJsonPath();

        var v1Key = new AdmissionKey(
            WindowFramework.Wpf,
            "Button",
            ActionKind.Invoke,
            WindowVisualState.Occluded,
            "TargetFixture.exe",
            "1.0.0");

        var store1 = new LearnedStore(storePath);
        var table1 = new AdmissionTable(capPath, store1);

        // 静态基线为 Admitted
        Assert.Equal(AdmissionState.Admitted, table1.Check(v1Key));

        // 写入学习黑名单（自动创建目录并原子写盘，不残留 .tmp）
        table1.RecordLearnedUnsafe(v1Key, "stole foreground on invoke");
        Assert.True(File.Exists(storePath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(storePath)!, "*.tmp"));

        // 从磁盘重新加载
        var store2 = new LearnedStore(storePath);
        var table2 = new AdmissionTable(capPath, store2);

        // 1. 命中 LearnedStore 返回 Rejected，且 GetWindowCapabilities 中对应条目 Source == "learned"
        Assert.Equal(AdmissionState.Rejected, table2.Check(v1Key));

        IReadOnlyList<AdmissionEntry> v1Caps = table2.GetWindowCapabilities(WindowFramework.Wpf, "TargetFixture.exe", "1.0.0");
        AdmissionEntry learnedEntry = Assert.Single(
            v1Caps,
            e => e.Key.ControlType == "Button" &&
                 e.Key.Action == ActionKind.Invoke &&
                 e.Key.WindowState == WindowVisualState.Occluded);
        Assert.Equal(AdmissionState.Rejected, learnedEntry.State);
        Assert.Equal("learned", learnedEntry.Source);

        // 2. 应用升级到新版本后，不被旧版本特定记录误伤
        var v2Key = v1Key with { ExeVersion = "2.0.0" };
        Assert.Equal(AdmissionState.Admitted, table2.Check(v2Key));

        IReadOnlyList<AdmissionEntry> v2Caps = table2.GetWindowCapabilities(WindowFramework.Wpf, "TargetFixture.exe", "2.0.0");
        AdmissionEntry v2Entry = Assert.Single(
            v2Caps,
            e => e.Key.ControlType == "Button" &&
                 e.Key.Action == ActionKind.Invoke &&
                 e.Key.WindowState == WindowVisualState.Occluded);
        Assert.Equal(AdmissionState.Admitted, v2Entry.State);
        Assert.NotEqual("learned", v2Entry.Source);

        // 3. Remove 与 Clear 支持持久化
        Assert.True(store2.Remove(v1Key));
        Assert.Equal(AdmissionState.Admitted, new AdmissionTable(capPath, new LearnedStore(storePath)).Check(v1Key));

        store2.Record(v1Key, "temp");
        Assert.Single(store2.GetAll());
        store2.Clear();
        Assert.Empty(new LearnedStore(storePath).GetAll());
    }

    [Fact]
    public void CircuitBreaker_IntrusionAndConsecutiveFailures_FreezeWindowAndRecordLearnedUnsafe()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));
        var store = new LearnedStore(CreateStorePath("breaker.json"));
        var table = new AdmissionTable(FindCapabilitiesJsonPath(), store);
        var breaker = new CircuitBreaker(table, timeProvider);

        var w1 = new WindowRef("w1-1001");
        var w2 = new WindowRef("w2-1002");
        var key = new AdmissionKey(WindowFramework.Wpf, "Button", ActionKind.Invoke, WindowVisualState.Occluded, "App.exe", "1.0");

        // 1 次入侵即冻结该窗口并自动写入学习表
        breaker.RecordIntrusion(w1, key, "focus stolen");
        Assert.True(breaker.IsWindowFrozen(w1));
        Assert.False(breaker.IsGlobalFrozen);
        Assert.Equal(ErrorCode.ERR_WRITES_FROZEN, breaker.CheckWriteAllowed(w1));
        Assert.Equal(AdmissionState.Rejected, table.Check(key));

        // 正常写成功不能自动解冻显式入侵冻结的窗口
        breaker.RecordWriteSuccess(w1);
        Assert.True(breaker.IsWindowFrozen(w1));

        // 连续 2 次写失败才冻结窗口；中间若写成功则重置连续失败计数
        breaker.RecordWriteFailure(w2, "first failure");
        Assert.False(breaker.IsWindowFrozen(w2));
        breaker.RecordWriteSuccess(w2);
        Assert.Equal(0, breaker.GetConsecutiveFailures(w2));

        breaker.RecordWriteFailure(w2, "failure 1");
        Assert.False(breaker.IsWindowFrozen(w2));
        breaker.RecordWriteFailure(w2, "failure 2");
        Assert.True(breaker.IsWindowFrozen(w2));
        Assert.Equal(ErrorCode.ERR_WRITES_FROZEN, breaker.CheckWriteAllowed(w2));

        // 经过默认 5 分钟冷静期后自动解冻
        timeProvider.Advance(TimeSpan.FromMinutes(5));
        Assert.False(breaker.IsWindowFrozen(w1));
        Assert.False(breaker.IsWindowFrozen(w2));
        Assert.Equal(ErrorCode.None, breaker.CheckWriteAllowed(w1));
    }

    [Fact]
    public void CircuitBreaker_ThreeGlobalAnomalies_TriggerGlobalReadOnlyFreezeAndRecoverOnUnfreeze()
    {
        var timeProvider = new ManualTimeProvider(new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));
        var breaker = new CircuitBreaker(timeProvider: timeProvider);

        var w1 = new WindowRef("w1");
        var w2 = new WindowRef("w2");
        var w3 = new WindowRef("w3");
        var wOther = new WindowRef("w99");

        breaker.RecordIntrusion(w1, admissionKey: null, "intrusion-1");
        Assert.False(breaker.IsGlobalFrozen);

        breaker.RecordIntrusion(w2, admissionKey: null, "intrusion-2");
        Assert.False(breaker.IsGlobalFrozen);

        breaker.RecordIntrusion(w3, admissionKey: null, "intrusion-3");
        Assert.True(breaker.IsGlobalFrozen);

        // 全局只读冻结：阻断未受过影响窗口的写操作，放行全部 5 个只读工具
        Assert.False(breaker.IsToolAllowed("act", wOther, out ErrorCode writeErr));
        Assert.Equal(ErrorCode.ERR_WRITES_FROZEN, writeErr);

        foreach (string readOnlyTool in new[] { "list_windows", "inspect_window_profile", "observe", "wait_for", "operation_status" })
        {
            Assert.True(breaker.IsToolAllowed(readOnlyTool, wOther, out ErrorCode readErr));
            Assert.Equal(ErrorCode.None, readErr);
        }

        // 手动单窗口解冻不解除全局只读，UnfreezeAll 全部恢复
        Assert.True(breaker.UnfreezeWindow(w1));
        Assert.True(breaker.IsGlobalFrozen);

        breaker.UnfreezeAll();
        Assert.False(breaker.IsGlobalFrozen);
        Assert.False(breaker.IsWindowFrozen(w2));
        Assert.True(breaker.IsToolAllowed("act", wOther, out ErrorCode recoveredErr));
        Assert.Equal(ErrorCode.None, recoveredErr);

        // 再次触发 3 次全局异常后，验证全局冷静期到期自动解冻
        breaker.RecordGlobalAnomaly("anomaly-1");
        breaker.RecordGlobalAnomaly("anomaly-2");
        breaker.RecordGlobalAnomaly("anomaly-3");
        Assert.True(breaker.IsGlobalFrozen);

        timeProvider.Advance(TimeSpan.FromMinutes(5));
        Assert.False(breaker.IsGlobalFrozen);
        Assert.True(breaker.IsToolAllowed("act", wOther, out ErrorCode cooldownErr));
        Assert.Equal(ErrorCode.None, cooldownErr);
    }

    [Fact]
    public async Task GuardMonitor_StartStopIdempotentAndQuietObservationReturnsEmptyEvents()
    {
        var breaker = new CircuitBreaker();
        using var monitor = new GuardMonitor(breaker);

        monitor.Start();
        monitor.Start(); // 幂等重复启动

        var target = new WindowIdentity(
            SessionId: 1,
            DesktopName: "Default",
            Pid: Environment.ProcessId,
            ProcessStartTimeUtcTicks: 0,
            Hwnd: 0,
            Generation: 1,
            HostEpoch: 1);

        using (monitor.BeginObservation("op-quiet-zero", target))
        {
            IReadOnlyList<GuardEventRecord> zeroTailEvents = await monitor.CompleteObservationAsync(
                "op-quiet-zero",
                tailWindowMs: 0,
                CancellationToken.None);
            Assert.Empty(zeroTailEvents);
        }

        using (monitor.BeginObservation("op-quiet-tail", target))
        {
            IReadOnlyList<GuardEventRecord> tailEvents = await monitor.CompleteObservationAsync(
                "op-quiet-tail",
                tailWindowMs: 30,
                CancellationToken.None);
            Assert.Empty(tailEvents);
        }

        var w = new WindowRef("w-test");
        breaker.RecordIntrusion(w, null, "test");
        Assert.True(monitor.IsWindowFrozen(w));
        Assert.False(monitor.IsGlobalFrozen);

        monitor.Dispose();
        monitor.Dispose(); // 幂等重复释放
    }

    [Fact]
    public async Task GuardMonitor_SingleSessionSnapshot_DoesNotDuplicateSequences_And_TracksHealth()
    {
        var breaker = new CircuitBreaker();
        using var monitor = new GuardMonitor(breaker);

        monitor.Start();
        Assert.True(monitor.IsHealthy);
        Assert.Equal(0, monitor.SamplerErrorCount);

        var target = new WindowIdentity(
            SessionId: 1,
            DesktopName: "Default",
            Pid: Environment.ProcessId,
            ProcessStartTimeUtcTicks: 0,
            Hwnd: 0,
            Generation: 1,
            HostEpoch: 1);

        using IDisposable scope = monitor.BeginObservation("op-single-session", target);
        IReadOnlyList<GuardEventRecord> immediate = await monitor.SnapshotAfterDelayAsync("op-single-session", 15);
        long maxImmediateSeq = immediate.Count > 0 ? immediate[^1].Sequence : 0;

        IReadOnlyList<GuardEventRecord> tail = await monitor.CompleteObservationAsync("op-single-session", 15, CancellationToken.None);
        Assert.True(immediate.Count == 0 || immediate.Select(e => e.Sequence).Distinct().Count() == immediate.Count);
        Assert.All(tail.Where(e => e.Sequence <= maxImmediateSeq), e => Assert.Contains(immediate, i => i.Sequence == e.Sequence));
        Assert.True(monitor.IsHealthy);
        Assert.Equal(0, monitor.SamplerErrorCount);
    }

    [Fact]
    public void LearnedStore_CrossInstanceMerge_And_CorruptJsonRecovery()
    {
        string sharedPath = CreateStorePath("shared-learned.json");
        string corruptPath = CreateStorePath("corrupt-learned.json");
        Directory.CreateDirectory(Path.GetDirectoryName(corruptPath)!);
        File.WriteAllText(corruptPath, "{not-valid-json");

        // 坏文件绝不阻断启动
        var recoveredStore = new LearnedStore(corruptPath);
        Assert.Equal(0, recoveredStore.Count);

        // 双宿主实例写同一 learned.json 时不互相覆盖
        var hostA = new LearnedStore(sharedPath);
        var hostB = new LearnedStore(sharedPath);

        var keyA = new AdmissionKey(WindowFramework.Wpf, "Button", ActionKind.Invoke, WindowVisualState.Occluded, "AppA.exe", "1.0");
        var keyB = new AdmissionKey(WindowFramework.Win32Raw, "ComboBox", ActionKind.Expand, WindowVisualState.Minimized, "AppB.exe", "2.0");

        hostA.Record(keyA, "host-a-unsafe");
        hostB.Record(keyB, "host-b-unsafe");

        Assert.True(hostA.IsLearnedUnsafe(keyA));
        Assert.True(hostA.IsLearnedUnsafe(keyB));
        Assert.True(hostB.IsLearnedUnsafe(keyA));
        Assert.True(hostB.IsLearnedUnsafe(keyB));
    }

    [Fact]
    public void LearnedStore_MutexTimeoutSkipsWrite_And_ReloadsSameLengthSameTimestampHash()
    {
        string path = CreateStorePath("mutex-timeout-learned.json");
        var keyA = new AdmissionKey(WindowFramework.Wpf, "Button", ActionKind.Invoke, WindowVisualState.Occluded, "App1.exe", "1.0");
        var keyB = new AdmissionKey(WindowFramework.Wpf, "Edit", ActionKind.SetText, WindowVisualState.Occluded, "App2.exe", "1.0");
        var keyC = new AdmissionKey(WindowFramework.Wpf, "CheckBox", ActionKind.Toggle, WindowVisualState.Occluded, "App3.exe", "1.0");

        var initialStore = new LearnedStore(path);
        initialStore.Record(keyA, "baseline-entry");

        byte[] mutexHash = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant()));
        string mutexName = $"Local\\PhantomWin_Learned_{Convert.ToHexStringLower(mutexHash.AsSpan(0, 16))}";

        using var heldReady = new ManualResetEventSlim(false);
        using var releaseSignal = new ManualResetEventSlim(false);
        var holderThread = new Thread(() =>
        {
            using var mutex = new Mutex(initiallyOwned: false, name: mutexName);
            bool acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(5));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                heldReady.Set();
                releaseSignal.Wait(TimeSpan.FromSeconds(5));
            }
            finally
            {
                if (acquired)
                {
                    mutex.ReleaseMutex();
                }
            }
        })
        { IsBackground = true };

        holderThread.Start();
        Assert.True(heldReady.Wait(TimeSpan.FromSeconds(3)));

        try
        {
            var timedOutStore = new LearnedStore(path, mutexTimeoutMs: 50);
            timedOutStore.Record(keyB, "must-not-overwrite-without-lock");
        }
        finally
        {
            releaseSignal.Set();
            holderThread.Join(TimeSpan.FromSeconds(3));
        }

        // 未持锁超时期间绝不能写入 keyB
        var verifyAfterTimeout = new LearnedStore(path);
        Assert.True(verifyAfterTimeout.IsLearnedUnsafe(keyA));
        Assert.False(verifyAfterTimeout.IsLearnedUnsafe(keyB));

        // 外部用同长度、同 LastWriteTimeUtc 覆盖 learned.json 时，SHA-256 校验仍可合并重载
        var externalHelperPath = CreateStorePath("same-len-learned.json");
        var helperA = new LearnedStore(externalHelperPath);
        helperA.Record(keyA, "reason-1");
        DateTime stamp = new(2026, 11, 26, 13, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(externalHelperPath, stamp);
        var hostPrimary = new LearnedStore(externalHelperPath);

        string beforeBytes = File.ReadAllText(externalHelperPath);
        string modifiedSameLength = beforeBytes.Replace("App1.exe", "App2.exe", StringComparison.Ordinal);
        Assert.Equal(beforeBytes.Length, modifiedSameLength.Length);
        File.WriteAllText(externalHelperPath, modifiedSameLength);
        File.SetLastWriteTimeUtc(externalHelperPath, stamp);

        // hostPrimary 写入 keyC 前必须通过哈希检测到 disk 已变并保留磁盘上的修改后条目 (App2.exe / Button)
        hostPrimary.Record(keyC, "reason-3");
        var externalKey2View = new AdmissionKey(WindowFramework.Wpf, "Button", ActionKind.Invoke, WindowVisualState.Occluded, "App2.exe", "1.0");
        Assert.True(hostPrimary.IsLearnedUnsafe(externalKey2View));
        Assert.True(hostPrimary.IsLearnedUnsafe(keyC));
    }

    [Fact]
    public void GuardMonitor_ShouldDegradeTargetIntrusionToSuspect_RequiresCursorInsideTarget_AndNeverClipboard()
    {
        // 光标不在目标/事件窗口内时，即使存在 350ms 内人工输入，目标抢前台/抢焦点仍维持 Violated，绝不降级。
        Assert.False(GuardMonitor.ShouldDegradeTargetIntrusionToSuspect(
            recentHumanInput: true,
            cursorInsideTargetOrEventWindow: false,
            GuardEventKind.ForegroundChanged));
        Assert.False(GuardMonitor.ShouldDegradeTargetIntrusionToSuspect(
            recentHumanInput: true,
            cursorInsideTargetOrEventWindow: false,
            GuardEventKind.FocusChanged));

        // 仅当人工输入邻近且光标实际停在目标/事件窗口内时，才将前台/焦点事件降级为 suspect。
        Assert.True(GuardMonitor.ShouldDegradeTargetIntrusionToSuspect(
            recentHumanInput: true,
            cursorInsideTargetOrEventWindow: true,
            GuardEventKind.ForegroundChanged));
        Assert.True(GuardMonitor.ShouldDegradeTargetIntrusionToSuspect(
            recentHumanInput: true,
            cursorInsideTargetOrEventWindow: true,
            GuardEventKind.FocusChanged));

        // 目标剪贴板写入绝不因人工输入或光标位置被降级，没有近期人工输入也不降级。
        Assert.False(GuardMonitor.ShouldDegradeTargetIntrusionToSuspect(
            recentHumanInput: true,
            cursorInsideTargetOrEventWindow: true,
            GuardEventKind.ClipboardUpdated));
        Assert.False(GuardMonitor.ShouldDegradeTargetIntrusionToSuspect(
            recentHumanInput: false,
            cursorInsideTargetOrEventWindow: true,
            GuardEventKind.ForegroundChanged));
    }

    [Fact]
    public async Task GuardMonitor_ClipboardDispatch_NeverDropsUnknownOrExternalOwnerDuringRecentHumanInput()
    {
        var breaker = new CircuitBreaker();
        using var monitor = new GuardMonitor(breaker);

        var target = new WindowIdentity(
            SessionId: 1,
            DesktopName: "Default",
            Pid: 424242,
            ProcessStartTimeUtcTicks: 0,
            Hwnd: 0x123456,
            Generation: 1,
            HostEpoch: 1);

        Assert.False(GuardMonitor.ShouldDropExternalEventOnHumanInput(
            GuardEventKind.ClipboardUpdated,
            targetRelated: false,
            recentHumanInput: true));
        Assert.True(GuardMonitor.ShouldDropExternalEventOnHumanInput(
            GuardEventKind.ForegroundChanged,
            targetRelated: false,
            recentHumanInput: true));

        using IDisposable scope = monitor.BeginObservation("op-clip-dispatch", target);

        // 在近 350ms 有人类输入期间，owner=none 与非目标归属的 ClipboardUpdated 均不得被静默丢弃，必须记为 suspect。
        monitor.DispatchClipboardEventForTest(pid: 0, hwnd: 0, detail: "owner=none", recentHumanInput: true);
        monitor.DispatchClipboardEventForTest(pid: 999999, hwnd: 0x5555, detail: null, recentHumanInput: true);

        IReadOnlyList<GuardEventRecord> events = await monitor.CompleteObservationAsync("op-clip-dispatch", 0, CancellationToken.None);

        GuardEventRecord[] clipEvents = events.Where(e => e.Kind == GuardEventKind.ClipboardUpdated).ToArray();
        Assert.Equal(2, clipEvents.Length);
        Assert.All(clipEvents, e => Assert.Contains("severity=suspect", e.Detail, StringComparison.Ordinal));
    }

    [Fact]
    public async Task GuardMonitor_ManagedBrowserInternalFocus_DegradesToSuspectAndStopsAtTailSupersedeCutoff()
    {
        var breaker = new CircuitBreaker();
        using var monitor = new GuardMonitor(breaker);

        long selfStartTicks = PhantomWin.Core.Identity.WindowIdentityResolver.GetProcessStartTimeUtcTicks(Environment.ProcessId);
        Assert.True(selfStartTicks > 0);
        var target = new WindowIdentity(
            SessionId: 1,
            DesktopName: "Default",
            Pid: Environment.ProcessId,
            ProcessStartTimeUtcTicks: selfStartTicks,
            Hwnd: 0x246800,
            Generation: 1,
            HostEpoch: 1);

        using IDisposable scope1 = monitor.BeginObservation("op-focus-1", target, allowTargetProcessInternalFocus: true);
        monitor.DispatchFocusChangedForTest(Environment.ProcessId, 0x246899, "winevent=object_focus");
        monitor.MarkEnteredTailWindow("op-focus-1");

        // 推进至少 1 微秒单调时钟以验证接替截断边界（> supersedeCutoffMonoUs）
        long tickBefore = System.Diagnostics.Stopwatch.GetTimestamp();
        while (System.Diagnostics.Stopwatch.GetTimestamp() == tickBefore)
        {
            Thread.SpinWait(16);
        }

        using IDisposable scope2 = monitor.BeginObservation("op-focus-2", target, allowTargetProcessInternalFocus: true);
        monitor.DispatchFocusChangedForTest(Environment.ProcessId, 0x246899, "winevent=after_supersede");

        IReadOnlyList<GuardEventRecord> events1 = await monitor.CompleteObservationAsync("op-focus-1", 0, CancellationToken.None);
        IReadOnlyList<GuardEventRecord> events2 = await monitor.CompleteObservationAsync("op-focus-2", 0, CancellationToken.None);

        GuardEventRecord ev1 = Assert.Single(events1, e => e.Kind == GuardEventKind.FocusChanged);
        Assert.Contains("severity=suspect;managed_browser_internal_focus", ev1.Detail, StringComparison.Ordinal);
        Assert.Contains("winevent=object_focus", ev1.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(events1, e => e.Detail?.Contains("winevent=after_supersede", StringComparison.Ordinal) == true);

        GuardEventRecord ev2 = Assert.Single(events2, e => e.Kind == GuardEventKind.FocusChanged);
        Assert.Contains("severity=suspect;managed_browser_internal_focus;winevent=after_supersede", ev2.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GuardMonitor_M1M2TailWindow_NeverSuperseded_And_ExternalProcessNeverMisclassifiedAsBrowserInternal()
    {
        var breaker = new CircuitBreaker();
        using var monitor = new GuardMonitor(breaker);

        long selfStartTicks = PhantomWin.Core.Identity.WindowIdentityResolver.GetProcessStartTimeUtcTicks(Environment.ProcessId);
        var m1Target = new WindowIdentity(
            SessionId: 1,
            DesktopName: "Default",
            Pid: 88881,
            ProcessStartTimeUtcTicks: 123456789L,
            Hwnd: 0x357900,
            Generation: 1,
            HostEpoch: 1);

        // 1. M1/M2 会话 (allowTargetProcessInternalFocus: false) 在尾窗期内遇到同 HWND 新会话绝不可被截断
        using IDisposable m1ScopeA = monitor.BeginObservation("op-m1-a", m1Target, allowTargetProcessInternalFocus: false);
        monitor.MarkEnteredTailWindow("op-m1-a");
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        while (System.Diagnostics.Stopwatch.GetTimestamp() == t0)
        {
            Thread.SpinWait(16);
        }

        using IDisposable m1ScopeB = monitor.BeginObservation("op-m1-b", m1Target, allowTargetProcessInternalFocus: false);
        monitor.DispatchFocusChangedForTest(m1Target.Pid, m1Target.Hwnd, "winevent=m1_late_intrusion");

        IReadOnlyList<GuardEventRecord> m1EventsA = await monitor.CompleteObservationAsync("op-m1-a", 0, CancellationToken.None);
        IReadOnlyList<GuardEventRecord> m1EventsB = await monitor.CompleteObservationAsync("op-m1-b", 0, CancellationToken.None);
        Assert.Contains(m1EventsA, e => e.Kind == GuardEventKind.FocusChanged && e.Detail == "winevent=m1_late_intrusion");
        Assert.Contains(m1EventsB, e => e.Kind == GuardEventKind.FocusChanged && e.Detail == "winevent=m1_late_intrusion");

        // 2. Tier3 内部焦点豁免绝不可把刚启动或无关外部进程 (Environment.ProcessId) 误判为浏览器内部焦点，且跨 Generation 不截断
        var tier3Gen1 = new WindowIdentity(1, "Default", Environment.ProcessId, selfStartTicks, 0x468000, Generation: 1, HostEpoch: 1);
        var tier3Gen2 = tier3Gen1 with { Generation = 2 };
        using IDisposable t3Gen1Scope = monitor.BeginObservation("op-t3-gen1", tier3Gen1, allowTargetProcessInternalFocus: true);
        monitor.MarkEnteredTailWindow("op-t3-gen1");
        using IDisposable t3Gen2Scope = monitor.BeginObservation("op-t3-gen2", tier3Gen2, allowTargetProcessInternalFocus: true);

        // 对不同 Generation 的同 HWND 新会话不截断旧 Gen 会话
        monitor.DispatchFocusChangedForTest(Environment.ProcessId, 0x468099, "winevent=gen1_still_observed");
        // 与 target 无关的外部 PID=777771 不得触发 managed_browser_internal_focus 降级
        monitor.DispatchFocusChangedForTest(777771, 0x999111, "winevent=external_focus", recentHumanInput: false);

        IReadOnlyList<GuardEventRecord> gen1Events = await monitor.CompleteObservationAsync("op-t3-gen1", 0, CancellationToken.None);
        _ = await monitor.CompleteObservationAsync("op-t3-gen2", 0, CancellationToken.None);
        Assert.Contains(gen1Events, e => e.Detail?.Contains("winevent=gen1_still_observed", StringComparison.Ordinal) == true);
        GuardEventRecord extFocus = Assert.Single(gen1Events, e => e.Pid == 777771);
        Assert.DoesNotContain("managed_browser_internal_focus", extFocus.Detail ?? string.Empty, StringComparison.Ordinal);

        // 3. Round-5 (R4-P1-01 / P2-06):
        //    - M1/M2 (false) 恢复基线前 200ms 内及之后启动的新进程归因（近期人工输入下不丢弃）；Tier3 (true) 不走该启发式；
        //    - ContentPid 使用自身进程启动时间而非复用 target.ProcessStartTimeUtcTicks。
        var tier3Unrelated = m1Target with { Hwnd = 0x468001 };
        using (IDisposable m1RecentScope = monitor.BeginObservation("op-m1-recent-child", m1Target, allowTargetProcessInternalFocus: false))
        using (IDisposable t3RecentScope = monitor.BeginObservation("op-t3-recent-child", tier3Unrelated, allowTargetProcessInternalFocus: true))
        {
            using var recentProc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "PING.EXE"),
                Arguments = "-n 5 127.0.0.1",
                CreateNoWindow = true,
                UseShellExecute = false
            })!;
            try
            {
                monitor.DispatchFocusChangedForTest(recentProc.Id, 0x777777, "winevent=recent_proc_focus", recentHumanInput: true);
            }
            finally
            {
                try
                {
                    if (!recentProc.HasExited)
                    {
                        recentProc.Kill(entireProcessTree: true);
                        recentProc.WaitForExit(1000);
                    }
                }
                catch
                {
                }
            }

            IReadOnlyList<GuardEventRecord> m1RecentEvents = await monitor.CompleteObservationAsync("op-m1-recent-child", 0, CancellationToken.None);
            IReadOnlyList<GuardEventRecord> t3RecentEvents = await monitor.CompleteObservationAsync("op-t3-recent-child", 0, CancellationToken.None);

            Assert.Contains(m1RecentEvents, e => e.Pid == recentProc.Id && e.Detail == "winevent=recent_proc_focus");
            Assert.DoesNotContain(t3RecentEvents, e => e.Pid == recentProc.Id);
        }

        // ContentPid 启动时间独立解析：主 Pid 过期/不匹配而 ContentPid=当前进程 时仍能正确归属于 ContentPid
        var contentTarget = new WindowIdentity(
            SessionId: 1,
            DesktopName: "Default",
            Pid: 999991,
            ProcessStartTimeUtcTicks: 111111L,
            Hwnd: 0x555500,
            Generation: 1,
            HostEpoch: 1,
            ContentPid: Environment.ProcessId,
            ContentHwnd: 0x555501);
        using IDisposable contentScope = monitor.BeginObservation("op-content-pid", contentTarget, allowTargetProcessInternalFocus: true);
        monitor.DispatchFocusChangedForTest(Environment.ProcessId, 0x555501, "winevent=content_focus");
        IReadOnlyList<GuardEventRecord> contentEvents = await monitor.CompleteObservationAsync("op-content-pid", 0, CancellationToken.None);
        GuardEventRecord contentEv = Assert.Single(contentEvents, e => e.Kind == GuardEventKind.FocusChanged);
        Assert.Contains("managed_browser_internal_focus", contentEv.Detail, StringComparison.Ordinal);

        // 4. Round-6 (Codex P2-02): dwmsEventTime 早于交接截断时刻的迟到 WinEvent 归回旧会话且不误归新会话
        using IDisposable skewOldScope = monitor.BeginObservation("op-skew-old", tier3Gen1, allowTargetProcessInternalFocus: true);
        monitor.MarkEnteredTailWindow("op-skew-old");
        uint preCutoffTick = unchecked((uint)Environment.TickCount - 100);
        using IDisposable skewNewScope = monitor.BeginObservation("op-skew-new", tier3Gen1, allowTargetProcessInternalFocus: true);
        uint postCutoffTick = unchecked((uint)Environment.TickCount + 25);

        monitor.DispatchFocusChangedForTest(Environment.ProcessId, 0x468088, "winevent=late_pre_cutoff", eventTickMs: preCutoffTick);
        monitor.DispatchFocusChangedForTest(Environment.ProcessId, 0x468089, "winevent=post_cutoff", eventTickMs: postCutoffTick);

        IReadOnlyList<GuardEventRecord> skewOldEvents = await monitor.CompleteObservationAsync("op-skew-old", 0, CancellationToken.None);
        IReadOnlyList<GuardEventRecord> skewNewEvents = await monitor.CompleteObservationAsync("op-skew-new", 0, CancellationToken.None);
        Assert.Contains(skewOldEvents, e => e.Detail?.Contains("winevent=late_pre_cutoff", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(skewOldEvents, e => e.Detail?.Contains("winevent=post_cutoff", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(skewNewEvents, e => e.Detail?.Contains("winevent=late_pre_cutoff", StringComparison.Ordinal) == true);
        Assert.Contains(skewNewEvents, e => e.Detail?.Contains("winevent=post_cutoff", StringComparison.Ordinal) == true);

        // 5. Round-6 (Claude P2-04): HasObservedForegroundLeaveInitial 离开初始前台后再切回仍永久锁存
        using IDisposable fgLatchScope = monitor.BeginObservation("op-fg-latch", tier3Gen1, allowTargetProcessInternalFocus: true);
        Assert.False(monitor.TryHasObservedForegroundLeaveInitialForTest("op-fg-latch"));
        monitor.DispatchForegroundChangedForTest(999222, 0x888111, "winevent=fg_left");
        Assert.True(monitor.TryHasObservedForegroundLeaveInitialForTest("op-fg-latch"));
        monitor.DispatchForegroundChangedForTest(tier3Gen1.Pid, tier3Gen1.Hwnd, "winevent=fg_returned");
        Assert.True(monitor.TryHasObservedForegroundLeaveInitialForTest("op-fg-latch"));
        _ = await monitor.CompleteObservationAsync("op-fg-latch", 0, CancellationToken.None);

        // 6. Round-7 (Codex P2-02): dwmsEventTime 与交接截断时刻处于同一毫秒 (deltaMs == 0) 时，必须严格按 Sequence + MonotonicMicroseconds 精确分区
        using IDisposable sameTickOldScope = monitor.BeginObservation("op-sametick-old", tier3Gen1, allowTargetProcessInternalFocus: true);
        monitor.MarkEnteredTailWindow("op-sametick-old");
        monitor.DispatchFocusChangedForTest(Environment.ProcessId, 0x468090, "winevent=ensure_seq_nonzero");
        using IDisposable sameTickNewScope = monitor.BeginObservation("op-sametick-new", tier3Gen1, allowTargetProcessInternalFocus: true);

        Assert.True(monitor.TryGetPredecessorCutoffForTest("op-sametick-new", out uint? sharedTick, out long cutoffSeq, out long cutoffMonoUs));
        Assert.True(sharedTick.HasValue);
        Assert.True(cutoffSeq > 0);
        Assert.True(cutoffMonoUs > 0);

        monitor.DispatchFocusChangedForTest(
            Environment.ProcessId,
            0x468091,
            "winevent=sametick_predecessor",
            eventTickMs: sharedTick,
            sequenceOverride: cutoffSeq,
            monoUsOverride: cutoffMonoUs);
        monitor.DispatchFocusChangedForTest(
            Environment.ProcessId,
            0x468092,
            "winevent=sametick_successor",
            eventTickMs: sharedTick,
            sequenceOverride: cutoffSeq + 1,
            monoUsOverride: cutoffMonoUs + 1);

        IReadOnlyList<GuardEventRecord> sameTickOldEvents = await monitor.CompleteObservationAsync("op-sametick-old", 0, CancellationToken.None);
        IReadOnlyList<GuardEventRecord> sameTickNewEvents = await monitor.CompleteObservationAsync("op-sametick-new", 0, CancellationToken.None);
        Assert.Contains(sameTickOldEvents, e => e.Detail?.Contains("winevent=sametick_predecessor", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(sameTickOldEvents, e => e.Detail?.Contains("winevent=sametick_successor", StringComparison.Ordinal) == true);
        Assert.DoesNotContain(sameTickNewEvents, e => e.Detail?.Contains("winevent=sametick_predecessor", StringComparison.Ordinal) == true);
        Assert.Contains(sameTickNewEvents, e => e.Detail?.Contains("winevent=sametick_successor", StringComparison.Ordinal) == true);

        // 7. Round-8 (Codex P2-2): 并发交接 (_handoffLock) 下 BeginObservation 与 DispatchFocusChangedForTest 严禁出现同一事件双记
        using var concurrentStop = new CancellationTokenSource();
        Task dispatchLoop = Task.Run(() =>
        {
            int seqIdx = 0;
            while (!concurrentStop.IsCancellationRequested)
            {
                monitor.DispatchFocusChangedForTest(Environment.ProcessId, 0x468099, $"winevent=concurrent-{seqIdx++}");
            }
        });

        try
        {
            HashSet<long>? prevSeqs = null;
            for (int round = 0; round < 25; round++)
            {
                string curOp = $"op-conc-{round}";
                IDisposable curScope = monitor.BeginObservation(curOp, tier3Gen1, allowTargetProcessInternalFocus: true);
                monitor.MarkEnteredTailWindow(curOp);
                await Task.Delay(2);

                string nextOp = $"op-conc-next-{round}";
                using IDisposable nextScope = monitor.BeginObservation(nextOp, tier3Gen1, allowTargetProcessInternalFocus: true);
                IReadOnlyList<GuardEventRecord> curEvents = await monitor.CompleteObservationAsync(curOp, 0, CancellationToken.None);
                curScope.Dispose();

                var curSeqs = curEvents.Where(e => e.Detail?.Contains("winevent=concurrent-", StringComparison.Ordinal) == true)
                    .Select(e => e.Sequence)
                    .ToHashSet();
                if (prevSeqs is not null)
                {
                    Assert.False(curSeqs.Overlaps(prevSeqs), "并发交接后相邻两个会话不应重复记录同一条 WinEvent Sequence。");
                }

                IReadOnlyList<GuardEventRecord> nextEvents = await monitor.CompleteObservationAsync(nextOp, 0, CancellationToken.None);
                var nextSeqs = nextEvents.Where(e => e.Detail?.Contains("winevent=concurrent-", StringComparison.Ordinal) == true)
                    .Select(e => e.Sequence)
                    .ToHashSet();
                Assert.False(curSeqs.Overlaps(nextSeqs), "并发交接期旧会话与新会话之间不得出现同一条事件双记。");
                prevSeqs = nextSeqs;
            }
        }
        finally
        {
            concurrentStop.Cancel();
            await dispatchLoop;
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset initialUtcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtcNow;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }
}
