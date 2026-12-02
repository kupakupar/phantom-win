using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Ocr;

public sealed partial class OcrToElementMapper
{
    /// <summary>
    /// 批量交叉确认一帧中的多条 OCR 结果，并自动拒收指向同一个 UIA 元素的重复或冲突绑定。
    /// </summary>
    public Task<IReadOnlyList<OcrBoundTarget>> BindBatchAsync(
        IReadOnlyList<OcrLineHit> hits,
        FrameGeometry geometry,
        UiaElementFromPointAsync? elementFromPointAsync = null,
        IReadOnlyList<ObservedElement>? candidateElements = null,
        FrameTrust frameTrust = FrameTrust.Trusted,
        long? expectedWindowGeneration = null,
        CancellationToken ct = default) =>
        BindBatchCoreAsync(
            hits,
            geometry,
            elementFromPointAsync,
            detailedPointProbeAsync: null,
            candidateElements,
            frameTrust,
            expectedWindowGeneration,
            ct);

    /// <summary>
    /// 批量交叉确认一帧中的多条 OCR 结果（使用带明确边界状态的详细 UIA 点位探针）。
    /// </summary>
    public Task<IReadOnlyList<OcrBoundTarget>> BindBatchAsync(
        IReadOnlyList<OcrLineHit> hits,
        FrameGeometry geometry,
        UiaDetailedPointProbeAsync detailedPointProbeAsync,
        IReadOnlyList<ObservedElement>? candidateElements = null,
        FrameTrust frameTrust = FrameTrust.Trusted,
        long? expectedWindowGeneration = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(detailedPointProbeAsync);
        return BindBatchCoreAsync(
            hits,
            geometry,
            elementFromPointAsync: null,
            detailedPointProbeAsync,
            candidateElements,
            frameTrust,
            expectedWindowGeneration,
            ct);
    }

    /// <summary>
    /// 两阶段批量交叉确认：Phase 1 单次批量探测所有有效行中心点，
    /// Phase 2 仅对中心点命中有效可交互控件且通过边界/文本初筛的候选行执行单次批量侧分位探针，
    /// 将 3N 次跨线程串行 UIA RPC 压缩为 1~2 次批处理往返。
    /// </summary>
    public async Task<IReadOnlyList<OcrBoundTarget>> BindBatchAsync(
        IReadOnlyList<OcrLineHit> hits,
        FrameGeometry geometry,
        UiaBatchDetailedPointProbeAsync batchDetailedPointProbeAsync,
        IReadOnlyList<ObservedElement>? candidateElements = null,
        FrameTrust frameTrust = FrameTrust.Trusted,
        long? expectedWindowGeneration = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(hits);
        ArgumentNullException.ThrowIfNull(geometry);
        ArgumentNullException.ThrowIfNull(batchDetailedPointProbeAsync);
        if (hits.Count == 0)
        {
            return Array.Empty<OcrBoundTarget>();
        }

        ct.ThrowIfCancellationRequested();

        var rawResults = new OcrBoundTarget[hits.Count];
        var regions = new MappedOcrRegion[hits.Count];
        var validIndices = new List<int>(hits.Count);

        for (int i = 0; i < hits.Count; i++)
        {
            OcrLineHit hit = hits[i];
            MappedOcrRegion region = MapRegion(hit.Text, hit.TopLeft, hit.BottomRight, geometry);
            regions[i] = region;

            if (TryPreValidateRegion(region, hit.TopLeft, hit.BottomRight, frameTrust, out OcrBoundTarget? preRejected))
            {
                rawResults[i] = preRejected!;
                continue;
            }

            validIndices.Add(i);
        }

        if (validIndices.Count > 0)
        {
            CandidateSnapshotIndex? candidateIndex = candidateElements is not null
                ? CandidateSnapshotIndex.Build(candidateElements, expectedWindowGeneration)
                : null;

            // Phase 1：所有有效 OCR 行中心点一次性打包探测。
            var centerPoints = new ScreenPx[validIndices.Count];
            for (int k = 0; k < validIndices.Count; k++)
            {
                centerPoints[k] = regions[validIndices[k]].ScreenCenter;
            }

            IReadOnlyList<UiaPointProbeResult> centerProbeResults =
                await batchDetailedPointProbeAsync(centerPoints, ct).ConfigureAwait(false);
            if (centerProbeResults.Count != centerPoints.Length)
            {
                throw new InvalidOperationException(
                    $"批量中心点 UIA 探针返回数量不匹配：期望 {centerPoints.Length}，实际 {centerProbeResults.Count}。");
            }

            // Phase 2：仅对中心点命中启用、可见、非密码、可交互且满足基本边界/文本一致性的行追加侧分位探针。
            // 任何已被中心点直接判定不可操作的行，不论侧探针返回何值其 IsActionable 必然为 false，安全跳过以消除冗余跨进程 RPC。
            var sidePoints = new List<ScreenPx>(validIndices.Count * 2);
            var sidePointOwners = new List<int>(validIndices.Count * 2);

            for (int k = 0; k < validIndices.Count; k++)
            {
                int hitIdx = validIndices[k];
                MappedOcrRegion region = regions[hitIdx];
                UiaPointProbeResult centerProbe = centerProbeResults[k];

                if (!ShouldRunSideProbesForCandidate(region, centerProbe))
                {
                    continue;
                }

                int leftProbeX = region.ScreenBounds.Left + (region.ScreenBounds.Width / 4);
                int rightProbeX = region.ScreenBounds.Right - (region.ScreenBounds.Width / 4);

                if (Math.Abs(leftProbeX - region.ScreenCenter.X) >= 4)
                {
                    sidePoints.Add(new ScreenPx(leftProbeX, region.ScreenCenter.Y));
                    sidePointOwners.Add(k);
                }

                if (Math.Abs(rightProbeX - region.ScreenCenter.X) >= 4)
                {
                    sidePoints.Add(new ScreenPx(rightProbeX, region.ScreenCenter.Y));
                    sidePointOwners.Add(k);
                }
            }

            List<(ScreenPx Point, UiaPointProbeResult Result)>?[]? sideProbesByValidIdx = null;
            if (sidePoints.Count > 0)
            {
                IReadOnlyList<UiaPointProbeResult> sideProbeResults =
                    await batchDetailedPointProbeAsync(sidePoints, ct).ConfigureAwait(false);
                if (sideProbeResults.Count != sidePoints.Count)
                {
                    throw new InvalidOperationException(
                        $"批量侧分位 UIA 探针返回数量不匹配：期望 {sidePoints.Count}，实际 {sideProbeResults.Count}。");
                }

                sideProbesByValidIdx = new List<(ScreenPx, UiaPointProbeResult)>?[validIndices.Count];
                for (int s = 0; s < sidePoints.Count; s++)
                {
                    int ownerK = sidePointOwners[s];
                    List<(ScreenPx, UiaPointProbeResult)>? list = sideProbesByValidIdx[ownerK];
                    if (list is null)
                    {
                        list = new List<(ScreenPx, UiaPointProbeResult)>(2);
                        sideProbesByValidIdx[ownerK] = list;
                    }

                    list.Add((sidePoints[s], sideProbeResults[s]));
                }
            }

            for (int k = 0; k < validIndices.Count; k++)
            {
                int hitIdx = validIndices[k];
                rawResults[hitIdx] = EvaluateProbesAndFinalize(
                    regions[hitIdx],
                    hasPointProbe: true,
                    centerProbeResults[k],
                    sideProbesByValidIdx?[k],
                    candidateIndex,
                    expectedWindowGeneration);
            }
        }

        return ApplyDuplicateTargetClaimRejection(rawResults);
    }

    private bool ShouldRunSideProbesForCandidate(MappedOcrRegion region, UiaPointProbeResult centerProbe)
    {
        if (region.ScreenBounds.Width < _options.MultiProbeMinWidthPx)
        {
            return false;
        }

        if (centerProbe.Status != UiaPointProbeStatus.Hit || centerProbe.Element is not ObservedElement el)
        {
            return false;
        }

        if (el.IsPassword || el.IsOffscreen || !el.IsEnabled || el.SupportedActions.Count == 0)
        {
            return false;
        }

        if (!ContainsPoint(el.Fingerprint.Bounds, region.ScreenCenter, _options.BoundsHitTolerancePx) ||
            !Intersects(el.Fingerprint.Bounds, region.ScreenBounds, _options.BoundsHitTolerancePx))
        {
            return false;
        }

        if (_options.RequireTextCrossConfirmation &&
            !CheckTextCrossConfirmation(region.NormalizedText, el, out _, out _))
        {
            return false;
        }

        return true;
    }

    private async Task<IReadOnlyList<OcrBoundTarget>> BindBatchCoreAsync(
        IReadOnlyList<OcrLineHit> hits,
        FrameGeometry geometry,
        UiaElementFromPointAsync? elementFromPointAsync,
        UiaDetailedPointProbeAsync? detailedPointProbeAsync,
        IReadOnlyList<ObservedElement>? candidateElements,
        FrameTrust frameTrust,
        long? expectedWindowGeneration,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(hits);
        if (hits.Count == 0)
        {
            return Array.Empty<OcrBoundTarget>();
        }

        CandidateSnapshotIndex? prebuiltIndex = candidateElements is not null
            ? CandidateSnapshotIndex.Build(candidateElements, expectedWindowGeneration)
            : null;

        var rawResults = new OcrBoundTarget[hits.Count];
        for (int i = 0; i < hits.Count; i++)
        {
            rawResults[i] = await BindCoreAsync(
                hits[i].Text,
                hits[i].TopLeft,
                hits[i].BottomRight,
                geometry,
                elementFromPointAsync,
                detailedPointProbeAsync,
                candidateElements,
                frameTrust,
                expectedWindowGeneration,
                ct,
                prebuiltIndex).ConfigureAwait(false);
        }

        return ApplyDuplicateTargetClaimRejection(rawResults);
    }

    private IReadOnlyList<OcrBoundTarget> ApplyDuplicateTargetClaimRejection(OcrBoundTarget[] rawResults)
    {
        if (!_options.RejectDuplicateTargetClaims)
        {
            return rawResults;
        }

        // 检查是否有多个不同的 OCR 结果映射到同一 UIA 元素，若有则全部标为重复歧义并拒收。
        var claimsByElementKey = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (int i = 0; i < rawResults.Length; i++)
        {
            OcrBoundTarget item = rawResults[i];
            if (!item.IsActionable || item.Target is null)
            {
                continue;
            }

            string key = BuildElementIdentityKey(item.Target);
            if (!claimsByElementKey.TryGetValue(key, out List<int>? indices))
            {
                indices = new List<int>(2);
                claimsByElementKey[key] = indices;
            }

            indices.Add(i);
        }

        foreach (List<int> indices in claimsByElementKey.Values)
        {
            if (indices.Count <= 1)
            {
                continue;
            }

            foreach (int idx in indices)
            {
                OcrBoundTarget dup = rawResults[idx];
                rawResults[idx] = Reject(
                    dup.Region,
                    OcrBindingRejectionReason.DuplicateOcrResult,
                    ErrorCode.ERR_AMBIGUOUS_TARGET,
                    $"存在 {indices.Count} 条重复/冲突 OCR 结果同时映射到 UIA 元素 {dup.Target!.Ref}，已按安全策略拒收。",
                    [dup.Target]);
            }
        }

        return rawResults;
    }

    private sealed class CandidateSnapshotIndex
    {
        public IReadOnlyList<ObservedElement> AllCandidates { get; }
        public List<ObservedElement> InteractiveCandidates { get; }
        public bool HasGenerationMismatch { get; }

        private readonly Dictionary<ElementRef, (ObservedElement Element, int Count)> _byRef;
        private readonly Dictionary<RuntimeIdKey, int> _runtimeIdCounts;

        private CandidateSnapshotIndex(
            IReadOnlyList<ObservedElement> allCandidates,
            List<ObservedElement> interactiveCandidates,
            bool hasGenerationMismatch,
            Dictionary<ElementRef, (ObservedElement Element, int Count)> byRef,
            Dictionary<RuntimeIdKey, int> runtimeIdCounts)
        {
            AllCandidates = allCandidates;
            InteractiveCandidates = interactiveCandidates;
            HasGenerationMismatch = hasGenerationMismatch;
            _byRef = byRef;
            _runtimeIdCounts = runtimeIdCounts;
        }

        public static CandidateSnapshotIndex Build(
            IReadOnlyList<ObservedElement> candidates,
            long? expectedWindowGeneration)
        {
            int count = candidates.Count;
            var interactive = new List<ObservedElement>(Math.Min(count, 64));
            var byRef = new Dictionary<ElementRef, (ObservedElement Element, int Count)>(count);
            var ridCounts = new Dictionary<RuntimeIdKey, int>(count);
            bool hasGenMismatch = false;

            for (int i = 0; i < count; i++)
            {
                ObservedElement el = candidates[i];
                if (expectedWindowGeneration.HasValue &&
                    el.Fingerprint.WindowGeneration != expectedWindowGeneration.Value)
                {
                    hasGenMismatch = true;
                }

                if (el.SupportedActions.Count > 0)
                {
                    interactive.Add(el);
                }

                if (byRef.TryGetValue(el.Ref, out var existingRef))
                {
                    byRef[el.Ref] = (el, existingRef.Count + 1);
                }
                else
                {
                    byRef[el.Ref] = (el, 1);
                }

                int[] rid = el.Fingerprint.RuntimeId;
                if (rid.Length > 0)
                {
                    var key = new RuntimeIdKey(rid);
                    ridCounts[key] = ridCounts.TryGetValue(key, out int cur) ? cur + 1 : 1;
                }
            }

            return new CandidateSnapshotIndex(candidates, interactive, hasGenMismatch, byRef, ridCounts);
        }

        public (ObservedElement? Element, int Count) LookupByRef(ElementRef elementRef) =>
            _byRef.TryGetValue(elementRef, out var entry) ? entry : (null, 0);

        public int GetRuntimeIdCount(int[] runtimeId) =>
            runtimeId.Length > 0 && _runtimeIdCounts.TryGetValue(new RuntimeIdKey(runtimeId), out int count)
                ? count
                : 0;
    }

    private readonly struct RuntimeIdKey : IEquatable<RuntimeIdKey>
    {
        private readonly int[] _values;
        private readonly int _hash;

        public RuntimeIdKey(int[] values)
        {
            _values = values;
            var hc = new HashCode();
            for (int i = 0; i < values.Length; i++)
            {
                hc.Add(values[i]);
            }

            _hash = hc.ToHashCode();
        }

        public bool Equals(RuntimeIdKey other) =>
            _hash == other._hash && _values.AsSpan().SequenceEqual(other._values);

        public override bool Equals(object? obj) => obj is RuntimeIdKey other && Equals(other);

        public override int GetHashCode() => _hash;
    }
}
