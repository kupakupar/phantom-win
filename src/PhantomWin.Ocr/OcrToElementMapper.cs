using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Geometry;

namespace PhantomWin.Ocr;

/// <summary>
/// OCR 视觉识别区域到屏幕坐标及 UIA 可交互元素的映射与交叉确认绑定器。
/// 严格执行裁决 #21：M2 不开放纯坐标点击，任何多候选重叠、文本歧义、重复绑定或无法与 UIA 可交互元素交叉确认的 OCR 结果均被拒收。
/// </summary>
public sealed class OcrToElementMapper
{
    private readonly OcrBindingOptions _options;

    public OcrToElementMapper()
        : this(new OcrBindingOptions())
    {
    }

    public OcrToElementMapper(OcrBindingOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public static ScreenPx FrameToScreen(FramePx framePoint, FrameGeometry geometry) =>
        CoordinateConverter.FrameToScreen(framePoint, geometry);

    public static FramePx ScreenToFrame(ScreenPx screenPoint, FrameGeometry geometry) =>
        CoordinateConverter.ScreenToFrame(screenPoint, geometry);

    public static ClientPx FrameToClient(FramePx framePoint, FrameGeometry geometry) =>
        CoordinateConverter.FrameToClient(framePoint, geometry);

    public static FramePx ClientToFrame(ClientPx clientPoint, FrameGeometry geometry) =>
        CoordinateConverter.ClientToFrame(clientPoint, geometry);

    public static TargetLogical FrameToTargetLogical(FramePx framePoint, FrameGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        ClientPx client = CoordinateConverter.FrameToClient(framePoint, geometry);
        return CoordinateConverter.ClientToTargetLogical(client, geometry);
    }

    public static ScreenPx TargetLogicalToScreen(TargetLogical logicalPoint, FrameGeometry geometry) =>
        CoordinateConverter.TargetLogicalToScreen(logicalPoint, geometry);

    /// <summary>
    /// 将识别到的 <see cref="FramePx"/> 矩形精确投影至 <see cref="ScreenPx"/>、<see cref="ClientPx"/> 与 <see cref="TargetLogical"/>。
    /// </summary>
    public static MappedOcrRegion MapRegion(
        string text,
        FramePx topLeft,
        FramePx bottomRight,
        FrameGeometry geometry)
    {
        ArgumentNullException.ThrowIfNull(geometry);

        string normalized = CjkWhitespaceNormalizer.NormalizeSingleLine(text);
        var frameCenter = new FramePx(
            OcrMath.RoundToInt((topLeft.X + bottomRight.X) / 2.0),
            OcrMath.RoundToInt((topLeft.Y + bottomRight.Y) / 2.0));

        ScreenPx screenTopLeft = CoordinateConverter.FrameToScreen(topLeft, geometry);
        ScreenPx screenBottomRight = CoordinateConverter.FrameToScreen(bottomRight, geometry);
        var screenBounds = new ScreenRect(
            screenTopLeft.X,
            screenTopLeft.Y,
            screenBottomRight.X,
            screenBottomRight.Y);

        ScreenPx screenCenter = CoordinateConverter.FrameToScreen(frameCenter, geometry);
        ClientPx clientCenter = CoordinateConverter.ScreenToClient(screenCenter, geometry);
        TargetLogical logicalCenter = CoordinateConverter.ClientToTargetLogical(clientCenter, geometry);

        return new MappedOcrRegion(
            NormalizedText: normalized,
            FrameTopLeft: topLeft,
            FrameBottomRight: bottomRight,
            FrameCenter: frameCenter,
            ScreenBounds: screenBounds,
            ScreenCenter: screenCenter,
            ClientCenter: clientCenter,
            TargetLogicalCenter: logicalCenter,
            Geometry: geometry);
    }

    public Task<OcrBoundTarget> BindAsync(
        OcrLineHit hit,
        FrameGeometry geometry,
        UiaElementFromPointAsync? elementFromPointAsync = null,
        IReadOnlyList<ObservedElement>? candidateElements = null,
        FrameTrust frameTrust = FrameTrust.Trusted,
        long? expectedWindowGeneration = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(hit);
        return BindCoreAsync(
            hit.Text,
            hit.TopLeft,
            hit.BottomRight,
            geometry,
            elementFromPointAsync,
            detailedPointProbeAsync: null,
            candidateElements,
            frameTrust,
            expectedWindowGeneration,
            ct);
    }

    public Task<OcrBoundTarget> BindAsync(
        OcrLineHit hit,
        FrameGeometry geometry,
        UiaDetailedPointProbeAsync detailedPointProbeAsync,
        IReadOnlyList<ObservedElement>? candidateElements = null,
        FrameTrust frameTrust = FrameTrust.Trusted,
        long? expectedWindowGeneration = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(hit);
        ArgumentNullException.ThrowIfNull(detailedPointProbeAsync);
        return BindCoreAsync(
            hit.Text,
            hit.TopLeft,
            hit.BottomRight,
            geometry,
            elementFromPointAsync: null,
            detailedPointProbeAsync,
            candidateElements,
            frameTrust,
            expectedWindowGeneration,
            ct);
    }

    public Task<OcrBoundTarget> BindAsync(
        string text,
        FramePx topLeft,
        FramePx bottomRight,
        FrameGeometry geometry,
        UiaElementFromPointAsync? elementFromPointAsync = null,
        IReadOnlyList<ObservedElement>? candidateElements = null,
        FrameTrust frameTrust = FrameTrust.Trusted,
        long? expectedWindowGeneration = null,
        CancellationToken ct = default) =>
        BindCoreAsync(
            text,
            topLeft,
            bottomRight,
            geometry,
            elementFromPointAsync,
            detailedPointProbeAsync: null,
            candidateElements,
            frameTrust,
            expectedWindowGeneration,
            ct);

    public Task<OcrBoundTarget> BindAsync(
        string text,
        FramePx topLeft,
        FramePx bottomRight,
        FrameGeometry geometry,
        UiaDetailedPointProbeAsync detailedPointProbeAsync,
        IReadOnlyList<ObservedElement>? candidateElements = null,
        FrameTrust frameTrust = FrameTrust.Trusted,
        long? expectedWindowGeneration = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(detailedPointProbeAsync);
        return BindCoreAsync(
            text,
            topLeft,
            bottomRight,
            geometry,
            elementFromPointAsync: null,
            detailedPointProbeAsync,
            candidateElements,
            frameTrust,
            expectedWindowGeneration,
            ct);
    }

    private async Task<OcrBoundTarget> BindCoreAsync(
        string text,
        FramePx topLeft,
        FramePx bottomRight,
        FrameGeometry geometry,
        UiaElementFromPointAsync? elementFromPointAsync,
        UiaDetailedPointProbeAsync? detailedPointProbeAsync,
        IReadOnlyList<ObservedElement>? candidateElements,
        FrameTrust frameTrust,
        long? expectedWindowGeneration,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        MappedOcrRegion region = MapRegion(text, topLeft, bottomRight, geometry);

        if (frameTrust != FrameTrust.Trusted)
        {
            return Reject(
                region,
                OcrBindingRejectionReason.UntrustedFrame,
                ErrorCode.ERR_UNVERIFIED_COMBINATION,
                $"抓屏帧信任度为 {frameTrust}，非 Trusted 帧绝不允许生成 OCR 可操作目标。");
        }

        if (string.IsNullOrWhiteSpace(region.NormalizedText) ||
            topLeft.X >= bottomRight.X ||
            topLeft.Y >= bottomRight.Y ||
            region.ScreenBounds.IsEmpty)
        {
            return Reject(
                region,
                OcrBindingRejectionReason.InvalidOcrRegion,
                ErrorCode.ERR_INVALID_ARGUMENT,
                $"OCR 文本或边界框无效: text='{region.NormalizedText}', frame=[{topLeft}..{bottomRight}]。");
        }

        Func<ScreenPx, CancellationToken, Task<UiaPointProbeResult>>? effectiveProbe =
            detailedPointProbeAsync is not null
                ? (pt, token) => detailedPointProbeAsync(pt, token)
                : elementFromPointAsync is not null
                    ? async (pt, token) =>
                    {
                        ObservedElement? el = await elementFromPointAsync(pt, token).ConfigureAwait(false);
                        return el is not null
                            ? new UiaPointProbeResult(UiaPointProbeStatus.Hit, el)
                            : new UiaPointProbeResult(UiaPointProbeStatus.Empty, null);
                    }
                    : null;

        if (effectiveProbe is null && (candidateElements is null || candidateElements.Count == 0))
        {
            return Reject(
                region,
                OcrBindingRejectionReason.NoUiaMatch,
                ErrorCode.ERR_STALE_TARGET,
                "未提供 ElementFromPoint 探针或候选 UIA 元素，无法完成交叉确认。");
        }

        // 1. 通过 ElementFromPoint 在中心点及横向分位点探测，防止跨控件/跨窗口/快照外文本框误绑定。
        bool hasPointProbe = effectiveProbe is not null;
        ObservedElement? pointHit = null;
        var multiProbeInteractiveHits = new List<ObservedElement>();

        if (effectiveProbe is not null)
        {
            UiaPointProbeResult centerProbe = await effectiveProbe(region.ScreenCenter, ct).ConfigureAwait(false);
            if (centerProbe.Status == UiaPointProbeStatus.Hit && centerProbe.Element is not null)
            {
                pointHit = centerProbe.Element;
                multiProbeInteractiveHits.Add(pointHit);
            }

            ObservedElement? sideConflictElement = null;
            string? sideConflictDiagnostic = null;
            ObservedElement? boundaryAnomalyElement = null;
            string? boundaryAnomalyDiagnostic = null;
            bool hasCrossOrAmbiguousSideAnomaly = false;
            string? probeFailureDiagnostic = centerProbe.Status == UiaPointProbeStatus.ProbeFailed
                ? (centerProbe.Diagnostic ?? $"中心点实时 UIA 探针在 {region.ScreenCenter} 执行失败，保守拒收。")
                : null;
            var distinctProbeElements = new List<ObservedElement>();
            if (centerProbe.Element is not null)
            {
                AddDistinctElement(distinctProbeElements, centerProbe.Element);
            }

            if (region.ScreenBounds.Width >= _options.MultiProbeMinWidthPx)
            {
                int leftProbeX = region.ScreenBounds.Left + (region.ScreenBounds.Width / 4);
                int rightProbeX = region.ScreenBounds.Right - (region.ScreenBounds.Width / 4);

                int[] sideProbeXs = [leftProbeX, rightProbeX];
                foreach (int sideX in sideProbeXs)
                {
                    if (Math.Abs(sideX - region.ScreenCenter.X) < 4)
                    {
                        continue;
                    }

                    var sidePt = new ScreenPx(sideX, region.ScreenCenter.Y);
                    UiaPointProbeResult sideProbe = await effectiveProbe(sidePt, ct).ConfigureAwait(false);
                    AddDistinctElement(distinctProbeElements, sideProbe.Element);

                    if (sideProbe.Status == UiaPointProbeStatus.Hit && sideProbe.Element is not null)
                    {
                        AddDistinctElement(multiProbeInteractiveHits, sideProbe.Element);
                        if (pointHit is not null &&
                            !AreSameElementIdentity(sideProbe.Element, pointHit) &&
                            sideConflictDiagnostic is null)
                        {
                            sideConflictElement = sideProbe.Element;
                            sideConflictDiagnostic = $"侧分位探针 {sidePt} 命中 ({sideProbe.Element.Ref} / {sideProbe.Element.Fingerprint.ControlType}) 与中心探针命中 ({pointHit.Ref}) 不一致，存在跨控件歧义。";
                        }
                    }
                    else if (sideProbe.Status == UiaPointProbeStatus.ProbeFailed)
                    {
                        probeFailureDiagnostic ??= sideProbe.Diagnostic ?? $"OCR 区域 '{region.NormalizedText}' 侧分位探针 {sidePt} 读取 UIA 失败，无法确认边界一致性，保守拒收。";
                    }
                    else if (sideProbe.Status is UiaPointProbeStatus.CrossWindowOrProcess
                        or UiaPointProbeStatus.OutOfSnapshot
                        or UiaPointProbeStatus.Ambiguous)
                    {
                        bool sameOutOfSnapshotElement =
                            sideProbe.Status == UiaPointProbeStatus.OutOfSnapshot &&
                            centerProbe.Status == UiaPointProbeStatus.OutOfSnapshot &&
                            centerProbe.Element is not null &&
                            sideProbe.Element is not null &&
                            AreSameElementIdentity(centerProbe.Element, sideProbe.Element);

                        if (!sameOutOfSnapshotElement)
                        {
                            if (sideProbe.Status is UiaPointProbeStatus.CrossWindowOrProcess or UiaPointProbeStatus.Ambiguous)
                            {
                                hasCrossOrAmbiguousSideAnomaly = true;
                            }

                            if (boundaryAnomalyDiagnostic is null)
                            {
                                boundaryAnomalyElement = sideProbe.Element;
                                boundaryAnomalyDiagnostic = sideProbe.Diagnostic ?? $"OCR 区域 '{region.NormalizedText}' 侧分位探针 {sidePt} 命中边界异常 ({sideProbe.Status})，疑似横跨出目标控件或窗口，拒绝绑定。";
                            }
                        }
                    }
                }
            }

            if (probeFailureDiagnostic is not null)
            {
                return Reject(
                    region,
                    OcrBindingRejectionReason.NoUiaMatch,
                    ErrorCode.ERR_STALE_TARGET,
                    probeFailureDiagnostic);
            }

            List<ObservedElement> distinctInteractiveProbeHits = multiProbeInteractiveHits
                .Where(e => e.SupportedActions.Count > 0)
                .ToList();

            if (distinctInteractiveProbeHits.Count > 1)
            {
                return Reject(
                    region,
                    OcrBindingRejectionReason.MultipleOverlappingCandidates,
                    ErrorCode.ERR_AMBIGUOUS_TARGET,
                    $"OCR 区域 '{region.NormalizedText}' 横跨 {distinctInteractiveProbeHits.Count} 个不同可交互 UIA 控件，拒绝绑定。",
                    distinctInteractiveProbeHits);
            }

            if (pointHit is not null && (sideConflictDiagnostic is not null || boundaryAnomalyDiagnostic is not null))
            {
                string diag = sideConflictDiagnostic ?? boundaryAnomalyDiagnostic!;
                ObservedElement? conflictEl = sideConflictDiagnostic is not null ? sideConflictElement : boundaryAnomalyElement;
                return Reject(
                    region,
                    OcrBindingRejectionReason.MultipleOverlappingCandidates,
                    ErrorCode.ERR_AMBIGUOUS_TARGET,
                    diag,
                    BuildDistinctCandidates(pointHit, conflictEl));
            }

            if (boundaryAnomalyDiagnostic is not null &&
                (multiProbeInteractiveHits.Count > 0 || distinctProbeElements.Count > 1 || hasCrossOrAmbiguousSideAnomaly))
            {
                return Reject(
                    region,
                    OcrBindingRejectionReason.MultipleOverlappingCandidates,
                    ErrorCode.ERR_AMBIGUOUS_TARGET,
                    boundaryAnomalyDiagnostic,
                    distinctProbeElements);
            }

            if (centerProbe.Status == UiaPointProbeStatus.Ambiguous)
            {
                return Reject(
                    region,
                    OcrBindingRejectionReason.MultipleOverlappingCandidates,
                    ErrorCode.ERR_AMBIGUOUS_TARGET,
                    centerProbe.Diagnostic ?? $"中心点实时 UIA 探针在 {region.ScreenCenter} 命中多候选歧义。",
                    centerProbe.Element is not null ? [centerProbe.Element] : null);
            }

            // 严禁在实时中心点探针未命中/被遮挡/跨窗/快照外被拒后回退到静态快照候选放行。
            if (pointHit is null)
            {
                return Reject(
                    region,
                    OcrBindingRejectionReason.NoUiaMatch,
                    ErrorCode.ERR_STALE_TARGET,
                    centerProbe.Diagnostic ?? $"中心点实时 UIA 探针在 {region.ScreenCenter} 未能唯一确认可绑定元素（可能被遮挡、跨窗、已被快照截断或存在歧义），拒绝回退放行。");
            }

            if (distinctInteractiveProbeHits.Count == 1 &&
                !AreSameElementIdentity(distinctInteractiveProbeHits[0], pointHit))
            {
                return Reject(
                    region,
                    OcrBindingRejectionReason.MultipleOverlappingCandidates,
                    ErrorCode.ERR_AMBIGUOUS_TARGET,
                    $"侧分位探针命中 ({distinctInteractiveProbeHits[0].Ref}) 与中心探针命中 ({pointHit.Ref}) 不一致，存在歧义。",
                    [pointHit, distinctInteractiveProbeHits[0]]);
            }
        }

        // 2. 在候选 UIA 列表中排查空间重叠多候选与代数一致性。
        var spatialInteractiveCandidates = new List<ObservedElement>();
        if (candidateElements is not null && candidateElements.Count > 0)
        {
            foreach (ObservedElement candidate in candidateElements)
            {
                bool containsCenter = ContainsPoint(candidate.Fingerprint.Bounds, region.ScreenCenter, _options.BoundsHitTolerancePx);
                bool overlapsBox = ComputeOverlapOverSmaller(candidate.Fingerprint.Bounds, region.ScreenBounds) >= 0.25;
                if (!containsCenter && !overlapsBox)
                {
                    continue;
                }

                if (expectedWindowGeneration.HasValue &&
                    candidate.Fingerprint.WindowGeneration != expectedWindowGeneration.Value)
                {
                    return Reject(
                        region,
                        OcrBindingRejectionReason.StaleWindowGeneration,
                        ErrorCode.ERR_STALE_WINDOW,
                        $"候选 UIA 元素 {candidate.Ref} 窗口代数不匹配 (期望 {expectedWindowGeneration.Value}，实际 {candidate.Fingerprint.WindowGeneration})。");
                }

                if (candidate.SupportedActions.Count > 0)
                {
                    AddDistinctElement(spatialInteractiveCandidates, candidate);
                }
            }

            if (spatialInteractiveCandidates.Count > 1)
            {
                // 仅剥离严格包裹唯一内部交互叶控件的巨大容器（如 ScrollViewer/Pane/List/Window），
                // 任何同级重叠、紧邻或双按钮嵌套均视为多候选重叠并拒收。
                spatialInteractiveCandidates = FilterOutEnclosingContainerNoise(spatialInteractiveCandidates, pointHit);
            }

            if (spatialInteractiveCandidates.Count > 1)
            {
                return Reject(
                    region,
                    OcrBindingRejectionReason.MultipleOverlappingCandidates,
                    ErrorCode.ERR_AMBIGUOUS_TARGET,
                    $"OCR 区域 '{region.NormalizedText}' 存在 {spatialInteractiveCandidates.Count} 个重叠的可交互 UIA 候选。",
                    spatialInteractiveCandidates);
            }
        }

        // 3. 确定唯一候选元素并执行交叉一致性与快照归属校验。
        ObservedElement? resolved = hasPointProbe
            ? pointHit
            : (spatialInteractiveCandidates.Count == 1 ? spatialInteractiveCandidates[0] : null);
        if (resolved is null)
        {
            return Reject(
                region,
                OcrBindingRejectionReason.NoUiaMatch,
                ErrorCode.ERR_STALE_TARGET,
                $"位置 {region.ScreenCenter} 未匹配到任何 UIA 元素（无法与 UIA 交叉确认）。");
        }

        if (resolved.Ref.SnapshotSeq <= 0 || resolved.Ref.Index <= 0)
        {
            return Reject(
                region,
                OcrBindingRejectionReason.NoUiaMatch,
                ErrorCode.ERR_STALE_TARGET,
                $"UIA 元素引用 '{resolved.Ref}' 未绑定至有效快照，拒绝生成可操作目标。");
        }

        if (expectedWindowGeneration.HasValue &&
            resolved.Fingerprint.WindowGeneration != expectedWindowGeneration.Value)
        {
            return Reject(
                region,
                OcrBindingRejectionReason.StaleWindowGeneration,
                ErrorCode.ERR_STALE_WINDOW,
                $"UIA 元素 {resolved.Ref} 窗口代数已过期 (期望 {expectedWindowGeneration.Value}，实际 {resolved.Fingerprint.WindowGeneration})。");
        }

        if (candidateElements is not null)
        {
            ObservedElement? matchedByRef = null;
            int refMatchCount = 0;
            int runtimeIdMatchCount = 0;

            foreach (ObservedElement candidate in candidateElements)
            {
                if (candidate.Ref == resolved.Ref)
                {
                    matchedByRef = candidate;
                    refMatchCount++;
                }

                if (resolved.Fingerprint.RuntimeId.Length > 0 &&
                    candidate.Fingerprint.RuntimeId.Length > 0 &&
                    candidate.Fingerprint.RuntimeId.AsSpan().SequenceEqual(resolved.Fingerprint.RuntimeId))
                {
                    runtimeIdMatchCount++;
                }
            }

            if (refMatchCount != 1 || matchedByRef is null)
            {
                return Reject(
                    region,
                    OcrBindingRejectionReason.NoUiaMatch,
                    ErrorCode.ERR_STALE_TARGET,
                    $"UIA 元素引用 {resolved.Ref} 不在当前有效快照范围内（可能已被截断或存在重复引用，命中={refMatchCount}），禁止绑定。");
            }

            if (runtimeIdMatchCount > 1)
            {
                return Reject(
                    region,
                    OcrBindingRejectionReason.MultipleOverlappingCandidates,
                    ErrorCode.ERR_AMBIGUOUS_TARGET,
                    $"当前快照存在 {runtimeIdMatchCount} 个相同 RuntimeId 的元素，存在歧义，拒绝绑定 {resolved.Ref}。",
                    [resolved]);
            }

            if (!AreSameElementIdentity(matchedByRef, resolved))
            {
                return Reject(
                    region,
                    OcrBindingRejectionReason.MultipleOverlappingCandidates,
                    ErrorCode.ERR_AMBIGUOUS_TARGET,
                    $"点位命中元素 ({resolved.Ref}) 与快照同引用元素身份不一致，拒绝错绑。",
                    [resolved, matchedByRef]);
            }
        }

        if (pointHit is not null &&
            spatialInteractiveCandidates.Count == 1 &&
            !AreSameElementIdentity(pointHit, spatialInteractiveCandidates[0]))
        {
            return Reject(
                region,
                OcrBindingRejectionReason.MultipleOverlappingCandidates,
                ErrorCode.ERR_AMBIGUOUS_TARGET,
                $"ElementFromPoint 命中 ({pointHit.Ref}) 与快照重叠候选 ({spatialInteractiveCandidates[0].Ref}) 不一致，存在歧义。",
                [pointHit, spatialInteractiveCandidates[0]]);
        }

        if (resolved.IsPassword)
        {
            return Reject(
                region,
                OcrBindingRejectionReason.SensitivePasswordTarget,
                ErrorCode.ERR_SENSITIVE_TARGET,
                $"UIA 元素 {resolved.Ref} 为密码控件，无条件禁止绑定。");
        }

        if (resolved.IsOffscreen)
        {
            return Reject(
                region,
                OcrBindingRejectionReason.ElementOffscreen,
                ErrorCode.ERR_PATTERN_UNAVAILABLE,
                $"UIA 元素 {resolved.Ref} 当前处于离屏状态 (IsOffscreen=true)。");
        }

        if (!resolved.IsEnabled)
        {
            return Reject(
                region,
                OcrBindingRejectionReason.ElementDisabled,
                ErrorCode.ERR_ELEMENT_DISABLED,
                $"UIA 元素 {resolved.Ref} 当前处于禁用状态 (IsEnabled=false)。");
        }

        if (resolved.SupportedActions.Count == 0)
        {
            return Reject(
                region,
                OcrBindingRejectionReason.NotInteractiveElement,
                ErrorCode.ERR_PATTERN_UNAVAILABLE,
                $"UIA 元素 {resolved.Ref} ({resolved.Fingerprint.ControlType}) 无任何可执行语义 Pattern，拒绝生成可操作目标。");
        }

        if (!ContainsPoint(resolved.Fingerprint.Bounds, region.ScreenCenter, _options.BoundsHitTolerancePx) ||
            !Intersects(resolved.Fingerprint.Bounds, region.ScreenBounds, _options.BoundsHitTolerancePx))
        {
            return Reject(
                region,
                OcrBindingRejectionReason.NoUiaMatch,
                ErrorCode.ERR_STALE_TARGET,
                $"OCR 屏幕中心 {region.ScreenCenter} 不在 UIA 元素 {resolved.Ref} 边界 {resolved.Fingerprint.Bounds} 内。");
        }

        if (_options.RequireTextCrossConfirmation &&
            !CheckTextCrossConfirmation(region.NormalizedText, resolved, out OcrBindingRejectionReason textReason, out string textDiag))
        {
            return Reject(
                region,
                textReason,
                textReason == OcrBindingRejectionReason.TextAmbiguity ? ErrorCode.ERR_AMBIGUOUS_TARGET : ErrorCode.ERR_STALE_TARGET,
                textDiag,
                [resolved]);
        }

        return new OcrBoundTarget(
            IsActionable: true,
            ErrorCode: ErrorCode.None,
            RejectionReason: OcrBindingRejectionReason.None,
            DiagnosticMessage: null,
            Region: region,
            Target: resolved,
            OverlappingCandidates: Array.Empty<ObservedElement>());
    }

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
                ct).ConfigureAwait(false);
        }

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

    /// <summary>
    /// 按文本查询在整帧 OCR 结果中定位唯一可操作的 UIA 目标；
    /// 若命中 0 条或 >= 2 条同文本歧义目标，绝不生成可操作目标。
    /// </summary>
    public Task<OcrBoundTarget> FindUniqueByTextAsync(
        string queryText,
        IReadOnlyList<OcrLineHit> hits,
        FrameGeometry geometry,
        UiaElementFromPointAsync? elementFromPointAsync = null,
        IReadOnlyList<ObservedElement>? candidateElements = null,
        FrameTrust frameTrust = FrameTrust.Trusted,
        long? expectedWindowGeneration = null,
        CancellationToken ct = default) =>
        FindUniqueByTextCoreAsync(
            queryText,
            hits,
            geometry,
            elementFromPointAsync,
            detailedPointProbeAsync: null,
            candidateElements,
            frameTrust,
            expectedWindowGeneration,
            ct);

    /// <summary>
    /// 按文本查询在整帧 OCR 结果中定位唯一可操作的 UIA 目标（使用详细 UIA 点位探针）。
    /// </summary>
    public Task<OcrBoundTarget> FindUniqueByTextAsync(
        string queryText,
        IReadOnlyList<OcrLineHit> hits,
        FrameGeometry geometry,
        UiaDetailedPointProbeAsync detailedPointProbeAsync,
        IReadOnlyList<ObservedElement>? candidateElements = null,
        FrameTrust frameTrust = FrameTrust.Trusted,
        long? expectedWindowGeneration = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(detailedPointProbeAsync);
        return FindUniqueByTextCoreAsync(
            queryText,
            hits,
            geometry,
            elementFromPointAsync: null,
            detailedPointProbeAsync,
            candidateElements,
            frameTrust,
            expectedWindowGeneration,
            ct);
    }

    private async Task<OcrBoundTarget> FindUniqueByTextCoreAsync(
        string queryText,
        IReadOnlyList<OcrLineHit> hits,
        FrameGeometry geometry,
        UiaElementFromPointAsync? elementFromPointAsync,
        UiaDetailedPointProbeAsync? detailedPointProbeAsync,
        IReadOnlyList<ObservedElement>? candidateElements,
        FrameTrust frameTrust,
        long? expectedWindowGeneration,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queryText);
        ArgumentNullException.ThrowIfNull(hits);
        ArgumentNullException.ThrowIfNull(geometry);

        string normalizedQuery = CjkWhitespaceNormalizer.NormalizeSingleLine(queryText);
        var matchingHits = new List<OcrLineHit>();

        foreach (OcrLineHit hit in hits)
        {
            string hitNorm = CjkWhitespaceNormalizer.NormalizeSingleLine(hit.Text);
            if (AreTextsSimilar(normalizedQuery, hitNorm, _options.MinTextCoverageRatio))
            {
                matchingHits.Add(hit);
            }
        }

        if (matchingHits.Count == 0)
        {
            MappedOcrRegion emptyRegion = MapRegion(normalizedQuery, new FramePx(0, 0), new FramePx(0, 0), geometry);
            return Reject(
                emptyRegion,
                OcrBindingRejectionReason.NoUiaMatch,
                ErrorCode.ERR_STALE_TARGET,
                $"未在当前帧 OCR 结果中找到匹配 '{normalizedQuery}' 的文本区域。");
        }

        if (matchingHits.Count > 1)
        {
            MappedOcrRegion firstRegion = MapRegion(matchingHits[0].Text, matchingHits[0].TopLeft, matchingHits[0].BottomRight, geometry);
            return Reject(
                firstRegion,
                OcrBindingRejectionReason.TextAmbiguity,
                ErrorCode.ERR_AMBIGUOUS_TARGET,
                $"文本 '{normalizedQuery}' 在当前帧 OCR 中匹配到 {matchingHits.Count} 处歧义候选区域，拒绝自动择一操作。");
        }

        OcrBoundTarget bound = await BindCoreAsync(
            matchingHits[0].Text,
            matchingHits[0].TopLeft,
            matchingHits[0].BottomRight,
            geometry,
            elementFromPointAsync,
            detailedPointProbeAsync,
            candidateElements,
            frameTrust,
            expectedWindowGeneration,
            ct).ConfigureAwait(false);

        if (bound.IsActionable && candidateElements is not null && candidateElements.Count > 0)
        {
            // 若 UIA 候选树本身也存在多个同文本可交互控件，即使 OCR 只扫到其中一个区域也应审慎检查歧义。
            int uiaTextMatches = 0;
            foreach (ObservedElement candidate in candidateElements)
            {
                if (candidate.SupportedActions.Count > 0 &&
                    candidate.IsEnabled &&
                    !candidate.IsOffscreen &&
                    !candidate.IsPassword &&
                    CheckTextCrossConfirmation(normalizedQuery, candidate, out _, out _))
                {
                    uiaTextMatches++;
                }
            }

            if (uiaTextMatches > 1 && elementFromPointAsync is null && detailedPointProbeAsync is null)
            {
                return Reject(
                    bound.Region,
                    OcrBindingRejectionReason.TextAmbiguity,
                    ErrorCode.ERR_AMBIGUOUS_TARGET,
                    $"UIA 候选快照存在 {uiaTextMatches} 个同文本可交互控件且未经过点位探测确认，拒绝歧义目标。",
                    [bound.Target!]);
            }
        }

        return bound;
    }

    private bool CheckTextCrossConfirmation(
        string normalizedOcrText,
        ObservedElement element,
        out OcrBindingRejectionReason reason,
        out string diagnostic)
    {
        string uiaName = CjkWhitespaceNormalizer.NormalizeSingleLine(element.Fingerprint.Name);
        string uiaValue = element.IsPassword
            ? string.Empty
            : CjkWhitespaceNormalizer.NormalizeSingleLine(element.SafeValuePreview);

        bool hasName = !string.IsNullOrEmpty(uiaName);
        bool hasValue = !string.IsNullOrEmpty(uiaValue);

        if (!hasName && !hasValue)
        {
            if (_options.AllowEmptyUiaName)
            {
                reason = OcrBindingRejectionReason.None;
                diagnostic = string.Empty;
                return true;
            }

            reason = OcrBindingRejectionReason.NoUiaMatch;
            diagnostic = $"UIA 元素 {element.Ref} 的 Name 与 SafeValuePreview 均为空，无法与 OCR 文本 '{normalizedOcrText}' 交叉确认。";
            return false;
        }

        if (hasName && AreTextsSimilar(normalizedOcrText, uiaName, _options.MinTextCoverageRatio))
        {
            reason = OcrBindingRejectionReason.None;
            diagnostic = string.Empty;
            return true;
        }

        if (hasValue && AreTextsSimilar(normalizedOcrText, uiaValue, _options.MinTextCoverageRatio))
        {
            reason = OcrBindingRejectionReason.None;
            diagnostic = string.Empty;
            return true;
        }

        reason = OcrBindingRejectionReason.TextMismatch;
        diagnostic = $"OCR 文本 '{normalizedOcrText}' 与 UIA 元素 {element.Ref} 文本 (Name='{uiaName}', Value='{uiaValue}') 不匹配。";
        return false;
    }

    public static bool AreTextsSimilar(string a, string b, double minCoverageRatio)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
        {
            return false;
        }

        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string compactA = a.Replace(" ", string.Empty, StringComparison.Ordinal);
        string compactB = b.Replace(" ", string.Empty, StringComparison.Ordinal);
        if (string.Equals(compactA, compactB, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (compactA.Length == 0 || compactB.Length == 0)
        {
            return false;
        }

        if (compactA.Contains(compactB, StringComparison.OrdinalIgnoreCase) ||
            compactB.Contains(compactA, StringComparison.OrdinalIgnoreCase))
        {
            int minLen = Math.Min(compactA.Length, compactB.Length);
            int maxLen = Math.Max(compactA.Length, compactB.Length);
            return (double)minLen / maxLen >= minCoverageRatio;
        }

        return false;
    }

    private static OcrBoundTarget Reject(
        MappedOcrRegion region,
        OcrBindingRejectionReason reason,
        ErrorCode errorCode,
        string diagnosticMessage,
        IReadOnlyList<ObservedElement>? overlappingCandidates = null) =>
        new(
            IsActionable: false,
            ErrorCode: errorCode,
            RejectionReason: reason,
            DiagnosticMessage: diagnosticMessage,
            Region: region,
            Target: null,
            OverlappingCandidates: overlappingCandidates ?? Array.Empty<ObservedElement>());

    private static void AddDistinctElement(List<ObservedElement> list, ObservedElement? element)
    {
        if (element is null)
        {
            return;
        }

        foreach (ObservedElement existing in list)
        {
            if (AreSameElementIdentity(existing, element))
            {
                return;
            }
        }

        list.Add(element);
    }

    private static IReadOnlyList<ObservedElement> BuildDistinctCandidates(ObservedElement primary, ObservedElement? secondary)
    {
        var list = new List<ObservedElement>(2) { primary };
        AddDistinctElement(list, secondary);
        return list;
    }

    private static bool AreSameElementIdentity(ObservedElement a, ObservedElement b)
    {
        bool sameStructureAndBounds =
            a.IsPassword == b.IsPassword &&
            a.Fingerprint.WindowGeneration == b.Fingerprint.WindowGeneration &&
            string.Equals(a.Fingerprint.ControlType, b.Fingerprint.ControlType, StringComparison.Ordinal) &&
            string.Equals(a.Fingerprint.AutomationId, b.Fingerprint.AutomationId, StringComparison.Ordinal) &&
            string.Equals(a.Fingerprint.Name, b.Fingerprint.Name, StringComparison.Ordinal) &&
            a.Fingerprint.Bounds == b.Fingerprint.Bounds;

        if (!sameStructureAndBounds)
        {
            return false;
        }

        if (a.Fingerprint.RuntimeId.Length > 0 && b.Fingerprint.RuntimeId.Length > 0)
        {
            return a.Fingerprint.RuntimeId.AsSpan().SequenceEqual(b.Fingerprint.RuntimeId);
        }

        if (a.Ref.SnapshotSeq > 0 &&
            a.Ref.Index > 0 &&
            b.Ref.SnapshotSeq > 0 &&
            b.Ref.Index > 0)
        {
            return a.Ref == b.Ref;
        }

        return true;
    }

    private static string BuildElementIdentityKey(ObservedElement element)
    {
        if (element.Fingerprint.RuntimeId.Length > 0)
        {
            return $"rid:{string.Join(',', element.Fingerprint.RuntimeId)}";
        }

        return $"ref:{element.Ref}|{element.Fingerprint.ControlType}|{element.Fingerprint.AutomationId}|{element.Fingerprint.Bounds}";
    }

    private static bool ContainsPoint(ScreenRect rect, ScreenPx pt, int tolerancePx) =>
        !rect.IsEmpty &&
        pt.X >= rect.Left - tolerancePx &&
        pt.X <= rect.Right + tolerancePx &&
        pt.Y >= rect.Top - tolerancePx &&
        pt.Y <= rect.Bottom + tolerancePx;

    private static bool Intersects(ScreenRect a, ScreenRect b, int tolerancePx) =>
        !a.IsEmpty &&
        !b.IsEmpty &&
        Math.Min(a.Right + tolerancePx, b.Right) > Math.Max(a.Left - tolerancePx, b.Left) &&
        Math.Min(a.Bottom + tolerancePx, b.Bottom) > Math.Max(a.Top - tolerancePx, b.Top);

    private static List<ObservedElement> FilterOutEnclosingContainerNoise(
        List<ObservedElement> candidates,
        ObservedElement? pointHit)
    {
        var nonContainerLeafs = candidates.Where(c => !IsScrollOrContainerControlType(c.Fingerprint.ControlType)).ToList();
        if (nonContainerLeafs.Count != 1)
        {
            return candidates;
        }

        ObservedElement leaf = nonContainerLeafs[0];
        if (pointHit is not null && !AreSameElementIdentity(leaf, pointHit))
        {
            return candidates;
        }

        long leafArea = Math.Max(1L, (long)leaf.Fingerprint.Bounds.Width * leaf.Fingerprint.Bounds.Height);
        var remaining = new List<ObservedElement> { leaf };

        foreach (ObservedElement c in candidates)
        {
            if (AreSameElementIdentity(c, leaf))
            {
                continue;
            }

            long cArea = Math.Max(1L, (long)c.Fingerprint.Bounds.Width * c.Fingerprint.Bounds.Height);
            bool strictlyEnclosesLeaf =
                c.Fingerprint.Bounds.Left <= leaf.Fingerprint.Bounds.Left &&
                c.Fingerprint.Bounds.Top <= leaf.Fingerprint.Bounds.Top &&
                c.Fingerprint.Bounds.Right >= leaf.Fingerprint.Bounds.Right &&
                c.Fingerprint.Bounds.Bottom >= leaf.Fingerprint.Bounds.Bottom &&
                cArea >= leafArea * 4;

            if (!strictlyEnclosesLeaf)
            {
                remaining.Add(c);
            }
        }

        return remaining;
    }

    private static bool IsScrollOrContainerControlType(string controlType) =>
        controlType is "Window" or "Pane" or "Group" or "List" or "Tree" or "Table" or "DataGrid" or "Document" or "ScrollBar" or "ToolBar";

    private static double ComputeOverlapOverSmaller(ScreenRect a, ScreenRect b)
    {
        if (a.IsEmpty || b.IsEmpty)
        {
            return 0.0;
        }

        int iw = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
        int ih = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        if (iw <= 0 || ih <= 0)
        {
            return 0.0;
        }

        long inter = (long)iw * ih;
        long areaA = (long)a.Width * a.Height;
        long areaB = (long)b.Width * b.Height;
        long minArea = Math.Max(1L, Math.Min(areaA, areaB));
        return (double)inter / minArea;
    }
}
