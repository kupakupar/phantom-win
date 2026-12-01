using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Host.Ledger;

public enum IdempotencyReserveOutcome
{
    Reserved = 0,
    CompletedHit = 1,
    InFlightDuplicate = 2,
    ParameterMismatch = 3
}

/// <summary>
/// 持久化操作账本：跟踪单次 MCP 写/超长观测操作的生命周期状态（Created/Admitted/Dispatched/Confirmed/Failed/Unknown），
/// 支持追加后台 2s 尾窗迟到 Guard 入侵事件，并维护基于 idempotencyKey 的幂等响应缓存。
/// </summary>
public sealed class OperationLedger
{
    public const string LedgerDirEnvVar = "PHANTOMWIN_LEDGER_DIR";
    public static readonly TimeSpan DefaultIdempotencyTtl = TimeSpan.FromHours(24);
    private const string LedgerFileName = "operations.jsonl";
    private const string IdempotencyFileName = "idempotency.jsonl";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _ledgerDirectory;
    private readonly string _ledgerFilePath;
    private readonly string _idempotencyFilePath;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _idempotencyTtl;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, OperationLedgerEntry> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IdempotencyEntry> _idempotency = new(StringComparer.Ordinal);
    private readonly HashSet<string> _persistedInFlightKeys = new(StringComparer.Ordinal);

    public OperationLedger(string? ledgerDirectory = null, TimeProvider? timeProvider = null, TimeSpan? idempotencyTtl = null)
    {
        _ledgerDirectory = ResolveLedgerDirectory(ledgerDirectory);
        _ledgerFilePath = Path.Combine(_ledgerDirectory, LedgerFileName);
        _idempotencyFilePath = Path.Combine(_ledgerDirectory, IdempotencyFileName);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _idempotencyTtl = idempotencyTtl is { } ttl && ttl > TimeSpan.Zero ? ttl : DefaultIdempotencyTtl;
        LoadFromDiskLocked();
    }

    public string LedgerDirectory => _ledgerDirectory;

    public string LedgerFilePath => _ledgerFilePath;

    public static string ResolveLedgerDirectory(string? explicitDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
        {
            return Path.GetFullPath(explicitDirectory.Trim());
        }

        string? envDir = Environment.GetEnvironmentVariable(LedgerDirEnvVar);
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            return Path.GetFullPath(envDir.Trim());
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "PhantomWin", "ledger");
    }

    public OperationLedgerEntry Create(string operationId, OperationEnvelope envelope, bool globalFrozen = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentNullException.ThrowIfNull(envelope);

        DateTimeOffset now = _timeProvider.GetUtcNow();
        var entry = new OperationLedgerEntry(
            OperationId: operationId,
            State: LedgerState.Created,
            Envelope: envelope,
            Dispatched: false,
            Confirmed: false,
            CreatedAtUtc: now,
            UpdatedAtUtc: now,
            LateGuardEvents: [],
            GlobalFrozen: globalFrozen);

        lock (_sync)
        {
            _entries[operationId] = entry;
            AppendJsonLineLocked(_ledgerFilePath, JsonSerializer.Serialize(entry, JsonOptions));
        }

        return entry;
    }

    public OperationLedgerEntry MarkAdmitted(string operationId, OperationEnvelope? envelope = null, bool globalFrozen = false)
    {
        return TransitionLocked(
            operationId,
            LedgerState.Admitted,
            envelope,
            dispatched: null,
            confirmed: null,
            globalFrozen: globalFrozen);
    }

    public OperationLedgerEntry MarkDispatched(string operationId, int workerEpoch, bool globalFrozen = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);

        lock (_sync)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (!_entries.TryGetValue(operationId, out OperationLedgerEntry? current))
            {
                current = CreateDefaultLocked(operationId, now, globalFrozen);
            }

            OperationEnvelope nextEnvelope = current.Envelope with { WorkerEpoch = workerEpoch > 0 ? workerEpoch : current.Envelope.WorkerEpoch };
            OperationLedgerEntry updated = current with
            {
                State = LedgerState.Dispatched,
                Envelope = nextEnvelope,
                Dispatched = true,
                UpdatedAtUtc = now,
                GlobalFrozen = globalFrozen
            };

            _entries[operationId] = updated;
            AppendJsonLineLocked(_ledgerFilePath, JsonSerializer.Serialize(updated, JsonOptions));
            return updated;
        }
    }

    public OperationLedgerEntry Complete(
        string operationId,
        LedgerState state,
        OperationEnvelope envelope,
        bool dispatched,
        bool confirmed,
        IReadOnlyList<GuardEventRecord>? guardEvents = null,
        bool globalFrozen = false,
        bool persistToDisk = true,
        IReadOnlyList<FlowStepReceipt>? flowSteps = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentNullException.ThrowIfNull(envelope);

        lock (_sync)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            DateTimeOffset createdAt = _entries.TryGetValue(operationId, out OperationLedgerEntry? existing)
                ? existing.CreatedAtUtc
                : now;

            IReadOnlyList<GuardEventRecord> mergedEvents = MergeEvents(existing?.LateGuardEvents, guardEvents);
            var completed = new OperationLedgerEntry(
                OperationId: operationId,
                State: state,
                Envelope: envelope,
                Dispatched: dispatched,
                Confirmed: confirmed,
                CreatedAtUtc: createdAt,
                UpdatedAtUtc: now,
                LateGuardEvents: mergedEvents,
                GlobalFrozen: globalFrozen,
                FlowSteps: flowSteps ?? existing?.FlowSteps);

            _entries[operationId] = completed;
            if (persistToDisk)
            {
                AppendJsonLineLocked(_ledgerFilePath, JsonSerializer.Serialize(completed, JsonOptions));
            }
            return completed;
        }
    }

    public OperationLedgerEntry? AppendLateGuardEvents(
        string operationId,
        IReadOnlyList<GuardEventRecord> lateEvents,
        bool globalFrozen)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentNullException.ThrowIfNull(lateEvents);

        lock (_sync)
        {
            if (!_entries.TryGetValue(operationId, out OperationLedgerEntry? existing))
            {
                return null;
            }

            IReadOnlyList<GuardEventRecord> merged = MergeEvents(existing.LateGuardEvents, lateEvents);
            if (merged.Count == existing.LateGuardEvents.Count && existing.GlobalFrozen == globalFrozen)
            {
                return existing;
            }

            OperationLedgerEntry updated = existing with
            {
                UpdatedAtUtc = _timeProvider.GetUtcNow(),
                LateGuardEvents = merged,
                GlobalFrozen = globalFrozen
            };

            _entries[operationId] = updated;
            AppendJsonLineLocked(_ledgerFilePath, JsonSerializer.Serialize(updated, JsonOptions));
            return updated;
        }
    }

    public bool TryGet(string operationId, out OperationLedgerEntry? entry)
    {
        entry = null;
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return false;
        }

        lock (_sync)
        {
            return _entries.TryGetValue(operationId.Trim(), out entry);
        }
    }

    public bool TryGetIdempotentResult(string idempotencyKey, out string? responseJson)
    {
        responseJson = null;
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return false;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_sync)
        {
            string normalizedKey = idempotencyKey.Trim();
            if (_idempotency.TryGetValue(normalizedKey, out IdempotencyEntry? cached))
            {
                if (!cached.InFlight && cached.ExpiresAtUtc.HasValue && now >= cached.ExpiresAtUtc.Value)
                {
                    _idempotency.Remove(normalizedKey);
                    return false;
                }

                if (!cached.InFlight && !string.IsNullOrWhiteSpace(cached.ResponseJson))
                {
                    responseJson = cached.ResponseJson;
                    return true;
                }
            }

            return false;
        }
    }

    public IdempotencyReserveOutcome TryReserveIdempotencyKey(
        string idempotencyKey,
        string operationId,
        string requestDigest,
        out string? existingResponseJson,
        out string? existingOperationId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(requestDigest);

        string normalizedKey = idempotencyKey.Trim();
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            if (_idempotency.TryGetValue(normalizedKey, out IdempotencyEntry? existing))
            {
                if (existing.ExpiresAtUtc.HasValue && now >= existing.ExpiresAtUtc.Value)
                {
                    _idempotency.Remove(normalizedKey);
                    _persistedInFlightKeys.Remove(normalizedKey);
                }
                else
                {
                    if (!string.IsNullOrWhiteSpace(existing.RequestDigest) &&
                        !string.Equals(existing.RequestDigest, requestDigest, StringComparison.Ordinal))
                    {
                        existingResponseJson = null;
                        existingOperationId = existing.OperationId;
                        return IdempotencyReserveOutcome.ParameterMismatch;
                    }

                    if (existing.InFlight || string.IsNullOrWhiteSpace(existing.ResponseJson))
                    {
                        existingResponseJson = existing.ResponseJson;
                        existingOperationId = existing.OperationId;
                        return IdempotencyReserveOutcome.InFlightDuplicate;
                    }

                    existingResponseJson = existing.ResponseJson;
                    existingOperationId = existing.OperationId;
                    return IdempotencyReserveOutcome.CompletedHit;
                }
            }

            _idempotency[normalizedKey] = new IdempotencyEntry(
                IdempotencyKey: normalizedKey,
                OperationId: operationId,
                ResponseJson: null,
                StoredAtUtc: now,
                RequestDigest: requestDigest,
                InFlight: true,
                ExpiresAtUtc: now + _idempotencyTtl);

            existingResponseJson = null;
            existingOperationId = operationId;
            return IdempotencyReserveOutcome.Reserved;
        }
    }

    public void MarkIdempotencyDispatched(string idempotencyKey, string operationId, string requestDigest)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return;
        }

        string normalizedKey = idempotencyKey.Trim();
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            var entry = new IdempotencyEntry(
                IdempotencyKey: normalizedKey,
                OperationId: operationId,
                ResponseJson: null,
                StoredAtUtc: now,
                RequestDigest: requestDigest,
                InFlight: true,
                ExpiresAtUtc: now + _idempotencyTtl);

            _idempotency[normalizedKey] = entry;
            _persistedInFlightKeys.Add(normalizedKey);
            AppendJsonLineLocked(_idempotencyFilePath, JsonSerializer.Serialize(entry, JsonOptions));
        }
    }

    public void ReleaseIdempotencyReservation(string idempotencyKey, string operationId)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
        {
            return;
        }

        string normalizedKey = idempotencyKey.Trim();
        lock (_sync)
        {
            if (_idempotency.TryGetValue(normalizedKey, out IdempotencyEntry? entry) &&
                entry.InFlight &&
                string.IsNullOrWhiteSpace(entry.ResponseJson) &&
                string.Equals(entry.OperationId, operationId, StringComparison.Ordinal))
            {
                _idempotency.Remove(normalizedKey);
                if (_persistedInFlightKeys.Remove(normalizedKey))
                {
                    var tombstone = new IdempotencyEntry(
                        IdempotencyKey: normalizedKey,
                        OperationId: operationId,
                        ResponseJson: null,
                        StoredAtUtc: _timeProvider.GetUtcNow(),
                        RequestDigest: entry.RequestDigest,
                        InFlight: false,
                        ExpiresAtUtc: null);
                    AppendJsonLineLocked(_idempotencyFilePath, JsonSerializer.Serialize(tombstone, JsonOptions));
                }
            }
        }
    }

    public void StoreIdempotentResult(string idempotencyKey, string operationId, string responseJson, string? requestDigest = null)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || string.IsNullOrWhiteSpace(responseJson))
        {
            return;
        }

        string normalizedKey = idempotencyKey.Trim();
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            string? effectiveDigest = !string.IsNullOrWhiteSpace(requestDigest)
                ? requestDigest
                : (_idempotency.TryGetValue(normalizedKey, out IdempotencyEntry? existing) ? existing.RequestDigest : null);

            var record = new IdempotencyEntry(
                IdempotencyKey: normalizedKey,
                OperationId: operationId,
                ResponseJson: responseJson,
                StoredAtUtc: now,
                RequestDigest: effectiveDigest,
                InFlight: false,
                ExpiresAtUtc: now + _idempotencyTtl);

            _idempotency[normalizedKey] = record;
            _persistedInFlightKeys.Remove(normalizedKey);
            AppendJsonLineLocked(_idempotencyFilePath, JsonSerializer.Serialize(record, JsonOptions));
        }
    }

    public IReadOnlyList<OperationLedgerEntry> GetAll()
    {
        lock (_sync)
        {
            return _entries.Values.OrderBy(e => e.CreatedAtUtc).ToArray();
        }
    }

    private OperationLedgerEntry TransitionLocked(
        string operationId,
        LedgerState nextState,
        OperationEnvelope? envelope,
        bool? dispatched,
        bool? confirmed,
        bool globalFrozen)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);

        lock (_sync)
        {
            DateTimeOffset now = _timeProvider.GetUtcNow();
            if (!_entries.TryGetValue(operationId, out OperationLedgerEntry? current))
            {
                current = CreateDefaultLocked(operationId, now, globalFrozen);
            }

            OperationLedgerEntry updated = current with
            {
                State = nextState,
                Envelope = envelope ?? current.Envelope,
                Dispatched = dispatched ?? current.Dispatched,
                Confirmed = confirmed ?? current.Confirmed,
                UpdatedAtUtc = now,
                GlobalFrozen = globalFrozen
            };

            _entries[operationId] = updated;
            AppendJsonLineLocked(_ledgerFilePath, JsonSerializer.Serialize(updated, JsonOptions));
            return updated;
        }
    }

    private OperationLedgerEntry CreateDefaultLocked(string operationId, DateTimeOffset now, bool globalFrozen)
    {
        var envelope = new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, operationId, null, 0, 0);
        return new OperationLedgerEntry(
            OperationId: operationId,
            State: LedgerState.Created,
            Envelope: envelope,
            Dispatched: false,
            Confirmed: false,
            CreatedAtUtc: now,
            UpdatedAtUtc: now,
            LateGuardEvents: [],
            GlobalFrozen: globalFrozen);
    }

    private static IReadOnlyList<GuardEventRecord> MergeEvents(
        IReadOnlyList<GuardEventRecord>? existing,
        IReadOnlyList<GuardEventRecord>? incoming)
    {
        if ((existing is null || existing.Count == 0) && (incoming is null || incoming.Count == 0))
        {
            return [];
        }

        var bySeq = new SortedDictionary<long, GuardEventRecord>();
        if (existing is not null)
        {
            foreach (GuardEventRecord item in existing)
            {
                bySeq[item.Sequence] = item;
            }
        }

        if (incoming is not null)
        {
            foreach (GuardEventRecord item in incoming)
            {
                bySeq[item.Sequence] = item;
            }
        }

        return bySeq.Values.ToArray();
    }

    private void LoadFromDiskLocked()
    {
        if (File.Exists(_ledgerFilePath))
        {
            foreach (string line in File.ReadLines(_ledgerFilePath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    OperationLedgerEntry? entry = JsonSerializer.Deserialize<OperationLedgerEntry>(line, JsonOptions);
                    if (entry is not null && !string.IsNullOrWhiteSpace(entry.OperationId))
                    {
                        _entries[entry.OperationId] = entry;
                    }
                }
                catch
                {
                }
            }
        }

        if (File.Exists(_idempotencyFilePath))
        {
            foreach (string line in File.ReadLines(_idempotencyFilePath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                try
                {
                    IdempotencyEntry? entry = JsonSerializer.Deserialize<IdempotencyEntry>(line, JsonOptions);
                    if (entry is not null && !string.IsNullOrWhiteSpace(entry.IdempotencyKey))
                    {
                        if (!entry.InFlight && string.IsNullOrWhiteSpace(entry.ResponseJson))
                        {
                            _idempotency.Remove(entry.IdempotencyKey);
                            _persistedInFlightKeys.Remove(entry.IdempotencyKey);
                        }
                        else
                        {
                            _idempotency[entry.IdempotencyKey] = entry;
                            if (entry.InFlight && string.IsNullOrWhiteSpace(entry.ResponseJson))
                            {
                                _persistedInFlightKeys.Add(entry.IdempotencyKey);
                            }
                            else
                            {
                                _persistedInFlightKeys.Remove(entry.IdempotencyKey);
                            }
                        }
                    }
                }
                catch
                {
                }
            }
        }

        // 崩溃恢复：若重启后仍停留在 Dispatched 中间态，强制升级为 UnknownOutcome/Unknown，禁止自动重派。
        foreach (string opId in _entries.Keys.ToArray())
        {
            OperationLedgerEntry current = _entries[opId];
            if (current.State == LedgerState.Dispatched)
            {
                _entries[opId] = current with
                {
                    State = LedgerState.Unknown,
                    Envelope = current.Envelope with
                    {
                        Status = OperationStatus.UnknownOutcome,
                        Reason = ErrorCode.ERR_WORKER_RESTARTED
                    },
                    Confirmed = false
                };
            }
        }
    }

    private void AppendJsonLineLocked(string filePath, string jsonLine)
    {
        Directory.CreateDirectory(_ledgerDirectory);
        using FileStream fs = new(filePath, FileMode.Append, FileAccess.Write, FileShare.Read);
        using StreamWriter writer = new(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.WriteLine(jsonLine);
        writer.Flush();
    }

    private sealed record IdempotencyEntry(
        string IdempotencyKey,
        string OperationId,
        string? ResponseJson,
        DateTimeOffset StoredAtUtc,
        string? RequestDigest = null,
        bool InFlight = false,
        DateTimeOffset? ExpiresAtUtc = null);
}
