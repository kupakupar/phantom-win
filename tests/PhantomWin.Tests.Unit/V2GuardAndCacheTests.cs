using System.IO;
using System.Text.Json;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using PhantomWin.Guard;
using PhantomWin.Host.Tools;
using PhantomWin.Policy;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed class V2GuardAndCacheTests : IDisposable
{
    private readonly string _tempDir;

    public V2GuardAndCacheTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"PhantomWin.V2Unit.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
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

    private static string FindCapabilitiesJsonPath()
    {
        string repoRoot = TestRepoLocator.FindRepoRoot();
        string path = Path.Combine(repoRoot, "src", "PhantomWin.Guard", "capabilities.json");
        Assert.True(File.Exists(path), $"找不到 capabilities.json: {path}");
        return path;
    }

    [Fact]
    public void LearnedStore_ControlSignatureScoped_DoesNotPoisonOtherControlsOnSameExe()
    {
        string storePath = Path.Combine(_tempDir, "learned-v2.json");
        string capPath = FindCapabilitiesJsonPath();

        var store = new LearnedStore(storePath);
        var table = new AdmissionTable(capPath, store);

        var launchKey = new AdmissionKey(
            WindowFramework.Wpf,
            "Button",
            ActionKind.Invoke,
            WindowVisualState.Occluded,
            "Launcher.exe",
            "1.0.0",
            "aid:LaunchBtn");

        var otherKey = launchKey with { ControlSignature = "aid:OtherBtn" };
        var genericKey = launchKey with { ControlSignature = null };

        table.RecordLearnedUnsafe(launchKey, "foreground window switched on LaunchBtn");

        // 1. 仅限目标控件被标记 Rejected，同 exe 同版本的其他控件保持 Admitted
        Assert.Equal(AdmissionState.Rejected, table.Check(launchKey));
        Assert.Equal(AdmissionState.Admitted, table.Check(otherKey));
        Assert.Equal(AdmissionState.Admitted, table.Check(genericKey));

        // 2. GetWindowCapabilities 保留通用 Admitted 槽位，同时单独呈现控件级 learned 槽位
        IReadOnlyList<AdmissionEntry> caps = table.GetWindowCapabilities(WindowFramework.Wpf, "Launcher.exe", "1.0.0");
        Assert.Contains(caps, e =>
            e.Key.ControlType == "Button" &&
            e.Key.Action == ActionKind.Invoke &&
            e.Key.WindowState == WindowVisualState.Occluded &&
            e.Key.ControlSignature is null &&
            e.State == AdmissionState.Admitted);
        Assert.Contains(caps, e =>
            e.Key.ControlType == "Button" &&
            e.Key.Action == ActionKind.Invoke &&
            e.Key.WindowState == WindowVisualState.Occluded &&
            string.Equals(e.Key.ControlSignature, "aid:LaunchBtn", StringComparison.OrdinalIgnoreCase) &&
            e.State == AdmissionState.Rejected &&
            e.Source == "learned");

        // 3. Remove 仅清理指定 ControlSignature 且持久化生效
        Assert.True(store.Remove(launchKey));
        var reloadedTable = new AdmissionTable(capPath, new LearnedStore(storePath));
        Assert.Equal(AdmissionState.Admitted, reloadedTable.Check(launchKey));

        // 4. 旧格式（ControlSignature == null）仍作为整控件类型兜底拦截两个具体控件
        var storeLegacy = new LearnedStore(Path.Combine(_tempDir, "learned-legacy.json"));
        var tableLegacy = new AdmissionTable(capPath, storeLegacy);
        tableLegacy.RecordLearnedUnsafe(genericKey, "legacy whole-control unsafe");
        Assert.Equal(AdmissionState.Rejected, tableLegacy.Check(launchKey));
        Assert.Equal(AdmissionState.Rejected, tableLegacy.Check(otherKey));
    }

    [Fact]
    public void PolicyEngine_AllowBackgroundClick_StrictestMergeAndDeniedDefaultsFalse()
    {
        string policyPath = Path.Combine(_tempDir, "bgclick-policy.json");

        static void WriteDoc(string path, params PolicyRule[] rules)
        {
            var doc = new PolicyDocument { SchemaVersion = "1.0", Rules = rules };
            File.WriteAllText(path, JsonSerializer.Serialize(doc, PolicyJsonContext.Default.PolicyDocument));
        }

        // 1. 默认未配置 -> false
        WriteDoc(policyPath);
        var engine = new PolicyEngine(policyPath);
        Assert.False(engine.IsBackgroundClickAllowed(@"C:\Apps\Alpha.exe", "Alpha.exe"));

        // 2. 单条 ReadWrite + AllowBackgroundClick=true -> true；同 exe 仅 Denied 规则即使设置 AllowBackgroundClick=true 仍恒为 false
        WriteDoc(
            policyPath,
            new PolicyRule
            {
                ExeName = "Alpha.exe",
                Scope = AuthorizationScope.ReadWrite,
                AllowCapture = true,
                AllowBackgroundClick = true,
                Priority = 100
            },
            new PolicyRule
            {
                ExeName = "DeniedApp.exe",
                Scope = AuthorizationScope.Denied,
                AllowBackgroundClick = true,
                Priority = 100
            },
            new PolicyRule
            {
                ExeName = "DefaultApp.exe",
                Scope = AuthorizationScope.ReadWrite,
                AllowCapture = true,
                Priority = 100
            });
        File.SetLastWriteTimeUtc(policyPath, DateTime.UtcNow.AddSeconds(1));

        Assert.True(engine.IsBackgroundClickAllowed(@"C:\Apps\Alpha.exe", "Alpha.exe"));
        Assert.False(engine.IsBackgroundClickAllowed(@"C:\Apps\DeniedApp.exe", "DeniedApp.exe"));
        Assert.False(engine.IsBackgroundClickAllowed(@"C:\Apps\DefaultApp.exe", "DefaultApp.exe"));

        // 3. 同优先级多条规则冲突：严格最小权限合并（AllowBackgroundClick 按 &= 取交集）
        WriteDoc(
            policyPath,
            new PolicyRule
            {
                ExeName = "Alpha.exe",
                Scope = AuthorizationScope.ReadWrite,
                AllowCapture = true,
                AllowBackgroundClick = true,
                Priority = 100
            },
            new PolicyRule
            {
                ExePathPattern = @"C:\Apps\Alpha.exe",
                Scope = AuthorizationScope.ReadWrite,
                AllowCapture = true,
                AllowBackgroundClick = false,
                Priority = 100
            });
        File.SetLastWriteTimeUtc(policyPath, DateTime.UtcNow.AddSeconds(2));

        Assert.False(engine.IsBackgroundClickAllowed(@"C:\Apps\Alpha.exe", "Alpha.exe"));
    }

    [Fact]
    public void ProcessMetadataCache_CachesByPidAndStartTicks_OnlyPositiveValues()
    {
        const int pidA = 910_001;
        const long ticksA = 638_000_000_000_000_001L;
        const long ticksB = 638_000_000_000_000_002L;

        // 空值/Unknown/未枚举模块绝不落入正缓存
        ProcessMetadataCache.StoreExePath(pidA, ticksA, string.Empty);
        ProcessMetadataCache.StoreExeVersion(pidA, ticksA, @"C:\Apps\Fake.exe", " ");
        ProcessMetadataCache.StoreIntegrityLevel(pidA, ticksA, IntegrityLevel.Unknown);
        ProcessMetadataCache.StoreModules(pidA, ticksA, ["user32.dll"], modulesEnumerated: false);

        Assert.False(ProcessMetadataCache.TryGetExePath(pidA, ticksA, out _));
        Assert.False(ProcessMetadataCache.TryGetExeVersion(pidA, ticksA, @"C:\Apps\Fake.exe", out _));
        Assert.False(ProcessMetadataCache.TryGetIntegrityLevel(pidA, ticksA, out _));
        Assert.False(ProcessMetadataCache.TryGetModules(pidA, ticksA, out _));

        // 写入有效元数据后应精确命中，且按 (Pid, StartTicks) 与路径隔离
        ProcessMetadataCache.StoreExePath(pidA, ticksA, @"C:\Apps\Launcher.exe");
        ProcessMetadataCache.StoreExeVersion(pidA, ticksA, @"C:\Apps\Launcher.exe", "1.2.3.4");
        ProcessMetadataCache.StoreIntegrityLevel(pidA, ticksA, IntegrityLevel.Medium);
        ProcessMetadataCache.StoreModules(pidA, ticksA, ["PresentationCore.dll", "libcef.dll"], modulesEnumerated: true);

        Assert.True(ProcessMetadataCache.TryGetExePath(pidA, ticksA, out string? pathA));
        Assert.Equal(@"C:\Apps\Launcher.exe", pathA);
        Assert.True(ProcessMetadataCache.TryGetExeVersion(pidA, ticksA, @"C:\Apps\Launcher.exe", out string? verA));
        Assert.Equal("1.2.3.4", verA);
        Assert.False(ProcessMetadataCache.TryGetExeVersion(pidA, ticksA, @"C:\Apps\Other.exe", out _));
        Assert.True(ProcessMetadataCache.TryGetIntegrityLevel(pidA, ticksA, out IntegrityLevel ilA));
        Assert.Equal(IntegrityLevel.Medium, ilA);
        Assert.True(ProcessMetadataCache.TryGetModules(pidA, ticksA, out IReadOnlySet<string> modsA));
        Assert.Contains("LIBCEF.DLL", modsA);

        // PID 复用（不同 StartTicks）绝不可串台
        Assert.False(ProcessMetadataCache.TryGetExePath(pidA, ticksB, out _));
        Assert.False(ProcessMetadataCache.TryGetIntegrityLevel(pidA, ticksB, out _));
        Assert.False(ProcessMetadataCache.TryGetModules(pidA, ticksB, out _));
    }

    [Fact]
    public void ClassifyGuardEvents_DistinguishesAppSpawnedTopLevelWindow_FromInPlaceFocusStealing()
    {
        var now = DateTimeOffset.UtcNow;
        var target = new WindowIdentity(
            SessionId: 1,
            DesktopName: "Default",
            Pid: 4000,
            ProcessStartTimeUtcTicks: 123456L,
            Hwnd: 1000L,
            Generation: 1L,
            HostEpoch: 1);

        var preExisting = new HashSet<long> { 1000L, 1500L };
        static long IdentityRoot(long hwnd) => hwnd;
        static bool DescendantCheck(int parentPid, long parentTicks, int candidatePid) =>
            candidatePid is 4000 or 4001;

        static GuardEventRecord MakeEvent(long seq, GuardEventKind kind, int pid, long hwnd, string detail = "") =>
            new(
                Sequence: seq,
                TimestampUtc: DateTimeOffset.UtcNow,
                MonotonicMicroseconds: seq * 1000,
                Kind: kind,
                Pid: pid,
                Hwnd: hwnd,
                ProcessName: pid == 4000 ? "Launcher.exe" : "ChildGame.exe",
                CursorX: 10,
                CursorY: 10,
                HCursor: 1,
                Detail: detail);

        // A. 同进程及子进程自行弹出新顶层窗口（Hwnd 2000 / 2005 不在 preExisting 且 != target.Hwnd），连带 SentinelDeactivated 不应计为焦点偷窃违规
        var appSpawnedBatch = new GuardEventRecord[]
        {
            MakeEvent(1, GuardEventKind.ForegroundChanged, 4000, 2000, "winevent=foreground"),
            MakeEvent(2, GuardEventKind.FocusChanged, 4001, 2005, "winevent=child_window_focus"),
            MakeEvent(3, GuardEventKind.SentinelDeactivated, 9999, 500, "sentinel_lost_fg")
        };

        GuardClassification clsA = GuardEventClassifier.ClassifyGuardEvents(
            appSpawnedBatch,
            target,
            preExisting,
            IdentityRoot,
            DescendantCheck);

        Assert.Empty(clsA.RealViolations);
        Assert.Equal(3, clsA.AppSpawnedEvents.Count);
        Assert.Empty(clsA.Suspects);

        // B. 目标自身原地窗口 (1000) 或操作前已存在的兄弟窗口 (1500) 抢走前景，必须判为真违规
        var inPlaceBatch = new GuardEventRecord[]
        {
            MakeEvent(4, GuardEventKind.ForegroundChanged, 4000, 1000, "winevent=in_place_fg"),
            MakeEvent(5, GuardEventKind.SentinelDeactivated, 9999, 500, "sentinel_lost_fg")
        };

        GuardClassification clsB = GuardEventClassifier.ClassifyGuardEvents(
            inPlaceBatch,
            target,
            preExisting,
            IdentityRoot,
            DescendantCheck);

        Assert.Equal(2, clsB.RealViolations.Count);
        Assert.Empty(clsB.AppSpawnedEvents);

        // C. 混合场景：同时出现新窗口与无关外部进程违规，SentinelDeactivated 仍归入 RealViolations
        var mixedBatch = new GuardEventRecord[]
        {
            MakeEvent(6, GuardEventKind.ForegroundChanged, 4000, 2000, "winevent=spawn"),
            MakeEvent(7, GuardEventKind.ForegroundChanged, 8888, 7000, "winevent=unrelated"),
            MakeEvent(8, GuardEventKind.SentinelDeactivated, 9999, 500, "sentinel_lost_fg")
        };

        GuardClassification clsC = GuardEventClassifier.ClassifyGuardEvents(
            mixedBatch,
            target,
            preExisting,
            IdentityRoot,
            DescendantCheck);

        Assert.Equal(2, clsC.RealViolations.Count);
        Assert.Single(clsC.AppSpawnedEvents);

        // D. 光标异动（无人类硬件输入）、剪贴板污染与 suspect 事件分类正确
        var miscBatch = new GuardEventRecord[]
        {
            MakeEvent(9, GuardEventKind.CursorMoved, 4000, 1000),
            MakeEvent(10, GuardEventKind.ClipboardUpdated, 4000, 1000),
            MakeEvent(11, GuardEventKind.FocusChanged, 4000, 1000, "severity=suspect;managed_browser_internal_focus")
        };

        GuardClassification clsD = GuardEventClassifier.ClassifyGuardEvents(
            miscBatch,
            target,
            preExisting,
            IdentityRoot,
            DescendantCheck);

        Assert.Equal(2, clsD.RealViolations.Count);
        Assert.Single(clsD.Suspects);
        Assert.Empty(clsD.AppSpawnedEvents);
        _ = now;
    }

    [Fact]
    public void ConfirmTokenStore_CrossSnapshotFingerprintMatch_AllowsSameElementAcrossSnapshots_RejectsDifferentElementOrEpoch()
    {
        var store = new ConfirmTokenStore();
        var wref = new WindowRef("w_flow_1");
        var snap1Ref = new ElementRef(1, 5);
        var snap2Ref = new ElementRef(2, 5);

        string token = store.IssueToken(
            wref,
            snap1Ref,
            ActionKind.Invoke,
            "删除",
            windowGeneration: 10,
            workerEpoch: 3,
            targetFingerprintHash: "fp_delete_hash",
            actionParametersHash: "params_invoke");

        // 1. 默认严格模式下，跨快照 ElementRef 变更必须被拒收（保持直接 act() 的强绑定约束）
        Assert.False(store.TryConsumeToken(
            token,
            wref,
            snap2Ref,
            ActionKind.Invoke,
            "删除",
            windowGeneration: 10,
            workerEpoch: 3,
            targetFingerprintHash: "fp_delete_hash",
            actionParametersHash: "params_invoke",
            out string? strictReason,
            allowCrossSnapshotFingerprintMatch: false));
        Assert.NotNull(strictReason);

        // 2. 开启 allowCrossSnapshotFingerprintMatch 时，不同指纹或不同 WorkerEpoch 仍必须被拒收
        Assert.False(store.TryConsumeToken(
            token,
            wref,
            snap2Ref,
            ActionKind.Invoke,
            "删除",
            windowGeneration: 10,
            workerEpoch: 3,
            targetFingerprintHash: "fp_other_button",
            actionParametersHash: "params_invoke",
            out _,
            allowCrossSnapshotFingerprintMatch: true));

        Assert.False(store.TryConsumeToken(
            token,
            wref,
            snap2Ref,
            ActionKind.Invoke,
            "删除",
            windowGeneration: 10,
            workerEpoch: 4,
            targetFingerprintHash: "fp_delete_hash",
            actionParametersHash: "params_invoke",
            out _,
            allowCrossSnapshotFingerprintMatch: true));

        // 3. 同一窗口、同一动作、同指纹与同代际的跨快照调用可成功单次消费，并立即防重放
        Assert.True(store.TryConsumeToken(
            token,
            wref,
            snap2Ref,
            ActionKind.Invoke,
            "删除",
            windowGeneration: 10,
            workerEpoch: 3,
            targetFingerprintHash: "fp_delete_hash",
            actionParametersHash: "params_invoke",
            out string? okErr,
            allowCrossSnapshotFingerprintMatch: true), okErr);

        Assert.False(store.TryConsumeToken(
            token,
            wref,
            snap2Ref,
            ActionKind.Invoke,
            "删除",
            windowGeneration: 10,
            workerEpoch: 3,
            targetFingerprintHash: "fp_delete_hash",
            actionParametersHash: "params_invoke",
            out _,
            allowCrossSnapshotFingerprintMatch: true));
    }
}
