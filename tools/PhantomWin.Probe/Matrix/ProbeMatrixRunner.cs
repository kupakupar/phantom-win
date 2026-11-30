using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Geometry;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.StationsAndDesktops;

namespace PhantomWin.Probe.Matrix;

internal static class ProbeMatrixRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static int RunMatrix(string[] args)
    {
        string outDir = "artifacts/probes";
        string? selfContainedExe = null;
        bool skipSelfContainedPublish = false;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--out" when i + 1 < args.Length:
                    outDir = args[++i];
                    break;
                case "--self-contained-exe" when i + 1 < args.Length:
                    selfContainedExe = args[++i];
                    break;
                case "--skip-self-contained-publish":
                    skipSelfContainedPublish = true;
                    break;
            }
        }

        string repoRoot = ProbePathLocator.FindRepoRoot();
        string fullOutDir = Path.IsPathRooted(outDir) ? outDir : Path.Combine(repoRoot, outDir);
        string workTmpDir = Path.Combine(repoRoot, "artifacts", "tmp", "probe-work");
        Directory.CreateDirectory(fullOutDir);
        Directory.CreateDirectory(workTmpDir);

        string currentDesktop = GetCurrentDesktopName();
        int currentSessionId = Process.GetCurrentProcess().SessionId;
        bool isInteractiveDefaultDesktop = string.Equals(currentDesktop, "Default", StringComparison.OrdinalIgnoreCase);

        ProbeEnvironmentInfo envInfo = CollectEnvironmentInfo(currentSessionId, currentDesktop);
        List<AdmissionEntry> admissions = [];
        List<ProbeResultEntry> probes = [];

        Console.WriteLine($"[Matrix] OS={envInfo.OsBuildFull} Session={currentSessionId} Desktop={currentDesktop} InteractiveDefault={isInteractiveDefaultDesktop}");

        // P-01 & P-02
        (ProbeResultEntry p01, List<AdmissionEntry> p01Admissions) = RunP01(workTmpDir, isInteractiveDefaultDesktop);
        probes.Add(p01);
        admissions.AddRange(p01Admissions);

        probes.Add(RunP02(workTmpDir));
        probes.Add(RunP03(currentDesktop));
        probes.Add(RunP04(workTmpDir));
        probes.Add(RunP05(workTmpDir));

        (ProbeResultEntry p06, byte[]? canvasBgra, int canvasW, int canvasH) = RunP06(workTmpDir);
        probes.Add(p06);

        probes.Add(RunP07(workTmpDir));
        probes.Add(RunP08(repoRoot, fullOutDir, workTmpDir, selfContainedExe, skipSelfContainedPublish, canvasBgra, canvasW, canvasH));
        probes.Add(RunP09(currentDesktop));
        probes.AddRange(RunP10(workTmpDir, isInteractiveDefaultDesktop));

        var doc = new CapabilityMatrixDocument(
            SchemaVersion: "1.0",
            Environment: envInfo,
            Capabilities: admissions,
            Probes: probes);

        string json = JsonSerializer.Serialize(doc, PhantomWinJsonContext.Default.CapabilityMatrixDocument);
        string matrixJsonPath = Path.Combine(fullOutDir, "matrix-report.json");
        File.WriteAllText(matrixJsonPath, json, Utf8NoBom);

        string guardDir = Path.Combine(repoRoot, "src", "PhantomWin.Guard");
        Directory.CreateDirectory(guardDir);
        string guardCapsPath = Path.Combine(guardDir, "capabilities.json");
        File.WriteAllText(guardCapsPath, json, Utf8NoBom);

        string mdPath = Path.Combine(repoRoot, "docs", "capability-matrix-26100.md");
        WriteMarkdownReport(mdPath, doc, currentDesktop, isInteractiveDefaultDesktop);

        Console.WriteLine($"[Matrix] 产出已写入: {matrixJsonPath}, {guardCapsPath}, {mdPath}");
        return 0;
    }

    public static int VerifyGate(string[] args)
    {
        string milestone = "M0";
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--milestone")
            {
                milestone = args[i + 1];
            }
        }

        if (!string.Equals(milestone, "M0", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"暂不支持里程碑 '{milestone}' 的 verify-gate。");
            return 2;
        }

        string repoRoot = ProbePathLocator.FindRepoRoot();
        string matrixPath = Path.Combine(repoRoot, "artifacts", "probes", "matrix-report.json");
        string capsPath = Path.Combine(repoRoot, "src", "PhantomWin.Guard", "capabilities.json");

        CapabilityMatrixDocument matrixDoc = LoadAndValidateMatrixDoc(matrixPath, "matrix-report.json");
        _ = LoadAndValidateMatrixDoc(capsPath, "capabilities.json");

        for (int i = 1; i <= 9; i++)
        {
            string id = $"P-{i:D2}";
            ProbeResultEntry[] matched = matrixDoc.Probes
                .Where(p => p.ProbeId.Equals(id, StringComparison.OrdinalIgnoreCase) || p.ProbeId.StartsWith(id + "-", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (matched.Length == 0)
            {
                throw new InvalidOperationException($"matrix-report.json 缺少探针 {id}");
            }

            foreach (ProbeResultEntry entry in matched)
            {
                if (string.IsNullOrWhiteSpace(entry.Status) ||
                    entry.Status.Any(char.IsWhiteSpace) ||
                    entry.Status.Equals("TBD", StringComparison.OrdinalIgnoreCase) ||
                    entry.Status.Equals("TODO", StringComparison.OrdinalIgnoreCase) ||
                    entry.Status.Equals("PENDING", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"探针 {entry.ProbeId} 状态无效: '{entry.Status}'");
                }
            }
        }

        foreach (string requiredPassId in new[] { "P-01", "P-02", "P-04", "P-05", "P-06", "P-08" })
        {
            ProbeResultEntry? req = matrixDoc.Probes.FirstOrDefault(p => p.ProbeId.Equals(requiredPassId, StringComparison.OrdinalIgnoreCase));
            if (req is null || !req.Status.Equals("PASS", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"探针 {requiredPassId} 未达到 PASS: Status={req?.Status ?? "MISSING"} ({req?.Summary})");
            }
        }

        ProbeResultEntry[] p10s = matrixDoc.Probes
            .Where(p => p.ProbeId.Equals("P-10", StringComparison.OrdinalIgnoreCase) || p.ProbeId.StartsWith("P-10-", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (p10s.Length < 3)
        {
            throw new InvalidOperationException($"P-10 阴性对照条目不足 3 项（实际 {p10s.Length} 项）。");
        }

        foreach (ProbeResultEntry entry in p10s)
        {
            if (!entry.Status.Equals("PASS", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"P-10 阴性对照未通过: {entry.ProbeId} Status={entry.Status} Summary={entry.Summary}");
            }
        }

        Console.WriteLine($"[verify-gate] M0 强类型契约校验全部通过（Probes={matrixDoc.Probes.Count}, Capabilities={matrixDoc.Capabilities.Count}）。");
        return 0;
    }

    private static CapabilityMatrixDocument LoadAndValidateMatrixDoc(string path, string label)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"缺少门禁文件 ({label}): {path}");
        }

        string json = File.ReadAllText(path, Utf8NoBom);
        CapabilityMatrixDocument? doc = JsonSerializer.Deserialize(json, PhantomWinJsonContext.Default.CapabilityMatrixDocument);
        if (doc is null || doc.Environment is null || doc.Capabilities is null || doc.Probes is null || doc.Probes.Count == 0)
        {
            throw new InvalidOperationException($"门禁文件反序列化结构不完整 ({label}): {path}");
        }

        return doc;
    }

    private static (ProbeResultEntry Probe, List<AdmissionEntry> Admissions) RunP01(string workRoot, bool isInteractiveDefaultDesktop)
    {
        var sw = Stopwatch.StartNew();
        var admissions = new List<AdmissionEntry>();
        var details = new Dictionary<string, string>();
        string[] fixtures = ["Win32Raw", "WinForms", "Wpf"];
        WindowVisualState[] states = [WindowVisualState.Occluded, WindowVisualState.Minimized];
        ActionKind[] actions = [ActionKind.Invoke, ActionKind.SetText, ActionKind.Toggle, ActionKind.Select, ActionKind.Expand, ActionKind.Scroll];

        using var uia = new UiaProbeClient();
        int totalCells = 0;
        int okCells = 0;
        int rejectedCells = 0;
        int hardwareTainted = 0;

        foreach (string fxName in fixtures)
        {
            WindowFramework fw = fxName switch
            {
                "Win32Raw" => WindowFramework.Win32Raw,
                "WinForms" => WindowFramework.WinForms,
                "Wpf" => WindowFramework.Wpf,
                _ => WindowFramework.Unknown
            };

            foreach (WindowVisualState state in states)
            {
                string cellDir = Path.Combine(workRoot, "P-01", $"{fxName}_{state}");
                string witnessLog = Path.Combine(cellDir, "witness.jsonl");

                using ManagedProcessSession? sentinel = state == WindowVisualState.Occluded
                    ? ManagedProcessSession.StartFixture("Sentinel", Path.Combine(cellDir, "sentinel"), $"Sentinel-{fxName}", bounds: "60,60,960,720", captureEvents: true)
                    : null;
                _ = sentinel?.WaitForReady();

                string stateArg = state == WindowVisualState.Minimized ? "minimized" : "normal";
                using ManagedProcessSession target = ManagedProcessSession.StartFixture(fxName, Path.Combine(cellDir, "target"), $"Target-{fxName}-{state}", state: stateArg, bounds: "100,100,800,600");
                ReadyFilePayload targetReady = target.WaitForReady();

                // 等待窗口创建期激活事件完全沉淀后再挂载见证器
                Thread.Sleep(250);

                using ManagedProcessSession witness = ManagedProcessSession.StartWitness(cellDir, witnessLog, heartbeatMs: 25, tailMs: 1200);
                Thread.Sleep(150);

                var actionWindows = new List<(ActionKind Action, UiaPatternProbeOutcome Outcome, bool SentinelDeactivated, long StartUs, long EndUs)>();
                foreach (ActionKind action in actions)
                {
                    totalCells++;
                    long startUs = GetMonotonicMicroseconds();
                    int sentinelDeactivationsBefore = ManagedProcessSession.ReadSentinelEvents(sentinel?.EventsFile).Count;
                    UiaPatternProbeOutcome outcome = uia.ExecuteFixturePattern(targetReady.Hwnd, action);
                    Thread.Sleep(120);
                    int sentinelDeactivationsAfter = ManagedProcessSession.ReadSentinelEvents(sentinel?.EventsFile).Count;
                    long endUs = GetMonotonicMicroseconds();
                    bool sentinelDeactivated = sentinelDeactivationsAfter > sentinelDeactivationsBefore;
                    actionWindows.Add((action, outcome, sentinelDeactivated, startUs, endUs));
                }

                witness.RequestStopAndWait();
                List<GuardEventRecord> witnessEvents = ManagedProcessSession.ReadWitnessEvents(witnessLog);
                if (witnessEvents.Any(e => e.Kind == GuardEventKind.HardwareInputDetected))
                {
                    hardwareTainted++;
                }

                for (int idx = 0; idx < actionWindows.Count; idx++)
                {
                    var (action, outcome, sentinelDeactivated, startUs, endUs) = actionWindows[idx];
                    long sliceEndUs = idx + 1 < actionWindows.Count ? actionWindows[idx + 1].StartUs : long.MaxValue;
                    List<GuardEventRecord> sliceEvents = witnessEvents
                        .Where(e => e.MonotonicMicroseconds >= startUs && e.MonotonicMicroseconds < sliceEndUs)
                        .ToList();

                    int sliceFg = sliceEvents.Count(e => e.Kind == GuardEventKind.ForegroundChanged);
                    int sliceFocus = sliceEvents.Count(e => e.Kind == GuardEventKind.FocusChanged);
                    int sliceCursor = sliceEvents.Count(e => e.Kind is GuardEventKind.CursorMoved or GuardEventKind.CursorShapeChanged);
                    int sliceClip = sliceEvents.Count(e => e.Kind == GuardEventKind.ClipboardUpdated);
                    bool anyGuardViolation = sentinelDeactivated || sliceFg > 0 || sliceFocus > 0 || sliceCursor > 0 || sliceClip > 0;

                    string keyLabel = $"{fxName}/{state}/{action}";
                    if (!outcome.Supported)
                    {
                        admissions.Add(new AdmissionEntry(
                            new AdmissionKey(fw, ControlTypeForAction(action), action, state),
                            AdmissionState.Rejected,
                            "P-01",
                            DateTimeOffset.UtcNow,
                            $"控件/Pattern 不支持: {outcome.Detail}"));
                        details[keyLabel] = $"UNSUPPORTED ({outcome.Detail})";
                        rejectedCells++;
                    }
                    else if (!outcome.Success || anyGuardViolation)
                    {
                        admissions.Add(new AdmissionEntry(
                            new AdmissionKey(fw, ControlTypeForAction(action), action, state),
                            AdmissionState.Rejected,
                            "P-01",
                            DateTimeOffset.UtcNow,
                            $"副作用或失败: fg={sliceFg}, focus={sliceFocus}, cursor={sliceCursor}, clip={sliceClip}, sentinel={sentinelDeactivated}; {outcome.Detail}"));
                        details[keyLabel] = $"REJECTED(fg={sliceFg},focus={sliceFocus},cursor={sliceCursor},sentinel={sentinelDeactivated}) {outcome.Detail}";
                        rejectedCells++;
                    }
                    else
                    {
                        AdmissionState admState = isInteractiveDefaultDesktop ? AdmissionState.Admitted : AdmissionState.Unverified;
                        string note = isInteractiveDefaultDesktop
                            ? $"Default 桌面零侵入通过 ({outcome.DurationMs:F1}ms, 0 fg/focus/cursor/clip): {outcome.Detail}"
                            : $"exebox 隔离桌面下语义与局部 Guard 零事件通过 ({outcome.DurationMs:F1}ms): {outcome.Detail}；待 Default 桌面核验全局前台";
                        admissions.Add(new AdmissionEntry(
                            new AdmissionKey(fw, ControlTypeForAction(action), action, state),
                            admState,
                            "P-01",
                            DateTimeOffset.UtcNow,
                            note));
                        details[keyLabel] = $"OK({outcome.DurationMs:F1}ms, fg=0, focus=0) {outcome.Detail}";
                        okCells++;
                    }
                }

                int fgEvents = witnessEvents.Count(e => e.Kind == GuardEventKind.ForegroundChanged);
                int focusEvents = witnessEvents.Count(e => e.Kind == GuardEventKind.FocusChanged);
                int cursorMoved = witnessEvents.Count(e => e.Kind is GuardEventKind.CursorMoved or GuardEventKind.CursorShapeChanged);
                int clipEvents = witnessEvents.Count(e => e.Kind == GuardEventKind.ClipboardUpdated);
                details[$"Witness/{fxName}/{state}"] = $"events={witnessEvents.Count}, fg={fgEvents}, focus={focusEvents}, cursor={cursorMoved}, clip={clipEvents}, sentinelEvents={ManagedProcessSession.ReadSentinelEvents(sentinel?.EventsFile).Count}";
            }
        }

        sw.Stop();
        string status = hardwareTainted > 0 ? "TAINTED" : "PASS";
        string summary = $"完成 {totalCells} 格探测：语义成功 {okCells}，不支持/失败 {rejectedCells}，硬件输入污染 {hardwareTainted}（交互Default={isInteractiveDefaultDesktop}）";
        return (new ProbeResultEntry("P-01", "多框架×Pattern×状态焦点副作用矩阵", status, summary, sw.Elapsed.TotalMilliseconds, details), admissions);
    }

    private static ProbeResultEntry RunP02(string workRoot)
    {
        var sw = Stopwatch.StartNew();
        var details = new Dictionary<string, string>();
        using var uia = new UiaProbeClient();
        int passed = 0;
        int total = 0;

        foreach (string fxName in new[] { "Win32Raw", "WinForms", "Wpf" })
        {
            foreach (string state in new[] { "minimized", "offscreen" })
            {
                total++;
                string dir = Path.Combine(workRoot, "P-02", $"{fxName}_{state}");
                using ManagedProcessSession fx = ManagedProcessSession.StartFixture(fxName, dir, $"P02-{fxName}-{state}", state: state, bounds: "120,120,760,540");
                ReadyFilePayload ready = fx.WaitForReady();
                UiaTreeProbeOutcome before = uia.InspectTree(ready.Hwnd);
                UiaPatternProbeOutcome invokeRes = uia.ExecuteFixturePattern(ready.Hwnd, ActionKind.Invoke);
                UiaTreeProbeOutcome after = uia.InspectTree(ready.Hwnd);

                bool updated = before.Success && after.Success && before.NodeCount > 0 && after.CountLabelText == "count:1";
                if (updated)
                {
                    passed++;
                }

                details[$"{fxName}/{state}"] = $"treeOk={before.Success}/{after.Success}, nodes={before.NodeCount}, invokeOk={invokeRes.Success}, before='{before.CountLabelText}', after='{after.CountLabelText}'";
            }
        }

        sw.Stop();
        string status = passed == total ? "PASS" : "PARTIAL";
        return new ProbeResultEntry("P-02", "最小化与离屏状态下 UIA 树可读与更新探测", status, $"{passed}/{total} 格在最小化/离屏状态下保持 UIA 树可读并反映状态更新", sw.Elapsed.TotalMilliseconds, details);
    }

    private static ProbeResultEntry RunP03(string currentDesktop)
    {
        var sw = Stopwatch.StartNew();
        var details = new Dictionary<string, string>();
        IReadOnlyList<long> hwnds = WindowIdentityResolver.EnumerateTopLevelWindows();
        using var uia = new UiaProbeClient();

        string[] targets = ["notepad", "CalculatorApp", "msedge"];
        int found = 0;

        foreach (string procTarget in targets)
        {
            long matchedHwnd = 0;
            foreach (long h in hwnds)
            {
                WindowIdentity? id = WindowIdentityResolver.ResolveIdentity(h, 1, 1);
                if (id is null)
                {
                    continue;
                }

                int checkPid = id.ContentPid > 0 ? id.ContentPid : id.Pid;
                try
                {
                    using Process p = Process.GetProcessById(checkPid);
                    if (p.ProcessName.Equals(procTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        matchedHwnd = h;
                        break;
                    }
                }
                catch
                {
                }
            }

            if (matchedHwnd == 0)
            {
                details[procTarget] = $"NOT_PRESENT (Desktop={currentDesktop}, VisibleTopLevel={hwnds.Count})";
            }
            else
            {
                found++;
                UiaTreeProbeOutcome tree = uia.InspectTree(matchedHwnd);
                WindowFramework fw = WindowIdentityResolver.DetectFramework(matchedHwnd, 0, string.Empty);
                details[procTarget] = $"hwnd=0x{matchedHwnd:X}, framework={fw}, treeOk={tree.Success}, nodes={tree.NodeCount}, ms={tree.DurationMs:F1}";
            }
        }

        sw.Stop();
        string status = found > 0 ? "PASS" : "NOT_PRESENT";
        string summary = found > 0
            ? $"发现并只读探测 {found}/3 个系统目标"
            : $"当前桌面 ({currentDesktop}) 未枚举到记事本/计算器/Edge（隔离桌面无法跨桌面见 Default 系统窗口）";
        return new ProbeResultEntry("P-03", "系统靶（记事本/计算器UWP/Edge）只读树探测", status, summary, sw.Elapsed.TotalMilliseconds, details);
    }

    private static ProbeResultEntry RunP04(string workRoot)
    {
        var sw = Stopwatch.StartNew();
        string dir = Path.Combine(workRoot, "P-04");
        using ManagedProcessSession fx = ManagedProcessSession.StartFixture(
            "Win32Raw",
            dir,
            "P04-Recreate",
            behavior: "recreate-window",
            autoTrigger: true);

        ReadyFilePayload initial = fx.WaitForReady();
        WindowIdentity? id1 = WindowIdentityResolver.ResolveIdentity(initial.Hwnd, 1, 1);

        long newHwnd = 0;
        var waitSw = Stopwatch.StartNew();
        while (waitSw.ElapsedMilliseconds < 5000)
        {
            ReadyFilePayload? current = fx.TryReadCurrentReady();
            if (current is not null && current.Hwnd != 0 && current.Hwnd != initial.Hwnd)
            {
                newHwnd = current.Hwnd;
                break;
            }

            Thread.Sleep(40);
        }

        bool oldValidAfter = WindowIdentityResolver.IsWindowValid(initial.Hwnd);
        WindowIdentity? id2 = newHwnd != 0 ? WindowIdentityResolver.ResolveIdentity(newHwnd, 1, 2) : null;

        bool ok = id1 is not null && newHwnd != 0 && !oldValidAfter && id2 is not null && id2.Pid == id1.Pid;
        sw.Stop();
        var details = new Dictionary<string, string>
        {
            ["oldHwnd"] = $"0x{initial.Hwnd:X}",
            ["newHwnd"] = $"0x{newHwnd:X}",
            ["oldValidAfterRecreate"] = oldValidAfter.ToString(),
            ["pidSame"] = (id1 is not null && id2 is not null && id1.Pid == id2.Pid).ToString(),
            ["startTimeSame"] = (id1 is not null && id2 is not null && id1.ProcessStartTimeUtcTicks == id2.ProcessStartTimeUtcTicks).ToString()
        };
        return new ProbeResultEntry("P-04", "窗口销毁重建与 HWND 身份校验", ok ? "PASS" : "FAIL",
            ok ? $"旧句柄 0x{initial.Hwnd:X} 已失效，同进程新句柄 0x{newHwnd:X} 世代切换正常" : "未能完整捕获窗口重建身份变化",
            sw.Elapsed.TotalMilliseconds, details);
    }

    private static ProbeResultEntry RunP05(string workRoot)
    {
        var sw = Stopwatch.StartNew();
        string dir = Path.Combine(workRoot, "P-05");
        using ManagedProcessSession hungTarget = ManagedProcessSession.StartFixture(
            "WinForms",
            Path.Combine(dir, "hung"),
            "P05-Hung",
            behavior: "hang-provider:10000");
        ReadyFilePayload hungReady = hungTarget.WaitForReady();

        string probeExe = ProbePathLocator.ResolveProbeExe();
        var psi = new ProcessStartInfo
        {
            FileName = probeExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("uia-hang-worker");
        psi.ArgumentList.Add("--hwnd");
        psi.ArgumentList.Add(hungReady.Hwnd.ToString());

        var workerSw = Stopwatch.StartNew();
        using Process worker = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 uia-hang-worker");
        bool exitedInDeadline = worker.WaitForExit(5000);
        bool killedByHost = false;
        if (!exitedInDeadline)
        {
            worker.Kill(entireProcessTree: true);
            worker.WaitForExit(2000);
            killedByHost = true;
        }
        workerSw.Stop();

        // 验证恢复后对健康夹具的查询完全正常
        using ManagedProcessSession healthyTarget = ManagedProcessSession.StartFixture(
            "WinForms",
            Path.Combine(dir, "healthy"),
            "P05-Healthy");
        ReadyFilePayload healthyReady = healthyTarget.WaitForReady();
        using var uia = new UiaProbeClient();
        UiaTreeProbeOutcome healthyTree = uia.InspectTree(healthyReady.Hwnd);

        sw.Stop();
        bool ok = workerSw.Elapsed.TotalMilliseconds <= 5500 && healthyTree.Success && healthyTree.NodeCount > 0;
        var details = new Dictionary<string, string>
        {
            ["workerDurationMs"] = workerSw.Elapsed.TotalMilliseconds.ToString("F1"),
            ["exitedWithinUiaTimeout"] = exitedInDeadline.ToString(),
            ["killedByHostAt5s"] = killedByHost.ToString(),
            ["healthyRecoveryOk"] = healthyTree.Success.ToString(),
            ["healthyNodeCount"] = healthyTree.NodeCount.ToString()
        };
        return new ProbeResultEntry("P-05", "Provider 阻塞 10s 超时与强杀工作进程恢复", ok ? "PASS" : "FAIL",
            $"Worker 在 {workerSw.Elapsed.TotalMilliseconds:F0}ms 结束 (exited={exitedInDeadline}, killed={killedByHost})，健康查询恢复={healthyTree.Success}",
            sw.Elapsed.TotalMilliseconds, details);
    }

    private static (ProbeResultEntry Probe, byte[]? CanvasBgra, int CanvasW, int CanvasH) RunP06(string workRoot)
    {
        var sw = Stopwatch.StartNew();
        var details = new Dictionary<string, string>();
        byte[]? canvasBytes = null;
        int canvasW = 0;
        int canvasH = 0;
        int capturedCount = 0;
        int totalCount = 0;

        string[] fixtures = ["Win32Raw", "WinForms", "Wpf", "Canvas"];
        string[] states = ["occluded", "minimized", "offscreen"];

        foreach (string fxName in fixtures)
        {
            foreach (string st in states)
            {
                totalCount++;
                string dir = Path.Combine(workRoot, "P-06", $"{fxName}_{st}");
                using ManagedProcessSession? sentinel = st == "occluded"
                    ? ManagedProcessSession.StartFixture("Sentinel", Path.Combine(dir, "sentinel"), $"WgcSentinel-{fxName}", bounds: "60,60,960,720")
                    : null;
                _ = sentinel?.WaitForReady();

                string cliState = st == "occluded" ? "normal" : st;
                using ManagedProcessSession target = ManagedProcessSession.StartFixture(fxName, Path.Combine(dir, "target"), $"WgcTarget-{fxName}-{st}", state: cliState, bounds: "100,100,800,600");
                ReadyFilePayload ready = target.WaitForReady();

                Thread.Sleep(150);
                ScreenRect extBounds = WindowIdentityResolver.GetExtendedFrameBounds(ready.Hwnd);
                ScreenPx clientOrigin = WindowIdentityResolver.GetClientOrigin(ready.Hwnd);
                FramePx offset = CoordinateConverter.ComputeExtendedFrameClientOffset(extBounds, clientOrigin);

                WgcCaptureOutcome wgc = WgcAndOcrProbe.TryCaptureWindow(ready.Hwnd, timeoutMs: 1200, tryBorderless: false);
                if (wgc.Captured)
                {
                    capturedCount++;
                    if (fxName == "Canvas" && st == "occluded" && wgc.BgraBytes is not null)
                    {
                        canvasBytes = wgc.BgraBytes;
                        canvasW = wgc.FrameWidth;
                        canvasH = wgc.FrameHeight;
                    }
                }

                details[$"{fxName}/{st}"] = $"captured={wgc.Captured}, size={wgc.FrameWidth}x{wgc.FrameHeight}, extBounds={extBounds.Width}x{extBounds.Height}, clientOffset=({offset.X},{offset.Y}), nonUniform={wgc.HasNonUniformPixels}, ms={wgc.FirstFrameMs:F1}, driver={wgc.DriverKind}, dirtyMode={wgc.DirtyRegionModePresent}, err={wgc.Error ?? "none"}";
            }
        }

        sw.Stop();
        string status = capturedCount > 0 ? "PASS" : "FAIL";
        string summary = $"WGC 在 12 个组合中成功抓帧 {capturedCount}/{totalCount}（含 DirtyRegionMode24H2={(details.Values.FirstOrDefault()?.Contains("dirtyMode=True") == true)}）";
        return (new ProbeResultEntry("P-06", "WGC × 多框架 × 多状态抓帧与偏移探测", status, summary, sw.Elapsed.TotalMilliseconds, details), canvasBytes, canvasW, canvasH);
    }

    private static ProbeResultEntry RunP07(string workRoot)
    {
        var sw = Stopwatch.StartNew();
        string dir = Path.Combine(workRoot, "P-07");
        using ManagedProcessSession target = ManagedProcessSession.StartFixture("WinForms", dir, "P07-Borderless");
        ReadyFilePayload ready = target.WaitForReady();
        WgcCaptureOutcome outcome = WgcAndOcrProbe.TryCaptureWindow(ready.Hwnd, timeoutMs: 1200, tryBorderless: true);
        sw.Stop();

        var details = new Dictionary<string, string>
        {
            ["isBorderRequiredPresent"] = outcome.BorderPropertyPresent.ToString(),
            ["borderAfterSetFalse"] = outcome.BorderAfterSetFalse?.ToString() ?? "exception_or_unavail",
            ["borderSetError"] = outcome.BorderSetError ?? "none",
            ["captured"] = outcome.Captured.ToString(),
            ["error"] = outcome.Error ?? "none"
        };

        string status = outcome.Captured ? "PASS" : "BLOCKED_ISOLATED_DESKTOP";
        string summary = outcome.Captured
            ? $"无包身份进程 IsBorderRequired 存在={outcome.BorderPropertyPresent}，尝试设 false 后读取值={outcome.BorderAfterSetFalse?.ToString() ?? "null"}，抓帧={outcome.Captured}"
            : $"当前桌面 WGC 帧尺寸为 0x0 ({outcome.Error})，无法验证无包身份去边框实际视觉效果（属性存在={outcome.BorderPropertyPresent}）";
        return new ProbeResultEntry("P-07", "无包身份进程 WGC IsBorderRequired=false 实测", status, summary, sw.Elapsed.TotalMilliseconds, details);
    }

    private static ProbeResultEntry RunP08(
        string repoRoot,
        string fullOutDir,
        string workRoot,
        string? selfContainedExe,
        bool skipPublish,
        byte[]? canvasBgra,
        int canvasW,
        int canvasH)
    {
        var sw = Stopwatch.StartNew();
        string publishDir = Path.Combine(repoRoot, "artifacts", "tmp", "probe-sc");
        string exePath = selfContainedExe ?? Path.Combine(publishDir, "PhantomWin.Probe.exe");

        if (!skipPublish && string.IsNullOrWhiteSpace(selfContainedExe))
        {
            string probeCsproj = Path.Combine(repoRoot, "tools", "PhantomWin.Probe", "PhantomWin.Probe.csproj");
            string dotnetPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "dotnet", "dotnet.exe");
            if (!File.Exists(dotnetPath))
            {
                dotnetPath = "dotnet";
            }

            var pubPsi = new ProcessStartInfo
            {
                FileName = dotnetPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = repoRoot
            };
            pubPsi.ArgumentList.Add("publish");
            pubPsi.ArgumentList.Add(probeCsproj);
            pubPsi.ArgumentList.Add("-c");
            pubPsi.ArgumentList.Add("Release");
            pubPsi.ArgumentList.Add("-r");
            pubPsi.ArgumentList.Add("win-x64");
            pubPsi.ArgumentList.Add("--self-contained");
            pubPsi.ArgumentList.Add("-o");
            pubPsi.ArgumentList.Add(publishDir);

            using Process pubProc = Process.Start(pubPsi) ?? throw new InvalidOperationException("无法执行 dotnet publish");
            string pubOut = pubProc.StandardOutput.ReadToEnd();
            string pubErr = pubProc.StandardError.ReadToEnd();
            pubProc.WaitForExit(120000);
            if (pubProc.ExitCode != 0)
            {
                sw.Stop();
                return new ProbeResultEntry("P-08", "自包含无包身份 Windows.Media.Ocr (zh-Hans) 实测", "FAIL", $"dotnet publish 失败: {pubErr}", sw.Elapsed.TotalMilliseconds);
            }
        }

        string ocrJsonPath = Path.Combine(fullOutDir, "p08-ocr-check.json");
        string? bgraBinPath = null;
        if (canvasBgra is not null && canvasW > 0 && canvasH > 0)
        {
            bgraBinPath = Path.Combine(workRoot, "p08-canvas.bgra");
            File.WriteAllBytes(bgraBinPath, canvasBgra);
        }

        var checkPsi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? repoRoot
        };
        checkPsi.ArgumentList.Add("ocr-check");
        checkPsi.ArgumentList.Add("--out");
        checkPsi.ArgumentList.Add(ocrJsonPath);
        if (bgraBinPath is not null)
        {
            checkPsi.ArgumentList.Add("--bgra-bin");
            checkPsi.ArgumentList.Add(bgraBinPath);
            checkPsi.ArgumentList.Add("--width");
            checkPsi.ArgumentList.Add(canvasW.ToString());
            checkPsi.ArgumentList.Add("--height");
            checkPsi.ArgumentList.Add(canvasH.ToString());
        }

        using Process checkProc = Process.Start(checkPsi) ?? throw new InvalidOperationException($"无法启动自包含程序: {exePath}");
        string stdOut = checkProc.StandardOutput.ReadToEnd();
        string stdErr = checkProc.StandardError.ReadToEnd();
        checkProc.WaitForExit(30000);

        OcrCheckOutput? ocrOut = File.Exists(ocrJsonPath)
            ? JsonSerializer.Deserialize(File.ReadAllText(ocrJsonPath, Utf8NoBom), ProbeLocalJsonContext.Default.OcrCheckOutput)
            : null;

        sw.Stop();
        bool pass = ocrOut is not null && ocrOut.EngineCreated && ocrOut.IsZhHansSupported && ocrOut.ContainsExpectedChinese && ocrOut.ContainsExpectedAscii;
        var details = new Dictionary<string, string>
        {
            ["selfContainedExe"] = exePath,
            ["engineCreated"] = (ocrOut?.EngineCreated ?? false).ToString(),
            ["zhHansSupported"] = (ocrOut?.IsZhHansSupported ?? false).ToString(),
            ["frameSource"] = ocrOut?.FrameSource ?? "none",
            ["recognizedText"] = ocrOut?.RecognizedText ?? string.Empty,
            ["durationMs"] = (ocrOut?.DurationMs ?? 0).ToString("F1"),
            ["error"] = ocrOut?.ErrorMessage ?? stdErr
        };

        return new ProbeResultEntry("P-08", "自包含无包身份 Windows.Media.Ocr (zh-Hans) 实测",
            pass ? "PASS" : "FAIL",
            pass
                ? $"自包含无包身份成功创建 zh-Hans OCR 引擎并正确识别中英文本 (source={ocrOut!.FrameSource}, {ocrOut.DurationMs:F1}ms)"
                : $"Windows.Media.Ocr 自包含探测未通过: {ocrOut?.ErrorMessage ?? stdOut}",
            sw.Elapsed.TotalMilliseconds, details);
    }

    private static unsafe ProbeResultEntry RunP09(string currentDesktop)
    {
        var sw = Stopwatch.StartNew();
        HWND fg = PInvoke.GetForegroundWindow();
        uint fgPid = 0;
        if (!fg.IsNull)
        {
            _ = PInvoke.GetWindowThreadProcessId(fg, &fgPid);
        }

        sw.Stop();
        var details = new Dictionary<string, string>
        {
            ["currentPid"] = Environment.ProcessId.ToString(),
            ["desktop"] = currentDesktop,
            ["foregroundHwnd"] = $"0x{((nint)fg.Value).ToInt64():X}",
            ["foregroundPid"] = fgPid.ToString(),
            ["note"] = "仅做只读观测；所有抢焦点 Win32 API 已列入禁止清单"
        };

        string status = fg.IsNull ? "NOT_OBSERVABLE" : "PASS";
        string summary = fg.IsNull
            ? $"当前桌面 ({currentDesktop}) GetForegroundWindow 返回 0x0，仅可于交互桌面观测"
            : $"只读观测成功：当前前台 HWND=0x{((nint)fg.Value).ToInt64():X} (PID={fgPid})";
        return new ProbeResultEntry("P-09", "宿主前台环境只读观测", status, summary, sw.Elapsed.TotalMilliseconds, details);
    }

    private static List<ProbeResultEntry> RunP10(string workRoot, bool isInteractiveDefaultDesktop)
    {
        var results = new List<ProbeResultEntry>
        {
            RunSingleNegativeControl(workRoot, "P-10-focus-bounce", "focus-bounce", expectForegroundOrFocus: true, expectClipboard: false, isInteractiveDefaultDesktop),
            RunSingleNegativeControl(workRoot, "P-10-delayed-modal", "delayed-modal:800", expectForegroundOrFocus: true, expectClipboard: false, isInteractiveDefaultDesktop),
            RunSingleNegativeControl(workRoot, "P-10-clipboard-write", "clipboard-write", expectForegroundOrFocus: false, expectClipboard: true, isInteractiveDefaultDesktop)
        };
        return results;
    }

    private static ProbeResultEntry RunSingleNegativeControl(
        string workRoot,
        string probeId,
        string behavior,
        bool expectForegroundOrFocus,
        bool expectClipboard,
        bool isInteractiveDefaultDesktop)
    {
        var sw = Stopwatch.StartNew();
        string dir = Path.Combine(workRoot, probeId);
        string witnessLog = Path.Combine(dir, "witness.jsonl");

        using ManagedProcessSession witness = ManagedProcessSession.StartWitness(dir, witnessLog, heartbeatMs: 25, tailMs: 1200);
        Thread.Sleep(250);

        using ManagedProcessSession sentinel = ManagedProcessSession.StartFixture(
            "Sentinel",
            Path.Combine(dir, "sentinel"),
            $"Sentinel-{probeId}",
            bounds: "60,60,960,720",
            captureEvents: true);
        _ = sentinel.WaitForReady();

        using ManagedProcessSession target = ManagedProcessSession.StartFixture(
            "Win32Raw",
            Path.Combine(dir, "target"),
            $"NegTarget-{probeId}",
            bounds: "100,100,800,600",
            behavior: behavior,
            autoTrigger: true);
        _ = target.WaitForReady();

        Thread.Sleep(behavior.StartsWith("delayed-modal", StringComparison.Ordinal) ? 1400 : 800);
        witness.RequestStopAndWait();

        List<GuardEventRecord> events = ManagedProcessSession.ReadWitnessEvents(witnessLog);
        List<SentinelEventDto> sentinelEvents = ManagedProcessSession.ReadSentinelEvents(sentinel.EventsFile);

        int fgCount = events.Count(e => e.Kind == GuardEventKind.ForegroundChanged);
        int focusCount = events.Count(e => e.Kind == GuardEventKind.FocusChanged);
        int clipCount = events.Count(e => e.Kind == GuardEventKind.ClipboardUpdated);
        int heartbeatCount = events.Count(e => e.Kind == GuardEventKind.Heartbeat);

        bool detected = expectClipboard
            ? clipCount > 0
            : (fgCount > 0 || focusCount > 0);

        sw.Stop();
        var details = new Dictionary<string, string>
        {
            ["behavior"] = behavior,
            ["interactiveDefaultDesktop"] = isInteractiveDefaultDesktop.ToString(),
            ["witnessForegroundChanged"] = fgCount.ToString(),
            ["witnessFocusChanged"] = focusCount.ToString(),
            ["witnessClipboardUpdated"] = clipCount.ToString(),
            ["witnessHeartbeatCount"] = heartbeatCount.ToString(),
            ["sentinelDeactivations"] = sentinelEvents.Count.ToString()
        };

        string summary = detected
            ? $"Witness 成功捕获阴性对照 '{behavior}' (fg={fgCount}, focus={focusCount}, clip={clipCount}, sentinel={sentinelEvents.Count})"
            : $"Witness 未捕获 '{behavior}' (fg={fgCount}, focus={focusCount}, clip={clipCount}, sentinel={sentinelEvents.Count}, interactiveDefault={isInteractiveDefaultDesktop})";

        return new ProbeResultEntry(probeId, $"阴性对照：{behavior}", detected ? "PASS" : "FAIL", summary, sw.Elapsed.TotalMilliseconds, details);
    }

    private static long GetMonotonicMicroseconds() =>
        (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);

    private static string ControlTypeForAction(ActionKind action) => action switch
    {
        ActionKind.Invoke => "Button",
        ActionKind.SetText => "Edit",
        ActionKind.Toggle => "CheckBox",
        ActionKind.Select => "ListItem",
        ActionKind.Expand => "ComboBox",
        ActionKind.Collapse => "ComboBox",
        ActionKind.Scroll => "Pane",
        _ => "Unknown"
    };

    private static ProbeEnvironmentInfo CollectEnvironmentInfo(int sessionId, string currentDesktop)
    {
        string caption = "Microsoft Windows 11";
        string buildFull = Environment.OSVersion.Version.ToString();
        try
        {
            using RegistryKey? cv = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (cv is not null)
            {
                caption = cv.GetValue("ProductName")?.ToString() ?? caption;
                string? build = cv.GetValue("CurrentBuildNumber")?.ToString();
                string? ubr = cv.GetValue("UBR")?.ToString();
                if (!string.IsNullOrEmpty(build))
                {
                    buildFull = string.IsNullOrEmpty(ubr) ? build : $"{build}.{ubr}";
                }
            }
        }
        catch
        {
        }

        string gpu = "Unknown";
        try
        {
            using RegistryKey? video = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000");
            if (video is not null)
            {
                string? desc = video.GetValue("DriverDesc")?.ToString();
                string? ver = video.GetValue("DriverVersion")?.ToString();
                gpu = $"{desc ?? "GPU"} ({ver ?? "?"})";
            }
        }
        catch
        {
        }

        int sysDpi = DpiHelpers.GetSystemDpi();
        return new ProbeEnvironmentInfo(
            OsCaption: caption,
            OsBuildFull: $"{buildFull} (Session={sessionId}, Desktop={currentDesktop})",
            Architecture: RuntimeInformation.OSArchitecture.ToString(),
            DotNetVersion: RuntimeInformation.FrameworkDescription,
            GpuDriverInfo: gpu,
            DisplayDpis: [$"SystemDPI={sysDpi}"],
            CollectedAtUtc: DateTimeOffset.UtcNow);
    }

    private static unsafe string GetCurrentDesktopName()
    {
        uint tid = PInvoke.GetCurrentThreadId();
        var hDesk = PInvoke.GetThreadDesktop(tid);
        if (hDesk.IsNull)
        {
            return "Unknown";
        }

        byte[] buffer = new byte[512];
        uint needed = 0;
        fixed (byte* p = buffer)
        {
            if (PInvoke.GetUserObjectInformation(new HANDLE(hDesk.Value), USER_OBJECT_INFORMATION_INDEX.UOI_NAME, p, (uint)buffer.Length, &needed) && needed >= 2)
            {
                return Encoding.Unicode.GetString(buffer, 0, (int)needed - 2).TrimEnd('\0');
            }
        }

        return "Unknown";
    }

    private static void WriteMarkdownReport(string mdPath, CapabilityMatrixDocument doc, string desktop, bool interactiveDefault)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Windows 11 24H2 (Build 26100) 实机能力探针矩阵");
        sb.AppendLine();
        sb.AppendLine($"- **采集时间 (UTC)**：{doc.Environment.CollectedAtUtc:O}");
        sb.AppendLine($"- **系统版本**：{doc.Environment.OsCaption} / `{doc.Environment.OsBuildFull}` ({doc.Environment.Architecture})");
        sb.AppendLine($"- **运行时**：{doc.Environment.DotNetVersion}");
        sb.AppendLine($"- **GPU 驱动**：{doc.Environment.GpuDriverInfo}");
        sb.AppendLine($"- **DPI 环境**：{string.Join(", ", doc.Environment.DisplayDpis)}");
        sb.AppendLine($"- **当前桌面**：`{desktop}`（是否交互式 `WinSta0\\Default`：{interactiveDefault}）");
        sb.AppendLine();
        sb.AppendLine("## 探针结果总表 (P-01 ~ P-10)");
        sb.AppendLine();
        sb.AppendLine("| 编号 | 探测项目 | 状态 | 耗时 (ms) | 摘要 |");
        sb.AppendLine("| :--- | :--- | :--- | ---: | :--- |");
        foreach (ProbeResultEntry p in doc.Probes)
        {
            sb.AppendLine($"| `{p.ProbeId}` | {p.Name} | **{p.Status}** | {p.DurationMs:F1} | {p.Summary.Replace("|", "\\|")} |");
        }

        sb.AppendLine();
        sb.AppendLine("## P-01 准入能力矩阵预览");
        sb.AppendLine();
        sb.AppendLine("| 框架 | 控件 | 动作 | 窗口状态 | 准入状态 | 说明 |");
        sb.AppendLine("| :--- | :--- | :--- | :--- | :--- | :--- |");
        foreach (AdmissionEntry a in doc.Capabilities)
        {
            sb.AppendLine($"| `{a.Key.Framework}` | `{a.Key.ControlType}` | `{a.Key.Action}` | `{a.Key.WindowState}` | **{a.State}** | {(a.Notes ?? "").Replace("|", "\\|")} |");
        }

        sb.AppendLine();
        sb.AppendLine("## 探针原始明细");
        sb.AppendLine();
        foreach (ProbeResultEntry p in doc.Probes)
        {
            sb.AppendLine($"### `{p.ProbeId}` {p.Name} (`{p.Status}`)");
            if (p.Details is not null)
            {
                foreach (var kv in p.Details)
                {
                    sb.AppendLine($"- `{kv.Key}`: {kv.Value}");
                }
            }

            sb.AppendLine();
        }

        string? dir = Path.GetDirectoryName(mdPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(mdPath, sb.ToString(), Utf8NoBom);
    }
}
