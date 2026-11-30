using System.Security.Cryptography;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Policy;

/// <summary>
/// 高危不可逆动作单次消费确认令牌池。
/// 默认有效期 15 秒，严格绑定 (WindowRef, ElementRef, ActionKind) 并保证原子单次消费。
/// </summary>
public sealed class ConfirmTokenStore
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(15);

    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _ttl;
    private readonly object _gate = new();
    private readonly Dictionary<string, TokenEntry> _tokens = new(StringComparer.Ordinal);

    public ConfirmTokenStore(TimeProvider? timeProvider = null, TimeSpan? ttl = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        TimeSpan effectiveTtl = ttl ?? DefaultTtl;
        if (effectiveTtl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "确认令牌有效期必须大于零。");
        }

        _ttl = effectiveTtl;
    }

    public int ActiveCount
    {
        get
        {
            lock (_gate)
            {
                PurgeExpiredLocked(_timeProvider.GetUtcNow());
                return _tokens.Count;
            }
        }
    }

    /// <summary>签发绑定到特定窗口、元素与动作的一次性确认短令牌（ctok_...）。</summary>
    public string IssueToken(
        WindowRef windowRef,
        ElementRef elementRef,
        ActionKind action,
        string? targetLabel) =>
        IssueToken(
            windowRef,
            elementRef,
            action,
            targetLabel,
            windowGeneration: 0,
            workerEpoch: 0,
            targetFingerprintHash: null,
            actionParametersHash: null);

    /// <summary>签发绑定到窗口代际、Worker 代际、元素指纹及参数摘要的强绑定一次性确认短令牌。</summary>
    public string IssueToken(
        WindowRef windowRef,
        ElementRef elementRef,
        ActionKind action,
        string? targetLabel,
        long windowGeneration,
        int workerEpoch,
        string? targetFingerprintHash,
        string? actionParametersHash)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        DateTimeOffset expiresAt = now + _ttl;
        string token = GenerateShortToken();
        var entry = new TokenEntry(
            windowRef,
            elementRef,
            action,
            NormalizeOptional(targetLabel),
            windowGeneration,
            workerEpoch,
            NormalizeOptional(targetFingerprintHash),
            NormalizeOptional(actionParametersHash),
            expiresAt);

        lock (_gate)
        {
            PurgeExpiredLocked(now);
            while (_tokens.ContainsKey(token))
            {
                token = GenerateShortToken();
            }

            _tokens[token] = entry;
        }

        return token;
    }

    /// <summary>
    /// 校验确认令牌是否存在、未过期且与 (windowRef, elementRef, action) 精确绑定；通过后立即原子销毁令牌。
    /// </summary>
    public bool TryConsumeToken(
        string? token,
        WindowRef windowRef,
        ElementRef elementRef,
        ActionKind action,
        out string? failureReason) =>
        TryConsumeTokenCore(
            token,
            windowRef,
            elementRef,
            action,
            expectedTargetLabel: null,
            windowGeneration: 0,
            workerEpoch: 0,
            targetFingerprintHash: null,
            actionParametersHash: null,
            validateExtendedBindings: false,
            allowCrossSnapshotFingerprintMatch: false,
            out failureReason);

    /// <summary>
    /// 校验确认令牌是否存在、未过期，并严格核对窗口/Worker 代际、目标标签、目标指纹及动作参数摘要；通过后立即原子销毁。
    /// </summary>
    public bool TryConsumeToken(
        string? token,
        WindowRef windowRef,
        ElementRef elementRef,
        ActionKind action,
        string? expectedTargetLabel,
        long windowGeneration,
        int workerEpoch,
        string? targetFingerprintHash,
        string? actionParametersHash,
        out string? failureReason,
        bool allowCrossSnapshotFingerprintMatch = false) =>
        TryConsumeTokenCore(
            token,
            windowRef,
            elementRef,
            action,
            expectedTargetLabel,
            windowGeneration,
            workerEpoch,
            targetFingerprintHash,
            actionParametersHash,
            validateExtendedBindings: true,
            allowCrossSnapshotFingerprintMatch,
            out failureReason);

    private bool TryConsumeTokenCore(
        string? token,
        WindowRef windowRef,
        ElementRef elementRef,
        ActionKind action,
        string? expectedTargetLabel,
        long windowGeneration,
        int workerEpoch,
        string? targetFingerprintHash,
        string? actionParametersHash,
        bool validateExtendedBindings,
        bool allowCrossSnapshotFingerprintMatch,
        out string? failureReason)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            failureReason = "确认令牌为空。";
            return false;
        }

        string trimmedToken = token.Trim();
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (!_tokens.TryGetValue(trimmedToken, out TokenEntry? entry))
            {
                failureReason = "确认令牌不存在或已被使用。";
                return false;
            }

            if (now >= entry.ExpiresAtUtc)
            {
                _tokens.Remove(trimmedToken);
                failureReason = "确认令牌已过期，请重新请求确认。";
                return false;
            }

            if (entry.WindowRef != windowRef)
            {
                failureReason = $"确认令牌绑定的窗口不匹配（期望 {entry.WindowRef}，实际 {windowRef}）。";
                return false;
            }

            if (entry.ElementRef != elementRef)
            {
                bool canMatchByFingerprint =
                    allowCrossSnapshotFingerprintMatch &&
                    validateExtendedBindings &&
                    entry.TargetFingerprintHash is not null &&
                    string.Equals(entry.TargetFingerprintHash, NormalizeOptional(targetFingerprintHash), StringComparison.Ordinal);

                if (!canMatchByFingerprint)
                {
                    failureReason = $"确认令牌绑定的元素不匹配（期望 {entry.ElementRef}，实际 {elementRef}）。";
                    return false;
                }
            }

            if (entry.Action != action)
            {
                failureReason = $"确认令牌绑定的动作不匹配（期望 {entry.Action}，实际 {action}）。";
                return false;
            }

            if (validateExtendedBindings)
            {
                string? normalizedLabel = NormalizeOptional(expectedTargetLabel);
                if ((entry.TargetLabel is not null || normalizedLabel is not null) &&
                    !string.Equals(entry.TargetLabel, normalizedLabel, StringComparison.Ordinal))
                {
                    failureReason = "确认令牌绑定的目标标签与当前元素不一致。";
                    return false;
                }

                if (entry.WindowGeneration > 0 && windowGeneration != entry.WindowGeneration)
                {
                    failureReason = $"确认令牌绑定的窗口代际不匹配（期望 gen={entry.WindowGeneration}，实际 gen={windowGeneration}）。";
                    return false;
                }

                if (entry.WorkerEpoch > 0 && workerEpoch != entry.WorkerEpoch)
                {
                    failureReason = $"确认令牌绑定的 Worker 代际不匹配（期望 epoch={entry.WorkerEpoch}，实际 epoch={workerEpoch}）。";
                    return false;
                }

                string? normalizedFp = NormalizeOptional(targetFingerprintHash);
                if (entry.TargetFingerprintHash is not null &&
                    !string.Equals(entry.TargetFingerprintHash, normalizedFp, StringComparison.Ordinal))
                {
                    failureReason = "确认令牌绑定的元素指纹摘要不一致。";
                    return false;
                }

                string? normalizedParams = NormalizeOptional(actionParametersHash);
                if (entry.ActionParametersHash is not null &&
                    !string.Equals(entry.ActionParametersHash, normalizedParams, StringComparison.Ordinal))
                {
                    failureReason = "确认令牌绑定的动作参数摘要不一致。";
                    return false;
                }
            }

            _tokens.Remove(trimmedToken);
            failureReason = null;
            return true;
        }
    }

    private void PurgeExpiredLocked(DateTimeOffset now)
    {
        if (_tokens.Count == 0)
        {
            return;
        }

        List<string>? expired = null;
        foreach ((string key, TokenEntry value) in _tokens)
        {
            if (now >= value.ExpiresAtUtc)
            {
                expired ??= [];
                expired.Add(key);
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (string key in expired)
        {
            _tokens.Remove(key);
        }
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string GenerateShortToken()
    {
        Span<byte> bytes = stackalloc byte[12];
        RandomNumberGenerator.Fill(bytes);
        return "ctok_" + Convert.ToHexStringLower(bytes);
    }

    private sealed record TokenEntry(
        WindowRef WindowRef,
        ElementRef ElementRef,
        ActionKind Action,
        string? TargetLabel,
        long WindowGeneration,
        int WorkerEpoch,
        string? TargetFingerprintHash,
        string? ActionParametersHash,
        DateTimeOffset ExpiresAtUtc);
}
