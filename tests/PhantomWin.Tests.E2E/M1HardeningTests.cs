using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace PhantomWin.Tests.E2E;

[Collection(E2ETestCollection.Name)]
public sealed class M1HardeningTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "M1")]
    public async Task T15_WorkerRestart_RejectsOldElementRef_And_ConfirmTokenAcrossEpoch()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        HashSet<int> preExistingWorkers = E2ETestSandbox.SnapshotWorkerPids();

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T15-Sentinel", ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T15-Wpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T15-Wpf", ct: cts.Token);
        McpObserveResponse obs1 = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", obs1.Status);
        Assert.NotNull(obs1.Snapshot);
        int epochBefore = obs1.Snapshot!.WorkerEpoch;

        McpObservedElement oldInput = obs1.Snapshot.RequireByName("输入框", "Edit");
        McpObservedElement oldSubmit = obs1.Snapshot.RequireByName("提交", "Button");

        McpActResponse promptOld = await client.ActAsync(win.WindowRef, oldSubmit.Ref, "Invoke", ct: cts.Token);
        Assert.Equal("Rejected", promptOld.Envelope.Status);
        Assert.Equal("ERR_CONFIRMATION_REQUIRED", promptOld.Envelope.Reason);
        string oldToken = promptOld.ConfirmToken ?? throw new InvalidOperationException("缺少 confirmToken");

        List<Process> workers = E2ETestSandbox.FindNewWorkerProcesses(preExistingWorkers);
        Assert.NotEmpty(workers);
        foreach (Process p in workers)
        {
            using (p)
            {
                p.Kill(entireProcessTree: true);
                await p.WaitForExitAsync(cts.Token);
            }
        }

        await Task.Delay(150, cts.Token);

        // Worker 已崩溃/回收，未经重新 observe 使用旧 ref 必须立即在 Host 侧拒绝，不得新拉起 Worker 并重用编号
        McpActResponse actBeforeReobserve = await client.ActAsync(
            win.WindowRef,
            oldInput.Ref,
            "SetText",
            value: "must-fail-old-epoch",
            ct: cts.Token);
        Assert.Equal("Rejected", actBeforeReobserve.Envelope.Status);
        Assert.Equal("ERR_STALE_TARGET", actBeforeReobserve.Envelope.Reason);
        Assert.False(actBeforeReobserve.Dispatched);

        // 重新 observe 拉起新 epoch Worker（序列段号跳变）
        McpObserveResponse obs2 = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        if (obs2.Status != "Ok" && obs2.Reason == "ERR_WORKER_RESTARTED")
        {
            obs2 = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        }

        Assert.Equal("Ok", obs2.Status);
        Assert.NotNull(obs2.Snapshot);
        Assert.True(obs2.Snapshot!.WorkerEpoch > epochBefore);
        Assert.True(obs2.Snapshot.SnapshotSeq > obs1.Snapshot.SnapshotSeq);

        // 重新 observe 后再传入旧 epoch 的 s1:e* 引用，仍必须拒绝
        McpActResponse actOldRefAfterReobserve = await client.ActAsync(
            win.WindowRef,
            oldInput.Ref,
            "SetText",
            value: "must-fail-stale-ref",
            ct: cts.Token);
        Assert.Equal("Rejected", actOldRefAfterReobserve.Envelope.Status);
        Assert.Equal("ERR_STALE_TARGET", actOldRefAfterReobserve.Envelope.Reason);
        Assert.False(actOldRefAfterReobserve.Dispatched);

        // 旧 epoch 签发的 confirmToken 不得用于新 epoch 的元素引用
        McpObservedElement newSubmit = obs2.Snapshot.RequireByName("提交", "Button");
        McpActResponse actOldTokenNewRef = await client.ActAsync(
            win.WindowRef,
            newSubmit.Ref,
            "Invoke",
            confirmToken: oldToken,
            ct: cts.Token);
        Assert.Equal("Rejected", actOldTokenNewRef.Envelope.Status);
        Assert.Equal("ERR_CONFIRMATION_REQUIRED", actOldTokenNewRef.Envelope.Reason);
        Assert.False(actOldTokenNewRef.Dispatched);

        output.WriteLine($"[T15] 跨 WorkerEpoch ({epochBefore} -> {obs2.Snapshot.WorkerEpoch}) 旧引用与旧令牌均安全拒绝。");
    }

    [Fact]
    [Trait("Category", "M1")]
    public async Task T16_ConcurrentIdempotency_ZeroPlaintextAudit_And_RedactedProfile()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T16-Sentinel", ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T16-Wpf", ct: cts.Token);
        await using FixtureProcessSession unauthWinForms = await sandbox.StartFixtureAsync("WinForms", "E2E-T16-UnauthWF", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary wpfWin = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T16-Wpf", ct: cts.Token);
        McpWindowSummary wfUnauth = await client.WaitForWindowAsync("Fixture.WinForms.exe", null, includeUnauthorized: true, ct: cts.Token);

        // 1. inspect_window_profile 绝不暴露原始 hwnd 或 identity 字段，且未授权窗口路径/类名/能力全脱敏
        McpInspectProfileResponse wpfProfile = await client.InspectWindowProfileAsync(wpfWin.WindowRef, cts.Token);
        Assert.NotNull(wpfProfile.Profile);
        string wpfRawJson = wpfProfile.RawJson!.Value.GetRawText();
        Assert.DoesNotContain("\"hwnd\":", wpfRawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"identity\":", wpfRawJson, StringComparison.OrdinalIgnoreCase);

        McpInspectProfileResponse unauthProfile = await client.InspectWindowProfileAsync(wfUnauth.WindowRef, cts.Token);
        Assert.NotNull(unauthProfile.Profile);
        Assert.Equal("Denied", unauthProfile.Profile!.AuthorizedScope);
        Assert.True(string.IsNullOrEmpty(unauthProfile.Profile.ExePath));
        Assert.True(string.IsNullOrEmpty(unauthProfile.Profile.Title));
        Assert.True(string.IsNullOrEmpty(unauthProfile.Profile.ClassName));
        Assert.Empty(unauthProfile.Profile.AdmittedActions);
        Assert.Empty(unauthProfile.Profile.LearnedUnsafe);
        string unauthRawJson = unauthProfile.RawJson!.Value.GetRawText();
        Assert.DoesNotContain("\"hwnd\":", unauthRawJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"identity\":", unauthRawJson, StringComparison.OrdinalIgnoreCase);

        // 2. 并发同 idempotencyKey 调用（以高危 Invoke 计数 +1 证明仅真实执行一次）
        McpObserveResponse obs = await client.ObserveAsync(wpfWin.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", obs.Status);
        McpObservedElement submitBtn = obs.Snapshot!.RequireByName("提交", "Button");
        McpObservedElement editInput = obs.Snapshot.RequireByName("输入框", "Edit");

        McpActResponse prompt = await client.ActAsync(wpfWin.WindowRef, submitBtn.Ref, "Invoke", ct: cts.Token);
        string confirmToken = prompt.ConfirmToken ?? throw new InvalidOperationException("缺少 confirmToken");

        string concurrentKey = $"idem-concurrent-{Guid.NewGuid():N}";
        Task<McpActResponse>[] concurrentCalls =
        [
            client.ActAsync(wpfWin.WindowRef, submitBtn.Ref, "Invoke", confirmToken: confirmToken, idempotencyKey: concurrentKey, ct: cts.Token),
            client.ActAsync(wpfWin.WindowRef, submitBtn.Ref, "Invoke", confirmToken: confirmToken, idempotencyKey: concurrentKey, ct: cts.Token),
            client.ActAsync(wpfWin.WindowRef, submitBtn.Ref, "Invoke", confirmToken: confirmToken, idempotencyKey: concurrentKey, ct: cts.Token)
        ];

        McpActResponse[] responses = await Task.WhenAll(concurrentCalls);
        Assert.Single(responses.Select(r => r.Envelope.OperationId).Distinct());
        Assert.Contains(responses, r => r.Envelope.Status == "Ok" && r.Confirmed);
        Assert.All(responses, r => Assert.True(r.Envelope.Status is "Ok" or "UnknownOutcome"));

        // 校验实际计数只 +1
        McpObserveResponse afterConcurrent = await client.ObserveAsync(wpfWin.WindowRef, ct: cts.Token);
        Assert.Contains(afterConcurrent.Snapshot!.Elements, e => e.Name == "count:1");
        Assert.DoesNotContain(afterConcurrent.Snapshot.Elements, e => e.Name == "count:2");

        // 3. 同 idempotencyKey 异参被拒绝；且审计/账本不记录用户输入明文
        const string sensitiveLikeText = "AuditZeroLogSecret-4291";
        string textKey = $"idem-text-{Guid.NewGuid():N}";
        McpActResponse textOk = await client.ActAsync(
            wpfWin.WindowRef,
            editInput.Ref,
            "SetText",
            value: sensitiveLikeText,
            idempotencyKey: textKey,
            ct: cts.Token);
        Assert.Equal("Ok", textOk.Envelope.Status);
        Assert.True(textOk.Confirmed);

        McpActResponse paramMismatch = await client.ActAsync(
            wpfWin.WindowRef,
            editInput.Ref,
            "SetText",
            value: "MismatchText-999",
            idempotencyKey: textKey,
            ct: cts.Token);
        Assert.Equal("Rejected", paramMismatch.Envelope.Status);
        Assert.Equal("ERR_INVALID_ARGUMENT", paramMismatch.Envelope.Reason);
        Assert.False(paramMismatch.Dispatched);

        string auditPath = Path.Combine(sandbox.LedgerDir, "audit.jsonl");
        Assert.True(File.Exists(auditPath), $"缺少审计日志: {auditPath}");
        string auditContent = await File.ReadAllTextAsync(auditPath, cts.Token);
        Assert.DoesNotContain(sensitiveLikeText, auditContent, StringComparison.Ordinal);

        string ledgerPath = Path.Combine(sandbox.LedgerDir, "operations.jsonl");
        if (File.Exists(ledgerPath))
        {
            string ledgerContent = await File.ReadAllTextAsync(ledgerPath, cts.Token);
            Assert.DoesNotContain(sensitiveLikeText, ledgerContent, StringComparison.Ordinal);
        }

        output.WriteLine("[T16] 并发幂等防重放、同键异参拒止、画像脱敏与元素值零日志全部通过。");
    }

    [Fact]
    [Trait("Category", "M1")]
    public async Task T17_LongWaitForDoesNotBlockConcurrentObserveOrAct_And_WpfComboExpandDoesNotPoisonLearned()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T17-Sentinel", ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T17-Wpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T17-Wpf", ct: cts.Token);
        McpObserveResponse baselineObs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", baselineObs.Status);
        int epochBefore = baselineObs.Snapshot!.WorkerEpoch;

        McpObservedElement editInput = baselineObs.Snapshot.RequireByName("输入框", "Edit");
        McpObservedElement comboBox = baselineObs.Snapshot.RequireByName("下拉框", "ComboBox");

        // 1. 启动 3 秒不满足的 wait_for，验证后台短片轮询不会卡死并发 observe 与 act，也不触发误杀 Worker
        Task<McpWaitForResponse> longWaitTask = client.WaitForAsync(
            win.WindowRef,
            "TextContains",
            expectedValue: "NeverMatchesText-XYZ",
            timeoutMs: 3000,
            ct: cts.Token);

        await Task.Delay(250, cts.Token);
        Assert.False(longWaitTask.IsCompleted);

        var swConcurrent = Stopwatch.StartNew();
        McpObserveResponse duringWaitObs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        McpActResponse duringWaitAct = await client.ActAsync(
            win.WindowRef,
            editInput.Ref,
            "SetText",
            value: "concurrent-ok",
            ct: cts.Token);
        swConcurrent.Stop();

        Assert.Equal("Ok", duringWaitObs.Status);
        Assert.Equal(epochBefore, duringWaitObs.Snapshot!.WorkerEpoch);
        Assert.Equal("Ok", duringWaitAct.Envelope.Status);
        Assert.True(duringWaitAct.Confirmed);
        Assert.Equal("Clean", duringWaitAct.Guard);
        Assert.Equal(epochBefore, duringWaitAct.Envelope.WorkerEpoch);
        Assert.True(swConcurrent.ElapsedMilliseconds < 2000, $"并发 observe+act 不应被 3s wait_for 阻塞，实际耗时 {swConcurrent.ElapsedMilliseconds}ms");

        McpWaitForResponse waitDone = await longWaitTask;
        Assert.Equal("Ok", waitDone.Status);
        Assert.False(waitDone.Result!.Matched);

        // 2. 验证 WPF ComboBox Expand / Collapse 不会因非前景视觉弹窗误报污染 LearnedUnsafe
        McpActResponse expandResp = await client.ActAsync(win.WindowRef, comboBox.Ref, "Expand", ct: cts.Token);
        Assert.Equal("Ok", expandResp.Envelope.Status);
        Assert.True(expandResp.Confirmed);
        Assert.True(
            !string.Equals("Violated", expandResp.Guard, StringComparison.Ordinal),
            $"预期 Expand Guard!=Violated，实际={expandResp.Guard}; events=[{string.Join(", ", expandResp.GuardEvents.Select(e => $"{e.Kind}(pid={e.Pid},hwnd=0x{e.Hwnd:X},proc={e.ProcessName},detail={e.Detail})"))}]");

        McpActResponse collapseResp = await client.ActAsync(win.WindowRef, comboBox.Ref, "Collapse", ct: cts.Token);
        Assert.Equal("Ok", collapseResp.Envelope.Status);
        Assert.True(collapseResp.Confirmed);
        Assert.True(
            !string.Equals("Violated", collapseResp.Guard, StringComparison.Ordinal),
            $"预期 Collapse Guard!=Violated，实际={collapseResp.Guard}; events=[{string.Join(", ", collapseResp.GuardEvents.Select(e => $"{e.Kind}(pid={e.Pid},hwnd=0x{e.Hwnd:X},proc={e.ProcessName},detail={e.Detail})"))}]");

        await Task.Delay(2200, cts.Token);

        McpInspectProfileResponse profileAfter = await client.InspectWindowProfileAsync(win.WindowRef, cts.Token);
        Assert.NotNull(profileAfter.Profile);
        Assert.Empty(profileAfter.Profile!.LearnedUnsafe);

        McpActResponse postComboAct = await client.ActAsync(
            win.WindowRef,
            editInput.Ref,
            "SetText",
            value: "after-combo-expand",
            ct: cts.Token);
        Assert.Equal("Ok", postComboAct.Envelope.Status);
        Assert.True(postComboAct.Confirmed);

        output.WriteLine($"[T17] 并发 wait_for 零阻塞 ({swConcurrent.ElapsedMilliseconds}ms) 且 ComboBox Expand/Collapse 未污染 LearnedUnsafe。");
    }

    [Fact]
    [Trait("Category", "M1")]
    public async Task T18_SerialActGateTimeout_RejectsWithoutDispatch_And_ZeroLeakQueryAudit()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        string holdToken = Guid.NewGuid().ToString("N");
        using var gateEntered = new EventWaitHandle(false, EventResetMode.ManualReset, $"PhantomWin_GateHold_Entered_{holdToken}");
        using var gateRelease = new EventWaitHandle(false, EventResetMode.ManualReset, $"PhantomWin_GateHold_Release_{holdToken}");

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T18-Sentinel", ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", $"E2E-T18-Wpf|GateHold:{holdToken}", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        const string filterSecret = "FilterQueryLeakSentinel-5519";
        const string observeQuerySecret = "ObserveQueryLeakSentinel-6628";
        const string expectSecret = "ExpectCondLeakSentinel-7737";

        // 触发 list_windows(filter) 与 observe(query) 写入审计
        _ = await client.ListWindowsAsync(filter: filterSecret, ct: cts.Token);
        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T18-Wpf", ct: cts.Token);

        McpObserveResponse baselineObs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", baselineObs.Status);
        McpObservedElement editInput = baselineObs.Snapshot!.RequireByName("输入框", "Edit");

        McpObserveResponse queryObs = await client.ObserveAsync(win.WindowRef, query: observeQuerySecret, ct: cts.Token);
        Assert.Equal("Ok", queryObs.Status);

        // 先执行一次热身写操作预热 Host/Worker JIT 与账本路径，再通过确定性夹具闸门确认 act A 已获取全局串行门并正阻塞在夹具内。
        McpActResponse warmupAct = await client.ActAsync(
            win.WindowRef,
            editInput.Ref,
            "SetText",
            value: "gate-warmup",
            timeoutMs: 3000,
            ct: cts.Token);
        Assert.Equal("Ok", warmupAct.Envelope.Status);

        string ledgerPath = Path.Combine(sandbox.LedgerDir, "operations.jsonl");
        int dispatchedBefore = CountLedgerDispatchedLines(ledgerPath);

        // 先发起一个已派发并命中夹具 GateHold 屏障且 expect 必不匹配的 act A
        string keyA = $"idem-gate-a-{Guid.NewGuid():N}";
        string keyB = $"idem-gate-b-{Guid.NewGuid():N}";

        Task<McpActResponse> actATask = client.ActAsync(
            win.WindowRef,
            editInput.Ref,
            "SetText",
            value: "gate-hold-alpha",
            expect: expectSecret,
            timeoutMs: 3000,
            idempotencyKey: keyA,
            ct: cts.Token);

        try
        {
            Assert.True(gateEntered.WaitOne(TimeSpan.FromSeconds(2)), "act A 未能在预期窗口内触发夹具持门屏障。");
            Assert.True(CountLedgerDispatchedLines(ledgerPath) > dispatchedBefore, "act A 尚未落账 Dispatched。");

            McpActResponse actB = await client.ActAsync(
                win.WindowRef,
                editInput.Ref,
                "SetText",
                value: "gate-timeout-beta",
                timeoutMs: 15,
                idempotencyKey: keyB,
                ct: cts.Token);

            gateRelease.Set();
            McpActResponse actA = await actATask;

            Assert.Equal("Rejected", actB.Envelope.Status);
            Assert.Equal("ERR_TIMEOUT_NOT_DISPATCHED", actB.Envelope.Reason);
            Assert.False(actB.Dispatched);

            // act A 已真实派发但 expect 未满足，必须报告 UnknownOutcome 而非 Failed 或工具异常
            Assert.Equal("UnknownOutcome", actA.Envelope.Status);
            Assert.True(actA.Dispatched);
            Assert.False(actA.Confirmed);
        }
        finally
        {
            gateRelease.Set();
        }

        // 验证 act B 派发前超时未永久锁死 keyB，后续放宽超时可正常使用 keyB 执行
        McpActResponse retryB = await client.ActAsync(
            win.WindowRef,
            editInput.Ref,
            "SetText",
            value: "gate-timeout-beta",
            timeoutMs: 3000,
            idempotencyKey: keyB,
            ct: cts.Token);
        Assert.Equal("Ok", retryB.Envelope.Status);
        Assert.True(retryB.Confirmed);

        // 验证 list_windows(filter) / observe(query) / expect 明文均未泄露到审计日志
        string auditPath = Path.Combine(sandbox.LedgerDir, "audit.jsonl");
        Assert.True(File.Exists(auditPath), $"缺少审计日志: {auditPath}");
        string auditContent = await File.ReadAllTextAsync(auditPath, cts.Token);
        Assert.DoesNotContain(filterSecret, auditContent, StringComparison.Ordinal);
        Assert.DoesNotContain(observeQuerySecret, auditContent, StringComparison.Ordinal);
        Assert.DoesNotContain(expectSecret, auditContent, StringComparison.Ordinal);

        output.WriteLine("[T18] 串行门超时未误放行且未触发 SemaphoreFullException；已派发回读未确认升级为 UnknownOutcome；查询/期望条件零明文审计通过。");
    }

    [Fact]
    [Trait("Category", "M1")]
    public async Task T19_WaitFor_WindowClosed_SucceedsWhenWindowClosesMidWait()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T19-Sentinel", ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T19-Wpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T19-Wpf", ct: cts.Token);

        Task<McpWaitForResponse> waitClosedTask = client.WaitForAsync(
            win.WindowRef,
            "WindowClosed",
            timeoutMs: 5000,
            ct: cts.Token);

        // 让 wait_for 先进入轮询切片后再关闭目标窗口，验证中途关闭窗口返回 Ok/Matched=true 而非 ERR_STALE_WINDOW
        await Task.Delay(300, cts.Token);
        await wpf.DisposeAsync();

        McpWaitForResponse waitRes = await waitClosedTask;
        Assert.Equal("Ok", waitRes.Status);
        Assert.Equal("None", waitRes.Reason);
        Assert.NotNull(waitRes.Result);
        Assert.True(waitRes.Result!.Matched, $"WindowClosed 等待中途关闭应返回 Matched=true，实际 Detail={waitRes.Result.Detail}");

        output.WriteLine("[T19] wait_for(WindowClosed) 在轮询期间关闭窗口时稳定返回 Ok / Matched=true。");
    }

    private static int CountLedgerDispatchedLines(string ledgerPath)
    {
        if (!File.Exists(ledgerPath))
        {
            return 0;
        }

        using var fs = new FileStream(ledgerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs);
        int count = 0;
        while (reader.ReadLine() is { } line)
        {
            if (line.Contains("\"state\":\"Dispatched\"", StringComparison.Ordinal))
            {
                count++;
            }
        }

        return count;
    }
}
