using System.IO;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Host.Audit;
using PhantomWin.Host.Ledger;
using Xunit;

namespace PhantomWin.Tests.Unit;

public sealed class OperationLedgerTests : IDisposable
{
    private readonly string _tempDir;

    public OperationLedgerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"PhantomWin.LedgerTests.{Guid.NewGuid():N}");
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

    [Fact]
    public void OperationLedger_TracksStateTransitions_LateGuardEvents_AndReloadsFromDisk()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 11, 26, 19, 0, 0, TimeSpan.Zero));
        var ledger = new OperationLedger(_tempDir, clock);

        var envCreated = new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, "op-1", new WindowRef("w_1"), 1, 1);
        OperationLedgerEntry created = ledger.Create("op-1", envCreated);
        Assert.Equal(LedgerState.Created, created.State);
        Assert.False(created.Dispatched);

        ledger.MarkAdmitted("op-1");
        ledger.MarkDispatched("op-1", workerEpoch: 2);
        Assert.True(ledger.TryGet("op-1", out OperationLedgerEntry? dispatchedEntry));
        Assert.Equal(LedgerState.Dispatched, dispatchedEntry!.State);
        Assert.True(dispatchedEntry.Dispatched);
        Assert.Equal(2, dispatchedEntry.Envelope.WorkerEpoch);

        clock.Advance(TimeSpan.FromMilliseconds(40));
        var doneEnv = envCreated with { WorkerEpoch = 2 };
        ledger.Complete("op-1", LedgerState.Confirmed, doneEnv, dispatched: true, confirmed: true);

        var lateEvent = new GuardEventRecord(
            Sequence: 42,
            TimestampUtc: clock.GetUtcNow(),
            MonotonicMicroseconds: 123456,
            Kind: GuardEventKind.ForegroundChanged,
            Pid: 8888,
            Hwnd: 0x2000,
            ProcessName: "Fixture.Win32Raw.exe",
            CursorX: 0,
            CursorY: 0,
            HCursor: 0,
            Detail: "delayed focus-bounce");

        OperationLedgerEntry? afterLate = ledger.AppendLateGuardEvents("op-1", [lateEvent], globalFrozen: true);
        Assert.NotNull(afterLate);
        Assert.Single(afterLate!.LateGuardEvents);
        Assert.True(afterLate.GlobalFrozen);

        // 从磁盘重新加载验证持久化
        var reloaded = new OperationLedger(_tempDir, clock);
        Assert.True(reloaded.TryGet("op-1", out OperationLedgerEntry? persisted));
        Assert.Equal(LedgerState.Confirmed, persisted!.State);
        Assert.Single(persisted.LateGuardEvents);
        Assert.Equal(42, persisted.LateGuardEvents[0].Sequence);
        Assert.True(persisted.GlobalFrozen);
    }

    [Fact]
    public void OperationLedger_IdempotencyCache_PersistsAndReloads()
    {
        var ledger = new OperationLedger(_tempDir);
        const string key = "idem-001";

        Assert.False(ledger.TryGetIdempotentResult(key, out _));
        ledger.StoreIdempotentResult(key, "op-99", "{\"ok\":true}");

        Assert.True(ledger.TryGetIdempotentResult(key, out string? cached));
        Assert.Equal("{\"ok\":true}", cached);

        var reloaded = new OperationLedger(_tempDir);
        Assert.True(reloaded.TryGetIdempotentResult(key, out string? reloadedCached));
        Assert.Equal("{\"ok\":true}", reloadedCached);
    }

    [Fact]
    public void AuditLogger_RedactsPasswordValues_AndTruncatesLongPreviews()
    {
        string auditFile = Path.Combine(_tempDir, "audit.jsonl");
        var logger = new AuditLogger(auditFile);

        logger.Log("act", "op-secret", "w_1", "SetText", "s1:e5", "SuperSecret123!", isSensitivePassword: true, "Rejected", "ERR_SENSITIVE_TARGET", 1.25);
        logger.Log("act", "op-long", "w_1", "SetText", "s1:e2", new string('A', 120), isSensitivePassword: false, "Ok", "None", 5.5);

        string content = File.ReadAllText(auditFile);
        Assert.DoesNotContain("SuperSecret123!", content, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", content, StringComparison.Ordinal);
        Assert.Contains(new string('A', AuditLogger.MaxValuePreviewLength) + "...", content, StringComparison.Ordinal);
    }

    [Fact]
    public void OperationLedger_AtomicIdempotencyReservation_ParamMismatch_TtlAndCrashRecovery()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 11, 26, 20, 0, 0, TimeSpan.Zero));
        var ledger = new OperationLedger(_tempDir, clock, TimeSpan.FromMinutes(10));

        const string key = "idem-atomic-1";
        const string digestA = "sha-a";
        const string digestB = "sha-b";

        Assert.Equal(
            IdempotencyReserveOutcome.Reserved,
            ledger.TryReserveIdempotencyKey(key, "op-1", digestA, out _, out string? op1));
        Assert.Equal("op-1", op1);

        // 并发同参数冲突 -> InFlightDuplicate；异参冲突 -> ParameterMismatch
        Assert.Equal(
            IdempotencyReserveOutcome.InFlightDuplicate,
            ledger.TryReserveIdempotencyKey(key, "op-2", digestA, out _, out string? dupOp));
        Assert.Equal("op-1", dupOp);
        Assert.Equal(
            IdempotencyReserveOutcome.ParameterMismatch,
            ledger.TryReserveIdempotencyKey(key, "op-3", digestB, out _, out _));

        // 派发前释放占位后可重新预订
        ledger.ReleaseIdempotencyReservation(key, "op-1");
        Assert.Equal(
            IdempotencyReserveOutcome.Reserved,
            ledger.TryReserveIdempotencyKey(key, "op-4", digestA, out _, out _));

        // 派发后落盘 InFlight + Dispatched 账本 -> 模拟崩溃重启恢复为 Unknown
        var env = new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, "op-4", new WindowRef("w_1"), 1, 1);
        ledger.Create("op-4", env);
        ledger.MarkDispatched("op-4", workerEpoch: 1);
        ledger.MarkIdempotencyDispatched(key, "op-4", digestA);

        var restarted = new OperationLedger(_tempDir, clock, TimeSpan.FromMinutes(10));
        Assert.True(restarted.TryGet("op-4", out OperationLedgerEntry? recovered));
        Assert.Equal(LedgerState.Unknown, recovered!.State);
        Assert.Equal(OperationStatus.UnknownOutcome, recovered.Envelope.Status);
        Assert.Equal(ErrorCode.ERR_WORKER_RESTARTED, recovered.Envelope.Reason);
        Assert.Equal(
            IdempotencyReserveOutcome.InFlightDuplicate,
            restarted.TryReserveIdempotencyKey(key, "op-5", digestA, out _, out _));

        // 完成后命中 CompletedHit，超过 TTL 后失效
        restarted.StoreIdempotentResult(key, "op-4", "{\"status\":\"Ok\"}", digestA);
        Assert.Equal(
            IdempotencyReserveOutcome.CompletedHit,
            restarted.TryReserveIdempotencyKey(key, "op-6", digestA, out string? cached, out _));
        Assert.Equal("{\"status\":\"Ok\"}", cached);

        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(
            IdempotencyReserveOutcome.Reserved,
            restarted.TryReserveIdempotencyKey(key, "op-7", digestB, out _, out _));
    }

    [Fact]
    public void Idempotency_PersistedInFlightReleaseTombstone_And_InFlightTtlExpiration()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero));
        var ledger = new OperationLedger(_tempDir, clock, TimeSpan.FromMinutes(10));

        const string keyReleased = "idem-release-tombstone";
        const string digestA = "digest-release-a";
        Assert.Equal(
            IdempotencyReserveOutcome.Reserved,
            ledger.TryReserveIdempotencyKey(keyReleased, "op-rel-1", digestA, out _, out _));

        ledger.MarkIdempotencyDispatched(keyReleased, "op-rel-1", digestA);
        ledger.ReleaseIdempotencyReservation(keyReleased, "op-rel-1");

        // 同一实例与重启加载后，已释放的持久化 InFlight 占位均可重新预订
        Assert.Equal(
            IdempotencyReserveOutcome.Reserved,
            ledger.TryReserveIdempotencyKey(keyReleased, "op-rel-2", digestA, out _, out _));

        var afterReleaseRestart = new OperationLedger(_tempDir, clock, TimeSpan.FromMinutes(10));
        Assert.Equal(
            IdempotencyReserveOutcome.Reserved,
            afterReleaseRestart.TryReserveIdempotencyKey(keyReleased, "op-rel-3", digestA, out _, out _));

        // 遗留 InFlight 占位超过 TTL 后也必须自动失效
        const string keyExpired = "idem-inflight-ttl";
        Assert.Equal(
            IdempotencyReserveOutcome.Reserved,
            afterReleaseRestart.TryReserveIdempotencyKey(keyExpired, "op-exp-1", digestA, out _, out _));
        afterReleaseRestart.MarkIdempotencyDispatched(keyExpired, "op-exp-1", digestA);

        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.Equal(
            IdempotencyReserveOutcome.Reserved,
            afterReleaseRestart.TryReserveIdempotencyKey(keyExpired, "op-exp-2", digestA, out _, out _));
    }

    [Fact]
    public void Complete_WithFlowStepReceipts_PersistsAndReloadsPerStepTerminalFacts()
    {
        var clock = new TestTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        var ledger = new OperationLedger(_tempDir, clock);

        FlowStepReceipt[] receipts =
        [
            new(0, "launch_app", "w_1", OperationStatus.Ok, ErrorCode.None, Dispatched: true, Confirmed: true, SkippedOptional: false, StepOperationId: "op-step-0", Tier: null),
            new(1, "find_and_act", "w_1", OperationStatus.Rejected, ErrorCode.ERR_STALE_TARGET, Dispatched: false, Confirmed: false, SkippedOptional: true, StepOperationId: "op-step-1", Tier: "Tier1")
        ];
        var env = new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, "op-flow-1", new WindowRef("w_1"), 0, 1);

        OperationLedgerEntry saved = ledger.Complete(
            "op-flow-1",
            LedgerState.Confirmed,
            env,
            dispatched: true,
            confirmed: false,
            globalFrozen: false,
            persistToDisk: true,
            flowSteps: receipts);

        Assert.NotNull(saved.FlowSteps);
        Assert.Equal(2, saved.FlowSteps!.Count);
        Assert.False(saved.Confirmed);

        var reloaded = new OperationLedger(_tempDir, clock);
        Assert.True(reloaded.TryGet("op-flow-1", out OperationLedgerEntry? restored));
        Assert.NotNull(restored?.FlowSteps);
        Assert.Equal(2, restored!.FlowSteps!.Count);
        Assert.Equal("launch_app", restored.FlowSteps[0].Kind);
        Assert.True(restored.FlowSteps[0].Confirmed);
        Assert.True(restored.FlowSteps[1].SkippedOptional);
        Assert.False(restored.FlowSteps[1].Dispatched);
    }

    private sealed class TestTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = initialUtc;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan delta) => _now += delta;
    }
}
