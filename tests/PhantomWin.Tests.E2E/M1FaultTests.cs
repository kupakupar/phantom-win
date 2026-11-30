using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace PhantomWin.Tests.E2E;

[Collection(E2ETestCollection.Name)]
public sealed class M1FaultTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "Fault")]
    public async Task T11_WorkerExternalKill_SelfHealsAndIncrementsWorkerEpoch()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        HashSet<int> preExistingWorkerPids = E2ETestSandbox.SnapshotWorkerPids();

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T11-Sentinel", ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T11-Wpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T11-Wpf", ct: cts.Token);

        McpObserveResponse obs1 = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", obs1.Status);
        Assert.NotNull(obs1.Snapshot);
        int epochBefore = obs1.Snapshot!.WorkerEpoch;
        Assert.True(epochBefore >= 1);

        List<Process> spawnedWorkers = E2ETestSandbox.FindNewWorkerProcesses(preExistingWorkerPids);
        Assert.NotEmpty(spawnedWorkers);

        var killedPids = new HashSet<int>();
        foreach (Process worker in spawnedWorkers)
        {
            using (worker)
            {
                killedPids.Add(worker.Id);
                worker.Kill(entireProcessTree: true);
                await worker.WaitForExitAsync(cts.Token);
            }
        }

        await Task.Delay(150, cts.Token);

        // Worker 已被外部强杀，Host 必须自动拉起新 Worker 并递增 workerEpoch
        McpObserveResponse obs2 = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        if (obs2.Status != "Ok" && obs2.Reason == "ERR_WORKER_RESTARTED")
        {
            obs2 = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
        }

        Assert.Equal("Ok", obs2.Status);
        Assert.NotNull(obs2.Snapshot);
        Assert.NotEmpty(obs2.Snapshot!.Elements);
        Assert.True(
            obs2.Snapshot.WorkerEpoch > epochBefore,
            $"Worker 强杀重启后预期 workerEpoch 递增：before={epochBefore}, after={obs2.Snapshot.WorkerEpoch}");

        List<Process> recoveredWorkers = E2ETestSandbox.FindNewWorkerProcesses(preExistingWorkerPids);
        try
        {
            Assert.NotEmpty(recoveredWorkers);
            Assert.All(recoveredWorkers, p => Assert.DoesNotContain(p.Id, killedPids));
        }
        finally
        {
            foreach (Process p in recoveredWorkers)
            {
                p.Dispose();
            }
        }

        output.WriteLine($"[T11] WorkerEpoch 恢复递增：{epochBefore} -> {obs2.Snapshot.WorkerEpoch}");
    }

    [Fact]
    [Trait("Category", "Fault")]
    public async Task T12_HungTarget_TimesOut_NoAutoRetry_And_RecoversNextRequest()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(
            E2ETestSandbox.AllowReadWrite("Fixture.Win32Raw.exe"),
            E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-T12-Sentinel", ct: cts.Token);
        await using FixtureProcessSession healthyWpf = await sandbox.StartFixtureAsync("Wpf", "E2E-T12-HealthyWpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        // 1. 先通过健康窗口预热 Worker 并获取初始 workerEpoch
        McpWindowSummary healthyWin = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-T12-HealthyWpf", ct: cts.Token);
        McpObserveResponse baselineObs = await client.ObserveAsync(healthyWin.WindowRef, ct: cts.Token);
        Assert.Equal("Ok", baselineObs.Status);
        int epochBefore = baselineObs.Snapshot!.WorkerEpoch;

        // 2. 启动带真实阻塞行为的 Win32Raw 夹具（FixtureOptions 支持的是 hang-provider:10000）
        await using FixtureProcessSession hungWin32 = await sandbox.StartFixtureAsync(
            "Win32Raw",
            "E2E-T12-HungWin32",
            behavior: "hang-provider:10000",
            ct: cts.Token);

        McpWindowSummary hungWin = await client.WaitForWindowAsync("Fixture.Win32Raw.exe", "E2E-T12-HungWin32", ct: cts.Token);

        var sw = Stopwatch.StartNew();
        McpObserveResponse hungObs = await client.ObserveAsync(hungWin.WindowRef, ct: cts.Token);

        if (hungObs.Status == "Ok" && hungObs.Snapshot is { Elements.Count: > 0 })
        {
            // 若 observe 阶段未命中阻塞，则直接验证 act(timeoutMs: 800) 的已派发超时契约
            McpObservedElement targetInput = hungObs.Snapshot.RequireEditableInput();
            McpActResponse hungAct = await client.ActAsync(
                hungWin.WindowRef,
                targetInput.Ref,
                "SetText",
                value: "hung-timeout-check",
                timeoutMs: 800,
                ct: cts.Token);
            sw.Stop();

            Assert.Equal("UnknownOutcome", hungAct.Envelope.Status);
            Assert.Equal("ERR_TARGET_HUNG", hungAct.Envelope.Reason);
            Assert.True(hungAct.Dispatched);
            Assert.True(sw.ElapsedMilliseconds < 4000, $"timeoutMs=800 应在 4s 内返回，实际 {sw.ElapsedMilliseconds}ms");

            McpOperationStatusResponse ledger = await client.OperationStatusAsync(hungAct.Envelope.OperationId, cts.Token);
            Assert.Equal("Unknown", ledger.State);
            Assert.True(ledger.Dispatched);
            Assert.False(ledger.Confirmed);
            Assert.Equal("ERR_TARGET_HUNG", ledger.Envelope?.Reason);

            McpObserveResponse recoveryObs = await client.ObserveAsync(healthyWin.WindowRef, ct: cts.Token);
            Assert.Equal("Ok", recoveryObs.Status);
            Assert.True(recoveryObs.Snapshot!.WorkerEpoch > epochBefore);
            output.WriteLine($"[T12] act(timeoutMs:800) 超时命中：{hungAct.Envelope.Reason}，epoch {epochBefore} -> {recoveryObs.Snapshot.WorkerEpoch}");
        }
        else
        {
            // Fixture.Win32Raw --behavior hang-provider:10000 在 WM_GETOBJECT 即阻塞 10s，observe 自身触发 ERR_TARGET_HUNG
            sw.Stop();
            Assert.True(
                hungObs.Status is "UnknownOutcome" or "Failed",
                $"预期 observe 返回 UnknownOutcome 或 Failed，实际：{hungObs.Status}");
            Assert.Equal("ERR_TARGET_HUNG", hungObs.Reason);
            Assert.True(sw.ElapsedMilliseconds < 8000, $"卡死探测应在 8s 内快速返回，实际 {sw.ElapsedMilliseconds}ms");

            if (!string.IsNullOrWhiteSpace(hungObs.OperationId))
            {
                McpOperationStatusResponse ledger = await client.OperationStatusAsync(hungObs.OperationId, cts.Token);
                Assert.Equal(hungObs.OperationId, ledger.OperationId);
                Assert.True(ledger.State is "Unknown" or "Failed");
            }

            // 验证停止/清理卡死夹具后，健康窗口恢复正常且 Host/Worker 未挂死
            McpObserveResponse recoveryObs = await client.ObserveAsync(healthyWin.WindowRef, ct: cts.Token);
            Assert.Equal("Ok", recoveryObs.Status);
            if (hungObs.Status == "UnknownOutcome")
            {
                Assert.True(
                    recoveryObs.Snapshot!.WorkerEpoch > epochBefore,
                    $"UnknownOutcome 强杀 Worker 后预期新 workerEpoch > {epochBefore}");
            }
            else
            {
                Assert.True(recoveryObs.Snapshot!.WorkerEpoch >= epochBefore);
            }

            output.WriteLine(
                $"[T12] hang-provider:10000 在 observe 阶段触发 {hungObs.Status}/{hungObs.Reason} ({sw.ElapsedMilliseconds}ms)，epoch {epochBefore} -> {recoveryObs.Snapshot!.WorkerEpoch}");
        }
    }
}
