using PhantomWin.Capture;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Geometry;
using PhantomWin.Core.Identity;
using PhantomWin.Ocr;
using PhantomWin.Uia;

namespace PhantomWin.Worker;

/// <summary>
/// Worker 视觉观测深模块：承载 WGC 抓屏与像素增量比对、Set-of-Mark (SoM) 标注、
/// WinRT OCR 识别与 UIA 交叉绑定，以及交互控件过滤。
/// </summary>
internal static class VisionObservationService
{
    internal static async Task<CaptureFrameResult> ExecuteCaptureFrameAsync(
        CaptureFramePayload payload,
        WgcCaptureEngine captureEngine,
        WorkerBgraDeltaCache bgraDeltaCache,
        CancellationToken ct)
    {
        if (payload.Target is null)
        {
            throw new InvalidDataException("Missing target WindowIdentity for CaptureFrame.");
        }

        CapturedBgraFrame bgra = await captureEngine.CaptureBgraAsync(
            payload.Target,
            payload.Region,
            payload.WindowRef,
            payload.KnownFramework,
            payload.IsManagedBrowser,
            ct).ConfigureAwait(false);

        VisualDeltaReport? deltaReport = null;
        if (!string.IsNullOrWhiteSpace(payload.CompareBaselineHash))
        {
            if (bgraDeltaCache.TryGet(payload.CompareBaselineHash, out CachedRawBgra? baseline) && baseline is not null)
            {
                double diffRatio = ImageProcessor.ComputePixelDiffRatio(
                    baseline.BgraPixels,
                    baseline.Width,
                    baseline.Height,
                    bgra.BgraPixels,
                    bgra.Width,
                    bgra.Height);
                bool changed = !string.Equals(baseline.FrameHash, bgra.FrameHash, StringComparison.Ordinal) &&
                               diffRatio >= 0.0005;
                deltaReport = new VisualDeltaReport(
                    Compared: true,
                    VisualChanged: changed,
                    ChangedPixelRatio: Math.Round(diffRatio, 6),
                    BeforeFrameHash: baseline.FrameHash,
                    AfterFrameHash: bgra.FrameHash,
                    AfterFrameId: bgra.Geometry.FrameId,
                    Detail: changed
                        ? $"视觉帧发生变化（差异像素占比 {diffRatio * 100.0:F2}%）。"
                        : $"视觉帧未发生显著变化（差异像素占比 {diffRatio * 100.0:F2}%）。");
            }
            else
            {
                bool hashDiff = !string.Equals(payload.CompareBaselineHash, bgra.FrameHash, StringComparison.Ordinal);
                deltaReport = new VisualDeltaReport(
                    Compared: true,
                    VisualChanged: hashDiff,
                    ChangedPixelRatio: hashDiff ? -1.0 : 0.0,
                    BeforeFrameHash: payload.CompareBaselineHash,
                    AfterFrameHash: bgra.FrameHash,
                    AfterFrameId: bgra.Geometry.FrameId,
                    Detail: hashDiff ? "基线帧已被缓存淘汰，按帧哈希比对确认视觉已变化。" : "基线帧与当前帧哈希完全一致。");
            }
        }

        bgraDeltaCache.Store(bgra.FrameHash, bgra.Width, bgra.Height, bgra.BgraPixels);

        int encodeW = bgra.Width;
        int encodeH = bgra.Height;
        double imageScale = 1.0;
        string? encodedPng = null;

        var pngCacheKey = new EncodedPngCacheKey(
            bgra.FrameHash,
            payload.MaxImageEdge,
            bgra.Geometry.MonitorDpi,
            payload.RoiCropInFrame is { IsEmpty: false } r ? r : null);

        if (payload.EncodeImage &&
            bgraDeltaCache.TryGetEncodedPng(pngCacheKey, out CachedEncodedPng? cachedPng) &&
            cachedPng is not null)
        {
            encodedPng = cachedPng.Base64Png;
            encodeW = cachedPng.Width;
            encodeH = cachedPng.Height;
            imageScale = cachedPng.Scale;
        }
        else
        {
            byte[] pixelsToEncode = bgra.BgraPixels;
            if (payload.RoiCropInFrame is { IsEmpty: false } roi)
            {
                (pixelsToEncode, _, _, encodeW, encodeH) = ImageProcessor.CropBgra(
                    pixelsToEncode,
                    encodeW,
                    encodeH,
                    roi.Left,
                    roi.Top,
                    roi.Width,
                    roi.Height);
            }

            if (payload.MaxImageEdge > 0)
            {
                ScaledBgraImage scaled = ImageProcessor.DownscaleBgra(
                    pixelsToEncode,
                    encodeW,
                    encodeH,
                    payload.MaxImageEdge);
                pixelsToEncode = scaled.BgraPixels;
                encodeW = scaled.Width;
                encodeH = scaled.Height;
                imageScale = scaled.Scale;
            }

            if (payload.EncodeImage)
            {
                encodedPng = await ImageProcessor.EncodePngBase64Async(
                    pixelsToEncode,
                    encodeW,
                    encodeH,
                    bgra.Geometry.MonitorDpi,
                    ct).ConfigureAwait(false);
                bgraDeltaCache.StoreEncodedPng(
                    pngCacheKey,
                    new CachedEncodedPng(encodedPng, encodeW, encodeH, imageScale));
            }
        }

        if (deltaReport is not null)
        {
            deltaReport = deltaReport with
            {
                AfterImageWidth = encodeW,
                AfterImageHeight = encodeH,
                AfterImageScale = imageScale
            };
        }

        var captureResult = new CaptureFrameResult(
            Geometry: bgra.Geometry,
            Border: bgra.Border,
            Trust: bgra.Trust,
            ImageBase64Png: encodedPng,
            FrameHash: bgra.FrameHash,
            ImageWidth: encodeW,
            ImageHeight: encodeH,
            ImageScale: imageScale,
            ImageMimeType: encodedPng is not null ? "image/png" : null,
            VisualDelta: deltaReport);

        return captureResult;
    }

    internal static async Task<RunOcrResult> ExecuteRunOcrAsync(
        RunOcrPayload payload,
        WgcCaptureEngine captureEngine,
        WindowsMediaOcrEngine ocrEngine,
        UiaEngine uiaEngine,
        OcrToElementMapper ocrMapper,
        CancellationToken ct,
        Func<CapturedBgraFrame, OcrInputState, CancellationToken, Task<OcrRecognitionResult>>? recognizeOverride = null,
        WorkerBgraDeltaCache? bgraDeltaCache = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Target is null)
        {
            throw new InvalidDataException("Missing target WindowIdentity for RunOcr.");
        }

        CapturedBgraFrame bgra = await captureEngine.CaptureBgraAsync(
            payload.Target,
            payload.Region,
            payload.WindowRef,
            payload.KnownFramework,
            payload.IsManagedBrowser,
            ct).ConfigureAwait(false);

        WindowVisualState visualState = SecurityPrimitives.ResolveEffectiveVisualState(payload.Target);
        bool captureProtected = SecurityPrimitives.IsEffectiveCaptureProtected(payload.Target);

        bool shouldForceUpscale2x = payload.ForceUpscale2x ||
            (payload.Region.HasValue &&
             bgra.Width <= 1200 &&
             bgra.Height <= 900 &&
             bgra.Width * 2 <= ocrEngine.MaxImageDimension &&
             bgra.Height * 2 <= ocrEngine.MaxImageDimension);

        var ocrState = new OcrInputState(
            VisualState: visualState,
            CaptureProtected: captureProtected,
            FrameTrust: bgra.Trust,
            LanguageTag: payload.LanguageTag,
            ForceUpscale2x: shouldForceUpscale2x);

        // V4.1/P2-3 并行化：Trusted 帧且需 UIA 交叉绑定时，并发启动 WinRT OCR 与 UIA 树遍历，并绑定独立取消源防止 0 命中或异常遗留孤儿遍历
        using CancellationTokenSource? uiaPreloadCts = (recognizeOverride is null && bgra.Trust == FrameTrust.Trusted && payload.IncludeUiaCrossConfirm)
            ? CancellationTokenSource.CreateLinkedTokenSource(ct)
            : null;
        Task<ElementSnapshotSummary?>? parallelUiaTask = null;
        if (uiaPreloadCts is not null)
        {
            int parallelMaxNodes = Math.Clamp(payload.MaxNodes > 0 ? payload.MaxNodes : 150, 1, 500);
            int parallelMaxDepth = Math.Clamp(payload.MaxDepth > 0 ? payload.MaxDepth : 12, 1, 32);
            CancellationToken preloadToken = uiaPreloadCts.Token;
            parallelUiaTask = Task.Run(async () =>
            {
                try
                {
                    return await uiaEngine.ObserveTreeAsync(
                        payload.Target,
                        query: null,
                        scopeElement: null,
                        sinceSnapshotId: null,
                        maxNodes: parallelMaxNodes,
                        maxDepth: parallelMaxDepth,
                        windowRef: payload.WindowRef,
                        ct: preloadToken).ConfigureAwait(false);
                }
                catch
                {
                    return null;
                }
            }, preloadToken);
        }

        OcrRecognitionResult ocr;
        try
        {
            ocr = recognizeOverride is not null
                ? await recognizeOverride(bgra, ocrState, ct).ConfigureAwait(false)
                : await ocrEngine.RecognizeDetailedAsync(
                    bgra.BgraPixels,
                    bgra.Width,
                    bgra.Height,
                    ocrState,
                    ct).ConfigureAwait(false);

            if (recognizeOverride is null &&
                !shouldForceUpscale2x &&
                ocr.Lines.Count == 0 &&
                bgra.Width * 2 <= ocrEngine.MaxImageDimension &&
                bgra.Height * 2 <= ocrEngine.MaxImageDimension)
            {
                OcrInputState retry2xState = ocrState with { ForceUpscale2x = true };
                ocr = await ocrEngine.RecognizeDetailedAsync(
                    bgra.BgraPixels,
                    bgra.Width,
                    bgra.Height,
                    retry2xState,
                    ct).ConfigureAwait(false);
            }

            // 即使 OCR 识别出 0 行或后续未走 UIA 交叉确认，识别后也必须立即复核抓屏后窗口可见性与防截屏状态，防 TOCTOU 窗口期漏放。
            EnsureCapturedFrameFresh(captureEngine, bgra.Geometry, payload.Target);
        }
        catch
        {
            uiaPreloadCts?.Cancel();
            throw;
        }

        string? normalizedQuery = string.IsNullOrWhiteSpace(payload.Query)
            ? null
            : CjkWhitespaceNormalizer.NormalizeSingleLine(payload.Query);

        IReadOnlyList<OcrLineHit> hitsToBind = FilterOcrHitsByQuery(ocr.Lines, normalizedQuery);
        if (hitsToBind.Count == 0 && uiaPreloadCts is not null)
        {
            uiaPreloadCts.Cancel();
        }

        ElementSnapshotSummary? snapshot = null;
        IReadOnlyList<OcrBoundTarget> boundTargets = Array.Empty<OcrBoundTarget>();
        if (hitsToBind.Count > 0 && payload.IncludeUiaCrossConfirm)
        {
            EnsureCapturedFrameFresh(captureEngine, bgra.Geometry, payload.Target);

            if (bgra.Trust == FrameTrust.Trusted)
            {
                int maxNodes = Math.Clamp(payload.MaxNodes > 0 ? payload.MaxNodes : 150, 1, 500);
                int maxDepth = Math.Clamp(payload.MaxDepth > 0 ? payload.MaxDepth : 12, 1, 32);
                snapshot = parallelUiaTask is not null
                    ? await parallelUiaTask.ConfigureAwait(false)
                    : null;
                snapshot ??= await uiaEngine.ObserveTreeAsync(
                    payload.Target,
                    query: null,
                    scopeElement: null,
                    sinceSnapshotId: null,
                    maxNodes: maxNodes,
                    maxDepth: maxDepth,
                    windowRef: payload.WindowRef,
                    ct: ct).ConfigureAwait(false);

                EnsureCapturedFrameFresh(captureEngine, bgra.Geometry, payload.Target);

                bool isOccluded = visualState == WindowVisualState.Occluded;
                if (isOccluded)
                {
                    // 遮挡态窗口若走屏幕级 ElementFromPointBuildCache 100% 命中上层前景窗；改为基于目标窗口自身 UIA 树的矩形+文本严格交叉验证。
                    if (normalizedQuery is not null)
                    {
                        boundTargets = await BindUniqueQueryHitsAsync(
                            normalizedQuery,
                            hitsToBind,
                            bgra,
                            snapshot.Elements,
                            ocrMapper,
                            elementFromPointAsync: null,
                            payload.Target.Generation,
                            ct).ConfigureAwait(false);
                    }
                    else
                    {
                        boundTargets = await ocrMapper.BindBatchAsync(
                            hitsToBind,
                            bgra.Geometry,
                            elementFromPointAsync: null,
                            candidateElements: snapshot.Elements,
                            frameTrust: bgra.Trust,
                            expectedWindowGeneration: payload.Target.Generation,
                            ct: ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    UiaBatchDetailedPointProbeAsync guardedBatchProbe = async (screenPoints, token) =>
                    {
                        EnsureCapturedFrameFresh(captureEngine, bgra.Geometry, payload.Target);
                        IReadOnlyList<UiaEngine.UiaPointProbeDetail> details = await uiaEngine.ProbePointsBatchAsync(
                            payload.Target,
                            screenPoints,
                            snapshot.Elements,
                            token).ConfigureAwait(false);
                        EnsureCapturedFrameFresh(captureEngine, bgra.Geometry, payload.Target);

                        var results = new UiaPointProbeResult[details.Count];
                        for (int i = 0; i < details.Count; i++)
                        {
                            results[i] = MapProbeDetail(details[i]);
                        }

                        return results;
                    };

                    if (normalizedQuery is not null)
                    {
                        boundTargets = await BindUniqueQueryHitsAsync(
                            normalizedQuery,
                            hitsToBind,
                            bgra,
                            snapshot.Elements,
                            ocrMapper,
                            guardedBatchProbe,
                            payload.Target.Generation,
                            ct).ConfigureAwait(false);
                    }
                    else
                    {
                        boundTargets = await ocrMapper.BindBatchAsync(
                            hitsToBind,
                            bgra.Geometry,
                            batchDetailedPointProbeAsync: guardedBatchProbe,
                            candidateElements: snapshot.Elements,
                            frameTrust: bgra.Trust,
                            expectedWindowGeneration: payload.Target.Generation,
                            ct: ct).ConfigureAwait(false);
                    }
                }

                EnsureCapturedFrameFresh(captureEngine, bgra.Geometry, payload.Target);
            }
            else
            {
                boundTargets = await ocrMapper.BindBatchAsync(
                    hitsToBind,
                    bgra.Geometry,
                    elementFromPointAsync: null,
                    candidateElements: null,
                    frameTrust: bgra.Trust,
                    expectedWindowGeneration: payload.Target.Generation,
                    ct: ct).ConfigureAwait(false);
            }
        }

        HashSet<ElementRef>? snapshotValidRefs = snapshot is not null
            ? snapshot.Elements.Select(e => e.Ref).ToHashSet()
            : null;

        var lineDtos = new List<OcrLinePayload>(hitsToBind.Count);
        foreach (OcrLineHit line in hitsToBind)
        {
            lineDtos.Add(new OcrLinePayload(
                line.Text,
                line.RawText,
                line.TopLeft,
                line.BottomRight,
                line.WasUpscaled2x));
        }

        var targetDtos = new List<OcrBoundTargetPayload>(boundTargets.Count);
        foreach (OcrBoundTarget item in boundTargets)
        {
            bool inSnapshot = item.Target is not null &&
                snapshotValidRefs is not null &&
                snapshotValidRefs.Contains(item.Target.Ref);

            if (item.IsActionable && !inSnapshot)
            {
                targetDtos.Add(new OcrBoundTargetPayload(
                    IsActionable: false,
                    ErrorCode: ErrorCode.ERR_STALE_TARGET,
                    RejectionReason: nameof(OcrBindingRejectionReason.NoUiaMatch),
                    DiagnosticMessage: "OCR 绑定目标引用不在本次有效快照中，已被 Worker 安全拦截。",
                    Text: item.Region.NormalizedText,
                    FrameTopLeft: item.Region.FrameTopLeft,
                    FrameBottomRight: item.Region.FrameBottomRight,
                    ScreenBounds: item.Region.ScreenBounds,
                    ScreenCenter: item.Region.ScreenCenter,
                    ClientCenter: item.Region.ClientCenter,
                    TargetLogicalCenter: item.Region.TargetLogicalCenter,
                    Target: null));
                continue;
            }

            targetDtos.Add(new OcrBoundTargetPayload(
                item.IsActionable,
                item.ErrorCode,
                item.RejectionReason.ToString(),
                item.DiagnosticMessage,
                item.Region.NormalizedText,
                item.Region.FrameTopLeft,
                item.Region.FrameBottomRight,
                item.Region.ScreenBounds,
                item.Region.ScreenCenter,
                item.Region.ClientCenter,
                item.Region.TargetLogicalCenter,
                item.Target));
        }

        ElementSnapshotSummary? returnedSnapshot = snapshot;
        if (returnedSnapshot is not null && payload.InteractiveOnly)
        {
            returnedSnapshot = returnedSnapshot with { Elements = FilterInteractiveElements(returnedSnapshot.Elements) };
        }

        string? optionalEncodedPng = null;
        int outImageW = 0;
        int outImageH = 0;
        double outImageScale = 1.0;

        // 裁决 #2.3：纯 ocr 模式 IncludeImage=false，绝对禁止返回整帧 PNG 大图（ImageBase64Png 必须为 null）。
        // 仅在 hybrid 模式显式开启 includeImage=true 时编码缩放后的轻量截图。
        if (payload.IncludeImage)
        {
            int effectiveEdge = payload.MaxImageEdge > 0 ? payload.MaxImageEdge : 1280;
            var pngKey = new EncodedPngCacheKey(bgra.FrameHash, effectiveEdge, bgra.Geometry.MonitorDpi, null);
            if (bgraDeltaCache is not null &&
                bgraDeltaCache.TryGetEncodedPng(pngKey, out CachedEncodedPng? cachedHybridPng) &&
                cachedHybridPng is not null)
            {
                optionalEncodedPng = cachedHybridPng.Base64Png;
                outImageW = cachedHybridPng.Width;
                outImageH = cachedHybridPng.Height;
                outImageScale = cachedHybridPng.Scale;
            }
            else
            {
                ScaledBgraImage scaled = ImageProcessor.DownscaleBgra(
                    bgra.BgraPixels,
                    bgra.Width,
                    bgra.Height,
                    effectiveEdge);
                optionalEncodedPng = await ImageProcessor.EncodePngBase64Async(
                    scaled.BgraPixels,
                    scaled.Width,
                    scaled.Height,
                    bgra.Geometry.MonitorDpi,
                    ct).ConfigureAwait(false);
                outImageW = scaled.Width;
                outImageH = scaled.Height;
                outImageScale = scaled.Scale;
                bgraDeltaCache?.StoreEncodedPng(
                    pngKey,
                    new CachedEncodedPng(optionalEncodedPng, outImageW, outImageH, outImageScale));
            }
        }

        return new RunOcrResult(
            Geometry: bgra.Geometry,
            Border: bgra.Border,
            Trust: bgra.Trust,
            FrameHash: bgra.FrameHash,
            ImageBase64Png: optionalEncodedPng,
            LanguageTag: ocr.LanguageTag,
            NormalizedFullText: ocr.NormalizedFullText,
            UsedTiling: ocr.UsedTiling,
            TileCount: ocr.TileCount,
            UsedSmallTextUpscale: ocr.UsedSmallTextUpscale,
            UpscaledRegionCount: ocr.UpscaledRegionCount,
            Lines: lineDtos,
            Targets: targetDtos,
            Snapshot: returnedSnapshot,
            ImageWidth: outImageW,
            ImageHeight: outImageH,
            ImageScale: outImageScale);
    }

    internal static async Task<ObserveSomResult> ExecuteObserveSomAsync(
        ObserveSomPayload payload,
        WgcCaptureEngine captureEngine,
        WindowsMediaOcrEngine ocrEngine,
        UiaEngine uiaEngine,
        WorkerBgraDeltaCache bgraDeltaCache,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Target is null)
        {
            throw new InvalidDataException("Missing target WindowIdentity for ObserveSom.");
        }

        int maxNodes = Math.Clamp(payload.MaxNodes > 0 ? payload.MaxNodes : 200, 1, 500);
        int maxDepth = Math.Clamp(payload.MaxDepth > 0 ? payload.MaxDepth : 14, 1, 32);
        int maxMarks = Math.Clamp(payload.MaxMarks > 0 ? payload.MaxMarks : 40, 1, 150);

        // V4.1 并行化：WGC 抓屏与 UIA 树采集并发执行，减少约 150-300ms 串行等待
        Task<CapturedBgraFrame> captureTask = captureEngine.CaptureBgraAsync(
            payload.Target,
            payload.Region,
            payload.WindowRef,
            payload.KnownFramework,
            payload.IsManagedBrowser,
            ct);

        Task<ElementSnapshotSummary?> uiaTask = Task.Run(async () =>
        {
            try
            {
                return await uiaEngine.ObserveTreeAsync(
                    payload.Target,
                    query: null,
                    scopeElement: null,
                    sinceSnapshotId: null,
                    maxNodes: maxNodes,
                    maxDepth: maxDepth,
                    windowRef: payload.WindowRef,
                    ct: ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // 自绘/非标准窗口 UIA 偶发失败时继续以 OCR 兜底标注
                return null;
            }
        }, ct);

        await Task.WhenAll(captureTask, uiaTask).ConfigureAwait(false);
        CapturedBgraFrame bgra = await captureTask.ConfigureAwait(false);
        ElementSnapshotSummary? snapshot = await uiaTask.ConfigureAwait(false);
        EnsureCapturedFrameFresh(captureEngine, bgra.Geometry, payload.Target);

        bgraDeltaCache.Store(bgra.FrameHash, bgra.Width, bgra.Height, bgra.BgraPixels);

        string? normalizedQuery = string.IsNullOrWhiteSpace(payload.Query)
            ? null
            : payload.Query.Trim();

        var marks = new List<SomMarkEntry>(maxMarks);
        if (snapshot is not null)
        {
            IReadOnlyList<ObservedElement> interactive = FilterInteractiveElements(snapshot.Elements);
            var uiaCandidates = new List<(ObservedElement Element, FramePx TopLeft, FramePx BottomRight, FramePx Center)>(interactive.Count);

            foreach (ObservedElement el in interactive)
            {
                if (el.IsPassword || el.IsOffscreen || !el.IsEnabled)
                {
                    continue;
                }

                ScreenRect bounds = el.Fingerprint.Bounds;
                if (bounds.IsEmpty || bounds.Width < 6 || bounds.Height < 6)
                {
                    continue;
                }

                string label = !string.IsNullOrWhiteSpace(el.Fingerprint.Name)
                    ? el.Fingerprint.Name
                    : !string.IsNullOrWhiteSpace(el.Fingerprint.AutomationId)
                        ? el.Fingerprint.AutomationId
                        : (el.SafeValuePreview ?? string.Empty);

                // V4.1 SoM 瘦身：过滤 Qt/CEF 中大量无名布局容器（Group/Pane/Window/Custom/Image/Text），避免标号过多导致 JSON 超过 10KB 落盘
                if (string.IsNullOrWhiteSpace(label) &&
                    el.Fingerprint.ControlType is "Group" or "Pane" or "Window" or "Custom" or "Image" or "Text" or "ToolBar" or "TitleBar" or "Header")
                {
                    continue;
                }

                if (normalizedQuery is not null &&
                    !label.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase) &&
                    !el.Fingerprint.ControlType.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                FramePx tl = CoordinateConverter.ScreenToFrame(new ScreenPx(bounds.Left, bounds.Top), bgra.Geometry);
                FramePx br = CoordinateConverter.ScreenToFrame(new ScreenPx(bounds.Right, bounds.Bottom), bgra.Geometry);

                int cLeft = Math.Clamp(tl.X, 0, bgra.Width - 1);
                int cTop = Math.Clamp(tl.Y, 0, bgra.Height - 1);
                int cRight = Math.Clamp(br.X, 0, bgra.Width);
                int cBottom = Math.Clamp(br.Y, 0, bgra.Height);
                if (cRight - cLeft < 6 || cBottom - cTop < 6)
                {
                    continue;
                }

                // 过滤掉几乎覆盖整张窗口的顶层容器，避免遮挡真正可点击元素
                double areaRatio = ((double)(cRight - cLeft) * (cBottom - cTop)) / Math.Max(1.0, (double)bgra.Width * bgra.Height);
                if (areaRatio > 0.88 && el.Fingerprint.ControlType is not ("Edit" or "Document"))
                {
                    continue;
                }

                var clippedTl = new FramePx(cLeft, cTop);
                var clippedBr = new FramePx(cRight, cBottom);
                var center = new FramePx((cLeft + cRight) / 2, (cTop + cBottom) / 2);
                uiaCandidates.Add((el, clippedTl, clippedBr, center));
            }

            uiaCandidates.Sort(static (a, b) =>
            {
                int rowA = a.TopLeft.Y / 24;
                int rowB = b.TopLeft.Y / 24;
                int cmp = rowA.CompareTo(rowB);
                return cmp != 0 ? cmp : a.TopLeft.X.CompareTo(b.TopLeft.X);
            });

            foreach (var item in uiaCandidates)
            {
                if (marks.Count >= maxMarks)
                {
                    break;
                }

                if (IsNearDuplicateMark(marks, item.TopLeft, item.BottomRight))
                {
                    continue;
                }

                string label = !string.IsNullOrWhiteSpace(item.Element.Fingerprint.Name)
                    ? item.Element.Fingerprint.Name
                    : !string.IsNullOrWhiteSpace(item.Element.Fingerprint.AutomationId)
                        ? item.Element.Fingerprint.AutomationId
                        : (item.Element.SafeValuePreview ?? item.Element.Fingerprint.ControlType);

                marks.Add(new SomMarkEntry(
                    MarkId: marks.Count + 1,
                    Source: "uia",
                    ElementRef: item.Element.Ref,
                    ControlType: item.Element.Fingerprint.ControlType,
                    Label: label,
                    FrameCenter: item.Center,
                    FrameTopLeft: item.TopLeft,
                    FrameBottomRight: item.BottomRight,
                    ScreenBounds: item.Element.Fingerprint.Bounds,
                    SupportedActions: item.Element.SupportedActions));
            }
        }

        bool usedOcrFallback = false;
        if (marks.Count < 3)
        {
            try
            {
                bool force2x = payload.ForceUpscale2x ||
                    (payload.Region.HasValue &&
                     bgra.Width <= 1200 &&
                     bgra.Height <= 900 &&
                     bgra.Width * 2 <= ocrEngine.MaxImageDimension &&
                     bgra.Height * 2 <= ocrEngine.MaxImageDimension);

                WindowVisualState somVisualState = SecurityPrimitives.ResolveEffectiveVisualState(payload.Target);
                bool somCaptureProtected = SecurityPrimitives.IsEffectiveCaptureProtected(payload.Target);

                var ocrState = new OcrInputState(
                    VisualState: somVisualState,
                    CaptureProtected: somCaptureProtected,
                    FrameTrust: bgra.Trust,
                    ForceUpscale2x: force2x);

                OcrRecognitionResult ocrRes = await ocrEngine.RecognizeDetailedAsync(
                    bgra.BgraPixels,
                    bgra.Width,
                    bgra.Height,
                    ocrState,
                    ct).ConfigureAwait(false);

                if (ocrRes.Lines.Count == 0 &&
                    !force2x &&
                    bgra.Width * 2 <= ocrEngine.MaxImageDimension &&
                    bgra.Height * 2 <= ocrEngine.MaxImageDimension)
                {
                    ocrRes = await ocrEngine.RecognizeDetailedAsync(
                        bgra.BgraPixels,
                        bgra.Width,
                        bgra.Height,
                        ocrState with { ForceUpscale2x = true },
                        ct).ConfigureAwait(false);
                }

                usedOcrFallback = ocrRes.Lines.Count > 0;
                foreach (OcrLineHit line in ocrRes.Lines)
                {
                    if (marks.Count >= maxMarks)
                    {
                        break;
                    }

                    if (normalizedQuery is not null &&
                        !line.Text.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (IsNearDuplicateMark(marks, line.TopLeft, line.BottomRight))
                    {
                        continue;
                    }

                    var center = new FramePx(
                        (line.TopLeft.X + line.BottomRight.X) / 2,
                        (line.TopLeft.Y + line.BottomRight.Y) / 2);
                    ScreenPx sTl = CoordinateConverter.FrameToScreen(line.TopLeft, bgra.Geometry);
                    ScreenPx sBr = CoordinateConverter.FrameToScreen(line.BottomRight, bgra.Geometry);

                    marks.Add(new SomMarkEntry(
                        MarkId: marks.Count + 1,
                        Source: "ocr",
                        ElementRef: null,
                        ControlType: "OcrText",
                        Label: line.Text,
                        FrameCenter: center,
                        FrameTopLeft: line.TopLeft,
                        FrameBottomRight: line.BottomRight,
                        ScreenBounds: new ScreenRect(sTl.X, sTl.Y, sBr.X, sBr.Y),
                        SupportedActions: [ActionKind.Click, ActionKind.DoubleClick, ActionKind.RightClick, ActionKind.Hover]));
                }
            }
            catch
            {
                // 本机缺少 OCR 语言包时不阻断纯视觉 SoM 返回
            }
        }

        int effectiveMaxEdge = payload.MaxImageEdge > 0 ? payload.MaxImageEdge : 1280;
        ScaledBgraImage scaled = ImageProcessor.DownscaleBgra(bgra.BgraPixels, bgra.Width, bgra.Height, effectiveMaxEdge);
        byte[] annotated = SomOverlayRenderer.RenderAnnotations(scaled.BgraPixels, scaled.Width, scaled.Height, marks, scaled.Scale);
        string pngBase64 = await ImageProcessor.EncodePngBase64Async(
            annotated,
            scaled.Width,
            scaled.Height,
            bgra.Geometry.MonitorDpi,
            ct).ConfigureAwait(false);

        ElementSnapshotSummary? compactSnap = snapshot is not null
            ? snapshot with { Elements = FilterInteractiveElements(snapshot.Elements) }
            : null;

        return new ObserveSomResult(
            Geometry: bgra.Geometry,
            Border: bgra.Border,
            Trust: bgra.Trust,
            FrameHash: bgra.FrameHash,
            ImageBase64Png: pngBase64,
            ImageWidth: scaled.Width,
            ImageHeight: scaled.Height,
            ImageScale: scaled.Scale,
            Marks: marks,
            Snapshot: compactSnap,
            UsedOcrFallback: usedOcrFallback);
    }

    internal static IReadOnlyList<ObservedElement> FilterInteractiveElements(IReadOnlyList<ObservedElement> elements)
    {
        if (elements.Count == 0)
        {
            return elements;
        }

        var filtered = new List<ObservedElement>(elements.Count);
        foreach (ObservedElement el in elements)
        {
            if (IsInteractiveControl(el))
            {
                filtered.Add(el);
            }
        }

        return filtered;
    }

    private static bool IsInteractiveControl(ObservedElement el)
    {
        if (el.IsOffscreen)
        {
            return false;
        }

        if (el.SupportedActions.Count > 0)
        {
            bool onlyPassiveScroll = true;
            for (int i = 0; i < el.SupportedActions.Count; i++)
            {
                if (el.SupportedActions[i] is not (ActionKind.Scroll or ActionKind.ScrollIntoView))
                {
                    onlyPassiveScroll = false;
                    break;
                }
            }

            // 仅含 Scroll / ScrollIntoView 的容器与静态节点不是真实可交互控件
            if (onlyPassiveScroll &&
                el.Fingerprint.ControlType is "Pane" or "Group" or "Custom" or "Window" or "Image" or "Text" or "ToolBar" or "StatusBar" or "TitleBar" or "Header")
            {
                return false;
            }

            return true;
        }

        return el.Fingerprint.ControlType is
            "Button" or "Edit" or "CheckBox" or "RadioButton" or "ComboBox" or
            "Hyperlink" or "MenuItem" or "TabItem" or "ListItem" or "TreeItem" or
            "Slider" or "Spinner" or "DataItem" or "SplitButton" or "Document";
    }

    private static bool IsNearDuplicateMark(List<SomMarkEntry> existing, FramePx tl, FramePx br)
    {
        int cx = (tl.X + br.X) / 2;
        int cy = (tl.Y + br.Y) / 2;
        int w = Math.Max(1, br.X - tl.X);
        int h = Math.Max(1, br.Y - tl.Y);
        for (int i = 0; i < existing.Count; i++)
        {
            SomMarkEntry other = existing[i];
            if (Math.Abs(other.FrameCenter.X - cx) <= 6 &&
                Math.Abs(other.FrameCenter.Y - cy) <= 6 &&
                Math.Abs((other.FrameBottomRight.X - other.FrameTopLeft.X) - w) <= 12 &&
                Math.Abs((other.FrameBottomRight.Y - other.FrameTopLeft.Y) - h) <= 12)
            {
                return true;
            }
        }

        return false;
    }

    private static void EnsureCapturedFrameFresh(
        WgcCaptureEngine captureEngine,
        FrameGeometry geometry,
        WindowIdentity target)
    {
        if (!captureEngine.TryValidateFrameFreshness(geometry, target, out ErrorCode freshErr, out string? freshReason))
        {
            throw new CaptureOperationException(
                freshErr != ErrorCode.None ? freshErr : ErrorCode.ERR_FRAME_STALE,
                freshReason ?? "抓屏帧已因窗口状态或几何变化而失效。",
                dispatched: true,
                latestGeometryVersion: captureEngine.GetCurrentGeometryVersion(target));
        }
    }

    private static IReadOnlyList<OcrLineHit> FilterOcrHitsByQuery(
        IReadOnlyList<OcrLineHit> allLines,
        string? normalizedQuery)
    {
        if (normalizedQuery is null || allLines.Count == 0)
        {
            return allLines;
        }

        string compactQuery = normalizedQuery.Replace(" ", string.Empty, StringComparison.Ordinal);
        var matched = new List<OcrLineHit>();
        foreach (OcrLineHit line in allLines)
        {
            string lineNorm = CjkWhitespaceNormalizer.NormalizeSingleLine(line.Text);
            string lineCompact = lineNorm.Replace(" ", string.Empty, StringComparison.Ordinal);
            if (lineNorm.Contains(normalizedQuery, StringComparison.OrdinalIgnoreCase) ||
                lineCompact.Contains(compactQuery, StringComparison.OrdinalIgnoreCase) ||
                OcrToElementMapper.AreTextsSimilar(normalizedQuery, lineNorm, minCoverageRatio: 0.65))
            {
                matched.Add(line);
            }
        }

        return matched;
    }

    private static UiaPointProbeResult MapProbeDetail(UiaEngine.UiaPointProbeDetail detail) =>
        detail.Kind switch
        {
            UiaEngine.UiaPointHitKind.SnapshotElement or UiaEngine.UiaPointHitKind.UnboundElement =>
                new UiaPointProbeResult(UiaPointProbeStatus.Hit, detail.Element, detail.Diagnostic),
            UiaEngine.UiaPointHitKind.OutOfSnapshot =>
                new UiaPointProbeResult(UiaPointProbeStatus.OutOfSnapshot, detail.Element, detail.Diagnostic),
            UiaEngine.UiaPointHitKind.CrossWindowOrProcess =>
                new UiaPointProbeResult(UiaPointProbeStatus.CrossWindowOrProcess, detail.Element, detail.Diagnostic),
            UiaEngine.UiaPointHitKind.Ambiguous =>
                new UiaPointProbeResult(UiaPointProbeStatus.Ambiguous, detail.Element, detail.Diagnostic),
            UiaEngine.UiaPointHitKind.ProbeFailed =>
                new UiaPointProbeResult(UiaPointProbeStatus.ProbeFailed, detail.Element, detail.Diagnostic),
            _ =>
                new UiaPointProbeResult(UiaPointProbeStatus.Empty, null, detail.Diagnostic)
        };

    internal static Task<IReadOnlyList<OcrBoundTarget>> BindUniqueQueryHitsAsync(
        string normalizedQuery,
        IReadOnlyList<OcrLineHit> matchedHits,
        CapturedBgraFrame bgra,
        IReadOnlyList<ObservedElement> snapshotElements,
        OcrToElementMapper ocrMapper,
        UiaElementFromPointAsync? elementFromPointAsync,
        long expectedWindowGeneration,
        CancellationToken ct) =>
        BindUniqueQueryHitsCoreAsync(
            normalizedQuery,
            matchedHits,
            bgra,
            snapshotElements,
            ocrMapper,
            elementFromPointAsync,
            detailedPointProbeAsync: null,
            batchDetailedPointProbeAsync: null,
            expectedWindowGeneration,
            ct);

    internal static Task<IReadOnlyList<OcrBoundTarget>> BindUniqueQueryHitsAsync(
        string normalizedQuery,
        IReadOnlyList<OcrLineHit> matchedHits,
        CapturedBgraFrame bgra,
        IReadOnlyList<ObservedElement> snapshotElements,
        OcrToElementMapper ocrMapper,
        UiaDetailedPointProbeAsync detailedPointProbeAsync,
        long expectedWindowGeneration,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(detailedPointProbeAsync);
        return BindUniqueQueryHitsCoreAsync(
            normalizedQuery,
            matchedHits,
            bgra,
            snapshotElements,
            ocrMapper,
            elementFromPointAsync: null,
            detailedPointProbeAsync,
            batchDetailedPointProbeAsync: null,
            expectedWindowGeneration,
            ct);
    }

    internal static Task<IReadOnlyList<OcrBoundTarget>> BindUniqueQueryHitsAsync(
        string normalizedQuery,
        IReadOnlyList<OcrLineHit> matchedHits,
        CapturedBgraFrame bgra,
        IReadOnlyList<ObservedElement> snapshotElements,
        OcrToElementMapper ocrMapper,
        UiaBatchDetailedPointProbeAsync batchDetailedPointProbeAsync,
        long expectedWindowGeneration,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(batchDetailedPointProbeAsync);
        return BindUniqueQueryHitsCoreAsync(
            normalizedQuery,
            matchedHits,
            bgra,
            snapshotElements,
            ocrMapper,
            elementFromPointAsync: null,
            detailedPointProbeAsync: null,
            batchDetailedPointProbeAsync,
            expectedWindowGeneration,
            ct);
    }

    private static async Task<IReadOnlyList<OcrBoundTarget>> BindUniqueQueryHitsCoreAsync(
        string normalizedQuery,
        IReadOnlyList<OcrLineHit> matchedHits,
        CapturedBgraFrame bgra,
        IReadOnlyList<ObservedElement> snapshotElements,
        OcrToElementMapper ocrMapper,
        UiaElementFromPointAsync? elementFromPointAsync,
        UiaDetailedPointProbeAsync? detailedPointProbeAsync,
        UiaBatchDetailedPointProbeAsync? batchDetailedPointProbeAsync,
        long expectedWindowGeneration,
        CancellationToken ct)
    {
        if (matchedHits.Count == 0)
        {
            return Array.Empty<OcrBoundTarget>();
        }

        // 1. 多处 OCR 区域命中查询文本时，严格拒绝全部并标注 TextAmbiguity / ERR_AMBIGUOUS_TARGET。
        if (matchedHits.Count > 1)
        {
            var ambiguousResults = new OcrBoundTarget[matchedHits.Count];
            for (int i = 0; i < matchedHits.Count; i++)
            {
                OcrLineHit hit = matchedHits[i];
                MappedOcrRegion region = OcrToElementMapper.MapRegion(
                    hit.Text,
                    hit.TopLeft,
                    hit.BottomRight,
                    bgra.Geometry);
                ambiguousResults[i] = new OcrBoundTarget(
                    IsActionable: false,
                    ErrorCode: ErrorCode.ERR_AMBIGUOUS_TARGET,
                    RejectionReason: OcrBindingRejectionReason.TextAmbiguity,
                    DiagnosticMessage: $"查询文本 '{normalizedQuery}' 在当前帧 OCR 中匹配到 {matchedHits.Count} 处歧义候选区域，拒绝自动择一操作。",
                    Region: region,
                    Target: null,
                    OverlappingCandidates: Array.Empty<ObservedElement>());
            }

            return ambiguousResults;
        }

        // 2. 若 UIA 候选快照内也存在多个匹配的可用可交互控件，按文本歧义拒收，防止仅扫到其中之一时误绑定。
        string compactQuery = normalizedQuery.Replace(" ", string.Empty, StringComparison.Ordinal);
        int uiaMatches = 0;
        foreach (ObservedElement el in snapshotElements)
        {
            if (el.SupportedActions.Count == 0 || !el.IsEnabled || el.IsOffscreen || el.IsPassword)
            {
                continue;
            }

            string elName = CjkWhitespaceNormalizer.NormalizeSingleLine(el.Fingerprint.Name);
            string elValue = CjkWhitespaceNormalizer.NormalizeSingleLine(el.SafeValuePreview);
            bool nameMatch = !string.IsNullOrEmpty(elName) &&
                (OcrToElementMapper.AreTextsSimilar(normalizedQuery, elName, 0.65) ||
                 elName.Replace(" ", string.Empty, StringComparison.Ordinal)
                     .Contains(compactQuery, StringComparison.OrdinalIgnoreCase));
            bool valueMatch = !string.IsNullOrEmpty(elValue) &&
                (OcrToElementMapper.AreTextsSimilar(normalizedQuery, elValue, 0.65) ||
                 elValue.Replace(" ", string.Empty, StringComparison.Ordinal)
                     .Contains(compactQuery, StringComparison.OrdinalIgnoreCase));

            if (nameMatch || valueMatch)
            {
                uiaMatches++;
            }
        }

        OcrLineHit singleHit = matchedHits[0];
        string singleNorm = CjkWhitespaceNormalizer.NormalizeSingleLine(singleHit.Text);

        if (uiaMatches > 1)
        {
            MappedOcrRegion region = OcrToElementMapper.MapRegion(
                singleHit.Text,
                singleHit.TopLeft,
                singleHit.BottomRight,
                bgra.Geometry);
            return
            [
                new OcrBoundTarget(
                    IsActionable: false,
                    ErrorCode: ErrorCode.ERR_AMBIGUOUS_TARGET,
                    RejectionReason: OcrBindingRejectionReason.TextAmbiguity,
                    DiagnosticMessage: $"UIA 快照存在 {uiaMatches} 个匹配查询文本 '{normalizedQuery}' 的可交互控件，拒绝歧义目标。",
                    Region: region,
                    Target: null,
                    OverlappingCandidates: Array.Empty<ObservedElement>())
            ];
        }

        OcrBoundTarget singleResult;
        if (OcrToElementMapper.AreTextsSimilar(normalizedQuery, singleNorm, 0.65))
        {
            singleResult = batchDetailedPointProbeAsync is not null
                ? await ocrMapper.FindUniqueByTextAsync(
                    normalizedQuery,
                    matchedHits,
                    bgra.Geometry,
                    batchDetailedPointProbeAsync,
                    snapshotElements,
                    bgra.Trust,
                    expectedWindowGeneration,
                    ct).ConfigureAwait(false)
                : detailedPointProbeAsync is not null
                    ? await ocrMapper.FindUniqueByTextAsync(
                        normalizedQuery,
                        matchedHits,
                        bgra.Geometry,
                        detailedPointProbeAsync,
                        snapshotElements,
                        bgra.Trust,
                        expectedWindowGeneration,
                        ct).ConfigureAwait(false)
                    : await ocrMapper.FindUniqueByTextAsync(
                        normalizedQuery,
                        matchedHits,
                        bgra.Geometry,
                        elementFromPointAsync,
                        snapshotElements,
                        bgra.Trust,
                        expectedWindowGeneration,
                        ct).ConfigureAwait(false);
        }
        else
        {
            if (batchDetailedPointProbeAsync is not null)
            {
                IReadOnlyList<OcrBoundTarget> batchSingle = await ocrMapper.BindBatchAsync(
                    [singleHit],
                    bgra.Geometry,
                    batchDetailedPointProbeAsync,
                    snapshotElements,
                    bgra.Trust,
                    expectedWindowGeneration,
                    ct).ConfigureAwait(false);
                singleResult = batchSingle[0];
            }
            else
            {
                singleResult = detailedPointProbeAsync is not null
                    ? await ocrMapper.BindAsync(
                        singleHit,
                        bgra.Geometry,
                        detailedPointProbeAsync,
                        snapshotElements,
                        bgra.Trust,
                        expectedWindowGeneration,
                        ct).ConfigureAwait(false)
                    : await ocrMapper.BindAsync(
                        singleHit,
                        bgra.Geometry,
                        elementFromPointAsync,
                        snapshotElements,
                        bgra.Trust,
                        expectedWindowGeneration,
                        ct).ConfigureAwait(false);
            }
        }

        return [singleResult];
    }
}
