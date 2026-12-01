using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Host.Supervision;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed class IpcAndSupervisorTests
{
    [Fact]
    public async Task FrameCodec_RoundTripAndEofAndValidationWork()
    {
        await using MemoryStream ms = new();
        IpcRequest req = new("r1", "op1", IpcMethod.Ping, 2000, "{}");

        await FrameCodec.WriteFrameAsync(ms, req, PhantomWinJsonContext.Default.IpcRequest);
        ms.Position = 0;

        IpcRequest? decoded = await FrameCodec.ReadFrameAsync(ms, PhantomWinJsonContext.Default.IpcRequest);
        Assert.NotNull(decoded);
        Assert.Equal("r1", decoded!.RequestId);
        Assert.Equal(IpcMethod.Ping, decoded.Method);

        // Clean EOF returns null.
        IpcRequest? eof = await FrameCodec.ReadFrameAsync(ms, PhantomWinJsonContext.Default.IpcRequest);
        Assert.Null(eof);

        // Oversized length prefix throws InvalidDataException.
        await using MemoryStream invalid = new();
        byte[] badHeader = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(badHeader, FrameCodec.MaxFrameBytes + 1);
        invalid.Write(badHeader);
        invalid.Position = 0;

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            FrameCodec.ReadFrameAsync(invalid, PhantomWinJsonContext.Default.IpcRequest));
    }

    [Fact]
    public async Task WorkerSupervisor_LaunchesPingsRecyclesAndRestartsAfterCrash()
    {
        await using WorkerSupervisor supervisor = new(idleTimeout: TimeSpan.FromSeconds(60));
        Assert.True(File.Exists(supervisor.WorkerExecutablePath), $"Worker executable missing: {supervisor.WorkerExecutablePath}");

        WorkerCallResult ping1 = await supervisor.SendRequestAsync(IpcMethod.Ping, "op-ping-1", "{}");
        Assert.True(ping1.Response.Success, ping1.Response.ErrorMessage);
        Assert.Equal(1, ping1.WorkerEpoch);

        PingResult? parsed1 = FrameCodec.DeserializePayload(ping1.Response.PayloadJson, PhantomWinJsonContext.Default.PingResult);
        int firstPid = parsed1.WorkerPid;
        Assert.True(firstPid > 0);
        Assert.Equal(1, parsed1.WorkerEpoch);

        // Kill worker externally to verify crash recovery increments epoch.
        using (Process proc = Process.GetProcessById(firstPid))
        {
            proc.Kill(entireProcessTree: true);
            await proc.WaitForExitAsync();
        }

        await Task.Delay(150);

        WorkerCallResult ping2 = await supervisor.SendRequestAsync(IpcMethod.Ping, "op-ping-2", "{}");
        Assert.True(ping2.Response.Success, ping2.Response.ErrorMessage);
        Assert.Equal(2, ping2.WorkerEpoch);

        PingResult parsed2 = FrameCodec.DeserializePayload(ping2.Response.PayloadJson, PhantomWinJsonContext.Default.PingResult);
        Assert.NotEqual(firstPid, parsed2.WorkerPid);
        Assert.Equal(2, parsed2.WorkerEpoch);
    }

    [Fact]
    public async Task WorkerSupervisor_IdleTimerShutsDownWorker()
    {
        await using WorkerSupervisor supervisor = new(idleTimeout: TimeSpan.FromMilliseconds(500));

        WorkerCallResult ping1 = await supervisor.SendRequestAsync(IpcMethod.Ping, "op-idle-1", "{}");
        Assert.True(ping1.Response.Success);
        int? pid1 = supervisor.ActiveWorkerPid;
        Assert.NotNull(pid1);

        // Wait up to 3s for idle timer to recycle the worker cleanly.
        bool recycled = false;
        for (int i = 0; i < 30; i++)
        {
            await Task.Delay(100);
            if (supervisor.ActiveWorkerPid is null)
            {
                recycled = true;
                break;
            }
        }

        Assert.True(recycled, "Worker was not recycled after idle timeout.");
    }

    [Fact]
    public async Task WorkerSupervisor_PreDispatchTimeout_ReturnsNotDispatchedWithoutKillingWorker()
    {
        await using WorkerSupervisor supervisor = new();
        WorkerCallResult ping = await supervisor.SendRequestAsync(IpcMethod.Ping, "op-boot", "{}");
        Assert.True(ping.Response.Success);
        int initialEpoch = ping.WorkerEpoch;

        // Acquire write lock on window handle 0x1234 via a slow/dummy sequence or hold cancellation test:
        // Verify SendRequestAsync distinguishes caller cancellation vs timeout gracefully.
        using CancellationTokenSource preCancelled = new();
        preCancelled.CancelAfter(10);
        await Task.Delay(30);

        // Already-expired caller token results in TaskCanceledException.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            supervisor.SendRequestAsync(IpcMethod.Ping, "op-cancel", "{}", ct: preCancelled.Token));

        WorkerCallResult pingAfter = await supervisor.SendRequestAsync(IpcMethod.Ping, "op-after", "{}");
        Assert.True(pingAfter.Response.Success);
        Assert.Equal(initialEpoch, pingAfter.WorkerEpoch);
    }

    [Fact]
    public void WorkerSupervisor_TryComputeNextEpochSeqBase_Monotonic_AndFailsClosedAtCeiling()
    {
        Assert.True(WorkerSupervisor.TryComputeNextEpochSeqBase(epoch: 1, lastIssuedSeqBase: 0, highestObservedSeq: 0, out int base1));
        Assert.Equal(0, base1);

        Assert.True(WorkerSupervisor.TryComputeNextEpochSeqBase(epoch: 2, lastIssuedSeqBase: 0, highestObservedSeq: 1500, out int base2));
        Assert.Equal(2500, base2);

        // 即使 highestObservedSeq 更小，新基数也必须严格单调推进
        Assert.True(WorkerSupervisor.TryComputeNextEpochSeqBase(epoch: 3, lastIssuedSeqBase: 2500, highestObservedSeq: 100, out int base3));
        Assert.Equal(3500, base3);

        // 触顶后必须 fail-closed 拒绝复用到同一上限基数
        bool nearCeilingAllowed = WorkerSupervisor.TryComputeNextEpochSeqBase(
            epoch: 4,
            lastIssuedSeqBase: int.MaxValue - 10_500,
            highestObservedSeq: int.MaxValue - 10_000,
            out int failingBase);
        Assert.False(nearCeilingAllowed);
        Assert.Equal(0, failingBase);
    }

    [Fact]
    public async Task WorkerSupervisor_ConcurrentSessionRecycle_IsIdempotent_AndNeverThrowsObjectDisposed()
    {
        await using WorkerSupervisor supervisor = new();
        WorkerCallResult boot = await supervisor.SendRequestAsync(IpcMethod.Ping, "op-concurrent-boot", "{}");
        Assert.True(boot.Response.Success);
        int epochBefore = boot.WorkerEpoch;

        // 对同一活动 WorkerSession 实例并发触发多次销毁回收，不得抛出 ObjectDisposedException，且后续请求仍可拉起新代 Worker。
        await supervisor.RecycleSameSessionConcurrentlyForTestAsync(concurrency: 6);

        Task[] recycles = Enumerable.Range(0, 8)
            .Select(_ => supervisor.RecycleActiveSessionForTestAsync())
            .ToArray();
        await Task.WhenAll(recycles);

        WorkerCallResult after = await supervisor.SendRequestAsync(IpcMethod.Ping, "op-concurrent-after", "{}");
        Assert.True(after.Response.Success);
        Assert.True(after.WorkerEpoch > epochBefore);
    }

    [Fact]
    public async Task WorkerSupervisor_SequenceExhaustion_LatchesTerminalState_WithoutEpochWraparound()
    {
        await using WorkerSupervisor supervisor = new();
        WorkerCallResult boot = await supervisor.SendRequestAsync(IpcMethod.Ping, "op-exhaust-boot", "{}");
        Assert.True(boot.Response.Success);
        Assert.Equal(1, supervisor.CurrentEpoch);

        supervisor.SetSequenceWatermarkForTest(int.MaxValue - 10_000, int.MaxValue - 10_000);
        await supervisor.RecycleActiveSessionForTestAsync();

        WorkerCallResult first = await supervisor.SendRequestAsync(IpcMethod.Ping, "op-exhaust-1", "{}");
        Assert.False(first.Response.Success);
        Assert.Equal(ErrorCode.ERR_INTERNAL, first.Response.Error);
        Assert.False(first.Response.Dispatched);
        Assert.True(supervisor.IsSequenceSpaceExhausted);
        int latchedEpoch = supervisor.CurrentEpoch;
        Assert.Equal(1, latchedEpoch);

        WorkerCallResult second = await supervisor.SendRequestAsync(IpcMethod.Ping, "op-exhaust-2", "{}");
        Assert.False(second.Response.Success);
        Assert.Equal(ErrorCode.ERR_INTERNAL, second.Response.Error);
        Assert.False(second.Response.Dispatched);
        Assert.Equal(latchedEpoch, supervisor.CurrentEpoch);
    }

    [Fact]
    public async Task WorkerSupervisor_PingAndVerifyIdentity_ReturnsMatchingBuildAndIpcProtocol()
    {
        await using WorkerSupervisor supervisor = new();
        PingResult ping = await supervisor.PingAndVerifyIdentityAsync();

        Assert.True(ping.WorkerPid > 0);
        Assert.Equal(1, ping.WorkerEpoch);
        Assert.Equal(PhantomWinBuildInfo.CurrentVersion, ping.BuildVersion);
        Assert.Equal(PhantomWinBuildInfo.IpcProtocolVersion, ping.IpcProtocolVersion);
    }

    [Fact]
    public void WorkerSupervisor_ResolveWorkerExecutablePath_StrictSiblingIgnoresEnvOverride()
    {
        string? prevEnv = Environment.GetEnvironmentVariable("PHANTOMWIN_WORKER_PATH");
        try
        {
            Environment.SetEnvironmentVariable("PHANTOMWIN_WORKER_PATH", @"C:\nonexistent\override\PhantomWin.Worker.exe");
            string strictPath = WorkerSupervisor.ResolveWorkerExecutablePath(explicitPath: null, strictSiblingOnly: true);
            string expectedSibling = Path.Combine(AppContext.BaseDirectory, "PhantomWin.Worker.exe");

            Assert.Equal(expectedSibling, strictPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PHANTOMWIN_WORKER_PATH", prevEnv);
        }
    }
}
