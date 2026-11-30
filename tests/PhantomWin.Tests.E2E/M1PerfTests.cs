using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace PhantomWin.Tests.E2E;

[Collection(E2ETestCollection.Name)]
public sealed class M1PerfTests(ITestOutputHelper output)
{
    private const int WarmupRounds = 10;
    private const int MeasuredRounds = 500;

    [Fact]
    [Trait("Category", "Perf")]
    public async Task Perf_500Rounds_ObserveAndSafeSetText_MeetsLatencyAndResourceGates()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        await using var sandbox = new E2ETestSandbox();
        sandbox.WritePolicy(E2ETestSandbox.AllowReadWrite("Fixture.Wpf.exe"));

        HashSet<int> preExistingWorkers = E2ETestSandbox.SnapshotWorkerPids();

        await using FixtureProcessSession sentinel = await sandbox.StartSentinelAsync("E2E-Perf-Sentinel", ct: cts.Token);
        await using FixtureProcessSession wpf = await sandbox.StartFixtureAsync("Wpf", "E2E-Perf-Wpf", ct: cts.Token);
        await using McpStdioTestClient client = await McpStdioTestClient.ConnectAsync(sandbox, cts.Token);

        McpWindowSummary win = await client.WaitForWindowAsync("Fixture.Wpf.exe", "E2E-Perf-Wpf", ct: cts.Token);

        // 先预热 10 轮，消除首次启动、UIA COM 缓存与 JIT 抖动
        string latestInputRef = await WarmupAsync(client, win.WindowRef, cts.Token);

        // 记录预热后稳定基线句柄与私有内存
        List<Process> workerProcs = E2ETestSandbox.FindNewWorkerProcesses(preExistingWorkers);
        Assert.NotEmpty(workerProcs);
        Process workerProc = workerProcs[0];
        for (int i = 1; i < workerProcs.Count; i++)
        {
            workerProcs[i].Dispose();
        }

        using (workerProc)
        {
            workerProc.Refresh();
            int baselineHandles = workerProc.HandleCount;
            long baselinePrivateBytes = workerProc.PrivateMemorySize64;

            double[] observeLatenciesMs = new double[MeasuredRounds];
            double[] actLatenciesMs = new double[MeasuredRounds];

            for (int round = 0; round < MeasuredRounds; round++)
            {
                var swObs = Stopwatch.StartNew();
                McpObserveResponse obs = await client.ObserveAsync(win.WindowRef, ct: cts.Token);
                swObs.Stop();

                Assert.Equal("Ok", obs.Status);
                Assert.NotNull(obs.Snapshot);
                observeLatenciesMs[round] = swObs.Elapsed.TotalMilliseconds;

                McpObservedElement input = obs.Snapshot!.RequireByName("输入框", "Edit");
                latestInputRef = input.Ref;

                string value = $"perf-{round}";
                var swAct = Stopwatch.StartNew();
                McpActResponse act = await client.ActAsync(
                    win.WindowRef,
                    latestInputRef,
                    "SetText",
                    value: value,
                    ct: cts.Token);
                swAct.Stop();

                Assert.True(
                    string.Equals("Ok", act.Envelope.Status, StringComparison.Ordinal),
                    $"round={round} expected Ok, actual={act.Envelope.Status}/{act.Envelope.Reason}: {act.Postcondition}");
                Assert.True(act.Dispatched);
                Assert.True(act.Confirmed);
                actLatenciesMs[round] = swAct.Elapsed.TotalMilliseconds;
            }

            // 等待后台 Guard 2s 尾窗观察完全回收释放
            await Task.Delay(2500, cts.Token);

            workerProc.Refresh();
            Assert.False(workerProc.HasExited, "500 轮压测期间 Worker 不应异常退出");
            int finalHandles = workerProc.HandleCount;
            long finalPrivateBytes = workerProc.PrivateMemorySize64;

            double obsP50 = Percentile(observeLatenciesMs, 50);
            double obsP95 = Percentile(observeLatenciesMs, 95);
            double actP50 = Percentile(actLatenciesMs, 50);
            double actP95 = Percentile(actLatenciesMs, 95);

            output.WriteLine(
                $"[Perf 500轮] observe P50={obsP50:F1}ms, P95={obsP95:F1}ms | act P50={actP50:F1}ms, P95={actP95:F1}ms");
            output.WriteLine(
                $"[Perf 资源] Worker Handles: {baselineHandles} -> {finalHandles} | PrivateBytes: {baselinePrivateBytes / 1024.0 / 1024.0:F2}MB -> {finalPrivateBytes / 1024.0 / 1024.0:F2}MB");

            Assert.True(obsP95 <= 80.0, $"observe P95 延迟超门禁 (>80ms)：{obsP95:F1}ms");
            Assert.True(actP95 <= 250.0, $"act P95 延迟超门禁 (>250ms)：{actP95:F1}ms");

            long maxAllowedHandles = Math.Max((long)Math.Ceiling(baselineHandles * 1.15), baselineHandles + 25L);
            Assert.True(
                finalHandles <= maxAllowedHandles,
                $"Worker 句柄数增长过多：baseline={baselineHandles}, final={finalHandles}, limit={maxAllowedHandles}");

            long maxAllowedMemory = Math.Max((long)(baselinePrivateBytes * 1.35), baselinePrivateBytes + (48L * 1024 * 1024));
            Assert.True(
                finalPrivateBytes <= maxAllowedMemory,
                $"Worker 私有字节增长过多：baseline={baselinePrivateBytes}, final={finalPrivateBytes}, limit={maxAllowedMemory}");
        }
    }

    private static async Task<string> WarmupAsync(McpStdioTestClient client, string windowRef, CancellationToken ct)
    {
        string latestRef = string.Empty;
        for (int i = 0; i < WarmupRounds; i++)
        {
            McpObserveResponse obs = await client.ObserveAsync(windowRef, ct: ct);
            Assert.Equal("Ok", obs.Status);
            McpObservedElement input = obs.Snapshot!.RequireByName("输入框", "Edit");
            latestRef = input.Ref;

            McpActResponse act = await client.ActAsync(
                windowRef,
                latestRef,
                "SetText",
                value: $"warmup-{i}",
                ct: ct);
            Assert.Equal("Ok", act.Envelope.Status);
        }

        await Task.Delay(2200, ct);
        return latestRef;
    }

    private static double Percentile(double[] samples, double percentile)
    {
        double[] sorted = (double[])samples.Clone();
        Array.Sort(sorted);
        if (sorted.Length == 0)
        {
            return 0;
        }

        double rank = (percentile / 100.0) * (sorted.Length - 1);
        int lower = (int)Math.Floor(rank);
        int upper = (int)Math.Ceiling(rank);
        if (lower == upper)
        {
            return sorted[lower];
        }

        double weight = rank - lower;
        return sorted[lower] + ((sorted[upper] - sorted[lower]) * weight);
    }
}
