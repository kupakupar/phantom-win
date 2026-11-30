using System.Collections.Concurrent;
using System.Diagnostics;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Interfaces;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Ocr;

/// <summary>
/// 基于 WinRT <see cref="Windows.Media.Ocr.OcrEngine"/> 的无包身份视觉 OCR 引擎：
/// 支持显式语言探测（缺失返回 <see cref="ErrorCode.ERR_OCR_LANGUAGE_MISSING"/>）、
/// 大图带重叠切块与词框去重合并、小字 2x 双线性放大重识、中文去空格规范化及严格的 WinRT 非托管资源释放。
/// </summary>
public sealed class WindowsMediaOcrEngine : IOcrEngine, IDisposable
{
    public const string DefaultLanguageTag = "zh-Hans";
    private const int MinTileDimensionPx = 64;
    private const int DefaultTileOverlapPx = 160;

    private readonly WindowsMediaOcrOptions _options;
    private readonly int? _maxImageDimensionOverride;
    private readonly ConcurrentDictionary<string, OcrEngine> _engineCache = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public WindowsMediaOcrEngine()
        : this(new WindowsMediaOcrOptions())
    {
    }

    public WindowsMediaOcrEngine(WindowsMediaOcrOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.DefaultLanguageTag);

        if (options.SmallLineHeightThresholdPx <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "SmallLineHeightThresholdPx 必须大于 0。");
        }

        if (options.TileOverlapPx < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "TileOverlapPx 不能为负数。");
        }

        if (options.MaxImageDimensionOverride.HasValue && options.MaxImageDimensionOverride.Value < MinTileDimensionPx)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                $"MaxImageDimensionOverride 必须大于等于 {MinTileDimensionPx}。");
        }

        _options = options;
        _maxImageDimensionOverride = options.MaxImageDimensionOverride;
    }

    /// <summary>
    /// 仅供内部与单元测试注入自定义最大图像尺寸阈值，以高速验证大图分块、重叠去重与跨块行合并。
    /// </summary>
    internal WindowsMediaOcrEngine(
        int maxImageDimension,
        int tileOverlapPx = DefaultTileOverlapPx,
        string defaultLanguageTag = DefaultLanguageTag,
        bool enableAutoSmallTextUpscale = true,
        int smallLineHeightThresholdPx = 22)
        : this(new WindowsMediaOcrOptions(
            DefaultLanguageTag: defaultLanguageTag,
            EnableAutoSmallTextUpscale: enableAutoSmallTextUpscale,
            TileOverlapPx: tileOverlapPx,
            SmallLineHeightThresholdPx: smallLineHeightThresholdPx,
            MaxImageDimensionOverride: maxImageDimension))
    {
    }

    /// <summary>
    /// 当前引擎生效的单次识别最大图像宽高阈值。
    /// </summary>
    public int MaxImageDimension => _maxImageDimensionOverride ?? checked((int)OcrEngine.MaxImageDimension);

    /// <summary>
    /// 探测本机所有已安装的 Windows OCR 语言标签。
    /// </summary>
    public static IReadOnlyList<string> GetAvailableLanguageTags()
    {
        IReadOnlyList<Language> languages = OcrEngine.AvailableRecognizerLanguages;
        if (languages.Count == 0)
        {
            return Array.Empty<string>();
        }

        var tags = new string[languages.Count];
        for (int i = 0; i < languages.Count; i++)
        {
            tags[i] = languages[i].LanguageTag;
        }

        return tags;
    }

    /// <summary>
    /// 显式探测指定语言在本机是否支持并可创建 <see cref="OcrEngine"/>。
    /// </summary>
    public static OcrLanguageProbeResult ProbeLanguage(string languageTag = DefaultLanguageTag)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(languageTag);
        string trimmed = languageTag.Trim();
        int maxDim = checked((int)OcrEngine.MaxImageDimension);

        if (!Language.IsWellFormed(trimmed))
        {
            return new OcrLanguageProbeResult(
                LanguageTag: trimmed,
                IsWellFormed: false,
                IsSupported: false,
                EngineAvailable: false,
                MaxImageDimension: maxDim,
                ErrorCode: ErrorCode.ERR_OCR_LANGUAGE_MISSING,
                Detail: $"OCR 语言标签格式无效或不受支持: '{trimmed}'。");
        }

        try
        {
            var lang = new Language(trimmed);
            bool supported = OcrEngine.IsLanguageSupported(lang);
            if (!supported)
            {
                return new OcrLanguageProbeResult(
                    LanguageTag: trimmed,
                    IsWellFormed: true,
                    IsSupported: false,
                    EngineAvailable: false,
                    MaxImageDimension: maxDim,
                    ErrorCode: ErrorCode.ERR_OCR_LANGUAGE_MISSING,
                    Detail: $"本机未安装 OCR 语言包: '{trimmed}'。");
            }

            OcrEngine? engine = OcrEngine.TryCreateFromLanguage(lang);
            if (engine is null)
            {
                return new OcrLanguageProbeResult(
                    LanguageTag: trimmed,
                    IsWellFormed: true,
                    IsSupported: true,
                    EngineAvailable: false,
                    MaxImageDimension: maxDim,
                    ErrorCode: ErrorCode.ERR_OCR_LANGUAGE_MISSING,
                    Detail: $"OcrEngine.TryCreateFromLanguage('{trimmed}') 返回 null。");
            }

            return new OcrLanguageProbeResult(
                LanguageTag: lang.LanguageTag,
                IsWellFormed: true,
                IsSupported: true,
                EngineAvailable: true,
                MaxImageDimension: maxDim,
                ErrorCode: ErrorCode.None,
                Detail: null);
        }
        catch (Exception ex)
        {
            return new OcrLanguageProbeResult(
                LanguageTag: trimmed,
                IsWellFormed: false,
                IsSupported: false,
                EngineAvailable: false,
                MaxImageDimension: maxDim,
                ErrorCode: ErrorCode.ERR_OCR_LANGUAGE_MISSING,
                Detail: $"探测 OCR 语言 '{trimmed}' 失败: {ex.Message}");
        }
    }

    public static bool IsLanguageSupported(string languageTag = DefaultLanguageTag) =>
        ProbeLanguage(languageTag).EngineAvailable;

    /// <summary>
    /// 校验并预热目标语言引擎，若本机缺失则抛出携带 <see cref="ErrorCode.ERR_OCR_LANGUAGE_MISSING"/> 的异常。
    /// </summary>
    public void EnsureLanguageAvailable(string? languageTag = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        string resolvedTag = string.IsNullOrWhiteSpace(languageTag) ? _options.DefaultLanguageTag : languageTag.Trim();
        _ = ResolveOrCreateEngine(resolvedTag);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(string Text, FramePx TopLeft, FramePx BottomRight)>> RecognizeAsync(
        byte[] bgraPixels,
        int width,
        int height,
        CancellationToken ct)
    {
        OcrRecognitionResult detailed = await RecognizeDetailedAsync(bgraPixels, width, height, state: null, ct).ConfigureAwait(false);
        return detailed.ToContractLines();
    }

    /// <summary>
    /// 使用指定目标语言执行 OCR 识别并返回标准合约行列表。
    /// </summary>
    public async Task<IReadOnlyList<(string Text, FramePx TopLeft, FramePx BottomRight)>> RecognizeAsync(
        byte[] bgraPixels,
        int width,
        int height,
        string languageTag,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(languageTag);
        OcrRecognitionResult detailed = await RecognizeDetailedAsync(
            bgraPixels,
            width,
            height,
            new OcrInputState(LanguageTag: languageTag),
            ct).ConfigureAwait(false);
        return detailed.ToContractLines();
    }

    /// <summary>
    /// 携带窗口视觉状态、防截屏标记与帧信任度上下文的 OCR 识别重载。
    /// </summary>
    public async Task<IReadOnlyList<(string Text, FramePx TopLeft, FramePx BottomRight)>> RecognizeAsync(
        byte[] bgraPixels,
        int width,
        int height,
        OcrInputState state,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(state);
        OcrRecognitionResult detailed = await RecognizeDetailedAsync(bgraPixels, width, height, state, ct).ConfigureAwait(false);
        return detailed.ToContractLines();
    }

    /// <summary>
    /// 执行完整 OCR 识别管线，返回规范化行、词框、分块与放大遥测信息。
    /// </summary>
    public async Task<OcrRecognitionResult> RecognizeDetailedAsync(
        byte[] bgraPixels,
        int width,
        int height,
        OcrInputState? state = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        ArgumentNullException.ThrowIfNull(bgraPixels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);

        long expectedBytes = (long)width * height * 4;
        if (bgraPixels.Length < expectedBytes)
        {
            throw new ArgumentException(
                $"BGRA 像素数组长度不足: 期望至少 {expectedBytes} 字节 ({width}x{height}x4)，实际 {bgraPixels.Length} 字节。",
                nameof(bgraPixels));
        }

        OcrInputState effectiveState = state ?? new OcrInputState();
        if (effectiveState.VisualState == WindowVisualState.Minimized)
        {
            throw new OcrOperationException(
                ErrorCode.ERR_WINDOW_MINIMIZED,
                $"[{ErrorCode.ERR_WINDOW_MINIMIZED}] 窗口处于最小化状态，禁止执行视觉 OCR 识别。");
        }

        if (effectiveState.VisualState == WindowVisualState.Cloaked)
        {
            throw new OcrOperationException(
                ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                $"[{ErrorCode.ERR_UNSUPPORTED_BACKGROUND}] 窗口处于隐藏（!IsWindowVisible）或 DWM Cloaked 状态，禁止执行视觉 OCR 识别。");
        }

        if (effectiveState.CaptureProtected)
        {
            throw new OcrOperationException(
                ErrorCode.ERR_CAPTURE_PROTECTED,
                $"[{ErrorCode.ERR_CAPTURE_PROTECTED}] 目标窗口受截屏保护（WDA_EXCLUDEFROMCAPTURE / WDA_MONITOR），拒绝执行视觉 OCR。");
        }

        string languageTag = string.IsNullOrWhiteSpace(effectiveState.LanguageTag)
            ? _options.DefaultLanguageTag
            : effectiveState.LanguageTag.Trim();

        OcrEngine engine = ResolveOrCreateEngine(languageTag);

        long startTick = Stopwatch.GetTimestamp();
        int maxDim = MaxImageDimension;
        bool forceUpscale = effectiveState.ForceUpscale2x || _options.ForceUpscale2x;
        bool autoUpscale = effectiveState.EnableAutoSmallTextUpscale ?? _options.EnableAutoSmallTextUpscale;

        bool usedTiling = false;
        int tileCount = 0;
        bool usedSmallTextUpscale = false;
        int upscaledRegionCount = 0;

        IReadOnlyList<OcrLineHit> lines;
        var wordPool = new List<InternalWord>(64);

        if (forceUpscale && width * 2 <= maxDim && height * 2 <= maxDim)
        {
            var wholeRegion = new ImageBufferHelper.PixelRegion(0, 0, width, height);
            List<InternalWord> upscaledWords = await RecognizeRegionUpscaled2xAsync(
                engine,
                bgraPixels,
                width,
                height,
                wholeRegion,
                maxDim,
                ct).ConfigureAwait(false);

            usedSmallTextUpscale = true;
            upscaledRegionCount = 1;
            tileCount = 1;
            lines = ReconstructLines(upscaledWords);
        }
        else if (width <= maxDim && height <= maxDim)
        {
            tileCount = 1;
            var wholeRegion = new ImageBufferHelper.PixelRegion(0, 0, width, height);
            (List<OcrLineHit> singlePassLines, List<InternalWord> singlePassWords) = await RecognizeSingleRegion1xAsync(
                engine,
                bgraPixels,
                width,
                height,
                wholeRegion,
                isWholeImage: true,
                ct).ConfigureAwait(false);

            wordPool.AddRange(singlePassWords);

            if (autoUpscale || forceUpscale)
            {
                (bool didUpscale, int regionCount) = await EnhanceSmallTextRegionsAsync(
                    engine,
                    bgraPixels,
                    width,
                    height,
                    singlePassLines,
                    wordPool,
                    maxDim,
                    forceUpscale,
                    ct).ConfigureAwait(false);

                usedSmallTextUpscale = didUpscale;
                upscaledRegionCount = regionCount;
            }

            lines = usedSmallTextUpscale
                ? ReconstructLines(wordPool)
                : singlePassLines;
        }
        else
        {
            usedTiling = true;
            List<ImageBufferHelper.PixelRegion> tiles = BuildTileGrid(width, height, maxDim, _options.TileOverlapPx);
            tileCount = tiles.Count;

            var tileWords = new List<InternalWord>(128);
            foreach (ImageBufferHelper.PixelRegion tile in tiles)
            {
                ct.ThrowIfCancellationRequested();
                (_, List<InternalWord> wordsInTile) = await RecognizeSingleRegion1xAsync(
                    engine,
                    bgraPixels,
                    width,
                    height,
                    tile,
                    isWholeImage: false,
                    ct).ConfigureAwait(false);
                tileWords.AddRange(wordsInTile);
            }

            wordPool = DeduplicateWords(tileWords);

            if (autoUpscale || forceUpscale)
            {
                List<OcrLineHit> interimLines = ReconstructLines(wordPool);
                (bool didUpscale, int regionCount) = await EnhanceSmallTextRegionsAsync(
                    engine,
                    bgraPixels,
                    width,
                    height,
                    interimLines,
                    wordPool,
                    maxDim,
                    forceUpscale,
                    ct).ConfigureAwait(false);

                usedSmallTextUpscale = didUpscale;
                upscaledRegionCount = regionCount;
            }

            lines = ReconstructLines(wordPool);
        }

        double elapsedMs = (Stopwatch.GetTimestamp() - startTick) * 1000.0 / Stopwatch.Frequency;
        string normalizedFull = string.Join('\n', lines.Select(l => l.Text));
        string rawFull = string.Join('\n', lines.Select(l => l.RawText));

        return new OcrRecognitionResult(
            LanguageTag: languageTag,
            NormalizedFullText: normalizedFull,
            RawFullText: rawFull,
            Lines: lines,
            ImageWidth: width,
            ImageHeight: height,
            UsedTiling: usedTiling,
            TileCount: tileCount,
            UsedSmallTextUpscale: usedSmallTextUpscale,
            UpscaledRegionCount: upscaledRegionCount,
            FrameTrust: effectiveState.FrameTrust,
            ElapsedMs: elapsedMs);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _engineCache.Clear();
    }

    private OcrEngine ResolveOrCreateEngine(string languageTag)
    {
        if (_engineCache.TryGetValue(languageTag, out OcrEngine? cached))
        {
            return cached;
        }

        OcrLanguageProbeResult probe = ProbeLanguage(languageTag);
        if (!probe.EngineAvailable)
        {
            throw new OcrOperationException(
                ErrorCode.ERR_OCR_LANGUAGE_MISSING,
                $"[{ErrorCode.ERR_OCR_LANGUAGE_MISSING}] {probe.Detail}",
                languageTag);
        }

        var lang = new Language(languageTag);
        OcrEngine? created = OcrEngine.TryCreateFromLanguage(lang);
        if (created is null)
        {
            throw new OcrOperationException(
                ErrorCode.ERR_OCR_LANGUAGE_MISSING,
                $"[{ErrorCode.ERR_OCR_LANGUAGE_MISSING}] 无法为语言 '{languageTag}' 创建 Windows.Media.Ocr 引擎。",
                languageTag);
        }

        _engineCache.TryAdd(languageTag, created);
        return created;
    }

    private static async Task<(List<OcrLineHit> Lines, List<InternalWord> Words)> RecognizeSingleRegion1xAsync(
        OcrEngine engine,
        byte[] bgraPixels,
        int fullWidth,
        int fullHeight,
        ImageBufferHelper.PixelRegion region,
        bool isWholeImage,
        CancellationToken ct)
    {
        OcrResult ocrResult;
        using (SoftwareBitmap bitmap = ImageBufferHelper.CreateSoftwareBitmapFromRegion(
                   bgraPixels,
                   fullWidth,
                   fullHeight,
                   region,
                   BitmapAlphaMode.Ignore))
        {
            ocrResult = await RecognizeBitmapAsync(engine, bitmap, ct).ConfigureAwait(false);
        }

        var lines = new List<OcrLineHit>(ocrResult.Lines.Count);
        var words = new List<InternalWord>(ocrResult.Lines.Count * 4);

        foreach (OcrLine ocrLine in ocrResult.Lines)
        {
            var lineWords = new List<OcrWordHit>(ocrLine.Words.Count);
            bool hasWords = ocrLine.Words.Count > 0;

            int lineMinX = int.MaxValue;
            int lineMinY = int.MaxValue;
            int lineMaxX = int.MinValue;
            int lineMaxY = int.MinValue;

            foreach (OcrWord word in ocrLine.Words)
            {
                RectBox box = ProjectWordBox(
                    word.BoundingRect,
                    scaleFactor: 1.0,
                    offsetX: region.X,
                    offsetY: region.Y,
                    clampMaxX: region.X + region.Width,
                    clampMaxY: region.Y + region.Height);

                if (box.IsEmpty || string.IsNullOrWhiteSpace(word.Text))
                {
                    continue;
                }

                bool touchesLeft = CheckTouchesLeftCutEdge(box, region);
                bool touchesRight = CheckTouchesRightCutEdge(box, region, fullWidth);
                bool touchesCutEdge = touchesLeft || touchesRight || CheckTouchesVerticalCutEdge(box, region, fullHeight);
                words.Add(new InternalWord(word.Text, box, WasUpscaled2x: false, touchesCutEdge, touchesLeft, touchesRight));
                lineWords.Add(new OcrWordHit(word.Text, box.TopLeft, box.BottomRight, WasUpscaled2x: false));

                lineMinX = Math.Min(lineMinX, box.Left);
                lineMinY = Math.Min(lineMinY, box.Top);
                lineMaxX = Math.Max(lineMaxX, box.Right);
                lineMaxY = Math.Max(lineMaxY, box.Bottom);
            }

            if (isWholeImage && hasWords && lineMinX < lineMaxX && lineMinY < lineMaxY)
            {
                string rawText = ocrLine.Text ?? string.Join(' ', lineWords.Select(w => w.Text));
                string normalized = CjkWhitespaceNormalizer.NormalizeSingleLine(rawText);
                if (!string.IsNullOrEmpty(normalized))
                {
                    lines.Add(new OcrLineHit(
                        Text: normalized,
                        RawText: rawText,
                        TopLeft: new FramePx(lineMinX, lineMinY),
                        BottomRight: new FramePx(lineMaxX, lineMaxY),
                        Words: lineWords,
                        WasUpscaled2x: false));
                }
            }
        }

        return (lines, words);
    }

    private async Task<(bool DidUpscale, int RegionCount)> EnhanceSmallTextRegionsAsync(
        OcrEngine engine,
        byte[] bgraPixels,
        int fullWidth,
        int fullHeight,
        IReadOnlyList<OcrLineHit> initialLines,
        List<InternalWord> wordPool,
        int maxDim,
        bool forceUpscale,
        CancellationToken ct)
    {
        var candidateRegions = new List<ImageBufferHelper.PixelRegion>();

        if (forceUpscale)
        {
            candidateRegions.Add(new ImageBufferHelper.PixelRegion(0, 0, fullWidth, fullHeight));
        }
        else
        {
            // 1. 对 1x 已识别但高度偏小的行做 2x 局部重识以提升准确率与字符完整性
            foreach (OcrLineHit line in initialLines)
            {
                if (line.Height > 0 && line.Height < _options.SmallLineHeightThresholdPx)
                {
                    int padX = 16;
                    int padY = Math.Max(8, line.Height / 2);
                    int left = Math.Max(0, line.TopLeft.X - padX);
                    int top = Math.Max(0, line.TopLeft.Y - padY);
                    int right = Math.Min(fullWidth, line.BottomRight.X + padX);
                    int bottom = Math.Min(fullHeight, line.BottomRight.Y + padY);
                    if (right > left && bottom > top)
                    {
                        candidateRegions.Add(new ImageBufferHelper.PixelRegion(left, top, right - left, bottom - top));
                    }
                }
            }

            // 2. 扫描未覆盖的高对比度小字条带（捕捉 1x 因字号过小而整行漏识的文本）
            List<ImageBufferHelper.PixelRegion> missedBands = ImageBufferHelper.FindMissedTextBands(
                bgraPixels,
                fullWidth,
                fullHeight,
                initialLines,
                _options.SmallLineHeightThresholdPx);
            candidateRegions.AddRange(missedBands);
        }

        if (candidateRegions.Count == 0)
        {
            return (false, 0);
        }

        List<ImageBufferHelper.PixelRegion> mergedRegions = MergeOverlappingRegions(candidateRegions, fullWidth, fullHeight);
        int appliedCount = 0;

        foreach (ImageBufferHelper.PixelRegion roi in mergedRegions)
        {
            ct.ThrowIfCancellationRequested();
            List<InternalWord> upscaledWords = await RecognizeRegionUpscaled2xAsync(
                engine,
                bgraPixels,
                fullWidth,
                fullHeight,
                roi,
                maxDim,
                ct).ConfigureAwait(false);

            if (upscaledWords.Count > 0 && MergeUpscaledWordsIntoPool(wordPool, upscaledWords, roi))
            {
                appliedCount++;
            }
        }

        if (appliedCount > 0)
        {
            List<InternalWord> deduped = DeduplicateWords(wordPool);
            wordPool.Clear();
            wordPool.AddRange(deduped);
        }

        return (appliedCount > 0, appliedCount);
    }

    private async Task<List<InternalWord>> RecognizeRegionUpscaled2xAsync(
        OcrEngine engine,
        byte[] bgraPixels,
        int fullWidth,
        int fullHeight,
        ImageBufferHelper.PixelRegion roi,
        int maxDim,
        CancellationToken ct)
    {
        int maxRoiDimFor2x = Math.Max(MinTileDimensionPx, maxDim / 2);
        if (roi.Width <= maxRoiDimFor2x && roi.Height <= maxRoiDimFor2x)
        {
            return await RecognizeSingle2xChunkAsync(engine, bgraPixels, fullWidth, fullHeight, roi, ct).ConfigureAwait(false);
        }

        int subOverlap = Math.Min(_options.TileOverlapPx / 2, Math.Max(16, maxRoiDimFor2x / 4));
        List<ImageBufferHelper.PixelRegion> subTiles = BuildTileGrid(roi.Width, roi.Height, maxRoiDimFor2x, subOverlap);
        var combined = new List<InternalWord>(32);

        foreach (ImageBufferHelper.PixelRegion localTile in subTiles)
        {
            ct.ThrowIfCancellationRequested();
            var globalTile = new ImageBufferHelper.PixelRegion(
                roi.X + localTile.X,
                roi.Y + localTile.Y,
                localTile.Width,
                localTile.Height);

            List<InternalWord> chunkWords = await RecognizeSingle2xChunkAsync(
                engine,
                bgraPixels,
                fullWidth,
                fullHeight,
                globalTile,
                ct).ConfigureAwait(false);
            combined.AddRange(chunkWords);
        }

        return DeduplicateWords(combined);
    }

    private static async Task<List<InternalWord>> RecognizeSingle2xChunkAsync(
        OcrEngine engine,
        byte[] bgraPixels,
        int fullWidth,
        int fullHeight,
        ImageBufferHelper.PixelRegion roi,
        CancellationToken ct)
    {
        OcrResult ocrResult;
        using (SoftwareBitmap upscaledBitmap = ImageBufferHelper.CreateUpscaled2xSoftwareBitmap(
                   bgraPixels,
                   fullWidth,
                   fullHeight,
                   roi,
                   BitmapAlphaMode.Ignore))
        {
            ocrResult = await RecognizeBitmapAsync(engine, upscaledBitmap, ct).ConfigureAwait(false);
        }

        var words = new List<InternalWord>(ocrResult.Lines.Count * 4);
        foreach (OcrLine ocrLine in ocrResult.Lines)
        {
            foreach (OcrWord word in ocrLine.Words)
            {
                RectBox box = ProjectWordBox(
                    word.BoundingRect,
                    scaleFactor: 2.0,
                    offsetX: roi.X,
                    offsetY: roi.Y,
                    clampMaxX: roi.X + roi.Width,
                    clampMaxY: roi.Y + roi.Height);

                if (box.IsEmpty || string.IsNullOrWhiteSpace(word.Text))
                {
                    continue;
                }

                bool touchesLeft = CheckTouchesLeftCutEdge(box, roi);
                bool touchesRight = CheckTouchesRightCutEdge(box, roi, fullWidth);
                bool touchesCut = touchesLeft || touchesRight || CheckTouchesVerticalCutEdge(box, roi, fullHeight);
                words.Add(new InternalWord(word.Text, box, WasUpscaled2x: true, touchesCut, touchesLeft, touchesRight));
            }
        }

        return words;
    }

    private static async Task<OcrResult> RecognizeBitmapAsync(
        OcrEngine engine,
        SoftwareBitmap bitmap,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var asyncOp = engine.RecognizeAsync(bitmap);
        using CancellationTokenRegistration reg = ct.Register(() =>
        {
            try
            {
                asyncOp.Cancel();
            }
            catch
            {
            }
        });

        return await asyncOp.AsTask().ConfigureAwait(false);
    }

    internal static List<ImageBufferHelper.PixelRegion> BuildTileGrid(
        int width,
        int height,
        int maxTileDimension,
        int requestedOverlap)
    {
        int tileSize = Math.Max(MinTileDimensionPx, maxTileDimension);
        int effectiveOverlap = Math.Clamp(requestedOverlap, 0, Math.Max(0, tileSize / 2));
        int stride = Math.Max(1, tileSize - effectiveOverlap);

        List<(int Start, int Size)> xSlices = BuildAxisSlices(width, tileSize, stride);
        List<(int Start, int Size)> ySlices = BuildAxisSlices(height, tileSize, stride);

        var tiles = new List<ImageBufferHelper.PixelRegion>(xSlices.Count * ySlices.Count);
        foreach ((int y, int h) in ySlices)
        {
            foreach ((int x, int w) in xSlices)
            {
                tiles.Add(new ImageBufferHelper.PixelRegion(x, y, w, h));
            }
        }

        return tiles;
    }

    private static List<(int Start, int Size)> BuildAxisSlices(int totalLength, int tileSize, int stride)
    {
        var slices = new List<(int Start, int Size)>();
        for (int pos = 0; ;)
        {
            int len = Math.Min(tileSize, totalLength - pos);
            slices.Add((pos, len));
            if (pos + len >= totalLength)
            {
                break;
            }

            pos += stride;
        }

        return slices;
    }

    private static RectBox ProjectWordBox(
        Windows.Foundation.Rect rect,
        double scaleFactor,
        int offsetX,
        int offsetY,
        int clampMaxX,
        int clampMaxY)
    {
        int left = Math.Clamp(offsetX + OcrMath.RoundToInt(rect.X / scaleFactor), offsetX, clampMaxX);
        int top = Math.Clamp(offsetY + OcrMath.RoundToInt(rect.Y / scaleFactor), offsetY, clampMaxY);
        int right = Math.Clamp(offsetX + OcrMath.RoundToInt((rect.X + rect.Width) / scaleFactor), offsetX, clampMaxX);
        int bottom = Math.Clamp(offsetY + OcrMath.RoundToInt((rect.Y + rect.Height) / scaleFactor), offsetY, clampMaxY);
        return new RectBox(left, top, right, bottom);
    }

    private static bool CheckTouchesLeftCutEdge(RectBox box, ImageBufferHelper.PixelRegion tile) =>
        tile.X > 0 && box.Left <= tile.X + Math.Max(20, box.Height);

    private static bool CheckTouchesRightCutEdge(RectBox box, ImageBufferHelper.PixelRegion tile, int fullWidth) =>
        tile.X + tile.Width < fullWidth && box.Right >= tile.X + tile.Width - Math.Max(20, box.Height);

    private static bool CheckTouchesVerticalCutEdge(RectBox box, ImageBufferHelper.PixelRegion tile, int fullHeight)
    {
        int margin = Math.Max(8, box.Height / 2);
        return (tile.Y > 0 && box.Top <= tile.Y + margin) ||
               (tile.Y + tile.Height < fullHeight && box.Bottom >= tile.Y + tile.Height - margin);
    }

    private static List<ImageBufferHelper.PixelRegion> MergeOverlappingRegions(
        List<ImageBufferHelper.PixelRegion> regions,
        int fullWidth,
        int fullHeight)
    {
        var merged = new List<ImageBufferHelper.PixelRegion>(regions.Count);
        foreach (ImageBufferHelper.PixelRegion candidate in regions)
        {
            bool absorbed = false;
            for (int i = 0; i < merged.Count; i++)
            {
                ImageBufferHelper.PixelRegion cur = merged[i];
                int iLeft = Math.Max(cur.X, candidate.X);
                int iTop = Math.Max(cur.Y, candidate.Y);
                int iRight = Math.Min(cur.X + cur.Width, candidate.X + candidate.Width);
                int iBottom = Math.Min(cur.Y + cur.Height, candidate.Y + candidate.Height);

                if (iRight > iLeft && iBottom > iTop)
                {
                    int uLeft = Math.Max(0, Math.Min(cur.X, candidate.X));
                    int uTop = Math.Max(0, Math.Min(cur.Y, candidate.Y));
                    int uRight = Math.Min(fullWidth, Math.Max(cur.X + cur.Width, candidate.X + candidate.Width));
                    int uBottom = Math.Min(fullHeight, Math.Max(cur.Y + cur.Height, candidate.Y + candidate.Height));
                    merged[i] = new ImageBufferHelper.PixelRegion(uLeft, uTop, uRight - uLeft, uBottom - uTop);
                    absorbed = true;
                    break;
                }
            }

            if (!absorbed)
            {
                merged.Add(candidate);
            }
        }

        return merged;
    }

    private static bool MergeUpscaledWordsIntoPool(
        List<InternalWord> wordPool,
        List<InternalWord> upscaledWords,
        ImageBufferHelper.PixelRegion roi)
    {
        var existingInsideRoi = new List<InternalWord>();
        foreach (InternalWord existing in wordPool)
        {
            if (BoxesOverlap(existing.Box, new RectBox(roi.X, roi.Y, roi.X + roi.Width, roi.Y + roi.Height)))
            {
                existingInsideRoi.Add(existing);
            }
        }

        int existingChars = existingInsideRoi.Sum(w => CountNonWhitespace(w.Text));
        int upscaledChars = upscaledWords.Sum(w => CountNonWhitespace(w.Text));

        // 小尺寸行（< SmallLineHeightThresholdPx）在 1x 下常把左右结构汉字拆成多个偏旁字符导致字数虚高，
        // 只要 2x 放大重识产出非空且覆盖充分（>= 原字符数 65%），即以高分辨率 2x 结果替换该区域内的 1x 词框。
        if (existingInsideRoi.Count == 0 ||
            (upscaledChars > 0 && upscaledChars * 100 >= existingChars * 65))
        {
            if (existingInsideRoi.Count > 0)
            {
                wordPool.RemoveAll(w =>
                    BoxesOverlap(w.Box, new RectBox(roi.X, roi.Y, roi.X + roi.Width, roi.Y + roi.Height)) &&
                    upscaledWords.Any(u =>
                        ComputeOverlapRatio(w.Box, u.Box) >= 0.25 ||
                        HasSameBaselineOverlap(w.Box, u.Box)));
            }

            wordPool.AddRange(upscaledWords);
            return true;
        }

        return false;
    }

    private static List<InternalWord> DeduplicateWords(List<InternalWord> words)
    {
        if (words.Count <= 1)
        {
            return new List<InternalWord>(words);
        }

        // 优先保留未触及切块边缘、经 2x 放大增强或字符更完整/框面积更大的识别结果。
        var sorted = words
            .OrderBy(w => w.TouchesCutEdge ? 1 : 0)
            .ThenByDescending(w => w.WasUpscaled2x ? 1 : 0)
            .ThenByDescending(w => CountNonWhitespace(w.Text))
            .ThenByDescending(w => w.Box.Area)
            .ToList();

        var kept = new List<InternalWord>(sorted.Count);
        foreach (InternalWord candidate in sorted)
        {
            bool handled = false;
            for (int i = 0; i < kept.Count; i++)
            {
                InternalWord existing = kept[i];
                double minOverlap = ComputeOverlapOverMinArea(candidate.Box, existing.Box);
                double iou = ComputeIoU(candidate.Box, existing.Box);

                // 1. 若某非裁剪完整词覆盖了触及瓦片裁切边缘的残片（即便残片尾部因断笔被误识），直接舍弃残片。
                if (!existing.TouchesCutEdge && candidate.TouchesCutEdge && minOverlap >= 0.50)
                {
                    handled = true;
                    break;
                }

                // 2. 若两侧均触及相邻瓦片接缝且水平重叠在同一基线上，尝试按后缀-前缀重合拼接完整词；
                //    拼接后的框可能覆盖此前保留的小残片（如边缘单字误识），因此同时清理被新合并框覆盖的已有短残片。
                if (existing.TouchesCutEdge && candidate.TouchesCutEdge &&
                    TryStitchCutWords(existing, candidate, out InternalWord? stitched))
                {
                    kept[i] = stitched!;
                    for (int j = kept.Count - 1; j >= 0; j--)
                    {
                        if (j == i) continue;
                        if (kept[j].TouchesCutEdge &&
                            ComputeOverlapOverMinArea(kept[j].Box, stitched!.Box) >= 0.50 &&
                            CountNonWhitespace(kept[j].Text) < CountNonWhitespace(stitched.Text))
                        {
                            kept.RemoveAt(j);
                            if (j < i) i--;
                        }
                    }

                    handled = true;
                    break;
                }

                // 3. 标准重叠去重
                if (iou >= 0.45 || minOverlap >= 0.60)
                {
                    if (AreDuplicateOrTruncatedTexts(candidate.Text, existing.Text) || iou >= 0.50)
                    {
                        handled = true;
                        break;
                    }
                }
            }

            if (!handled)
            {
                kept.Add(candidate);
            }
        }

        // 第二遍清理：若拼接后的宽词完整覆盖了早先先入列的边缘单字误识残片，予以清除。
        for (int i = kept.Count - 1; i >= 0; i--)
        {
            InternalWord frag = kept[i];
            if (!frag.TouchesCutEdge) continue;

            for (int j = 0; j < kept.Count; j++)
            {
                if (i == j) continue;
                InternalWord full = kept[j];
                if (ComputeOverlapOverMinArea(frag.Box, full.Box) >= 0.65 &&
                    CountNonWhitespace(full.Text) > CountNonWhitespace(frag.Text) * 2)
                {
                    kept.RemoveAt(i);
                    break;
                }
            }
        }

        return kept;
    }

    private static bool TryStitchCutWords(
        InternalWord a,
        InternalWord b,
        out InternalWord? stitched)
    {
        stitched = null;
        int overlapY = Math.Min(a.Box.Bottom, b.Box.Bottom) - Math.Max(a.Box.Top, b.Box.Top);
        int minH = Math.Max(1, Math.Min(a.Box.Height, b.Box.Height));
        if ((double)overlapY / minH < 0.5)
        {
            return false;
        }

        int overlapX = Math.Min(a.Box.Right, b.Box.Right) - Math.Max(a.Box.Left, b.Box.Left);
        if (overlapX <= 0)
        {
            return false;
        }

        InternalWord left = a.Box.Left <= b.Box.Left ? a : b;
        InternalWord right = ReferenceEquals(left, a) ? b : a;
        if (!left.TouchesRightCutEdge || !right.TouchesLeftCutEdge)
        {
            return false;
        }

        string lt = left.Text;
        string rt = right.Text;

        // 切缝边缘末尾/开头最多 1~2 个字符可能因半边笔画被截断而产生单字符误识（如 "Merge" 截断后左块末尾识为 "Merc"）。
        // 优先零截断，其次按最小边界裁剪量 + 最长重合前缀匹配进行精确接缝拼接。
        for (int trimTotal = 0; trimTotal <= 3; trimTotal++)
        {
            for (int trimLeft = 0; trimLeft <= Math.Min(2, trimTotal); trimLeft++)
            {
                int trimRight = trimTotal - trimLeft;
                if (trimRight > 1)
                {
                    continue;
                }

                if (lt.Length - trimLeft < 2 || rt.Length - trimRight < 2)
                {
                    continue;
                }

                ReadOnlySpan<char> leftTrimmed = lt.AsSpan(0, lt.Length - trimLeft);
                ReadOnlySpan<char> rightTrimmed = rt.AsSpan(trimRight);
                int minOverlapRequired = trimTotal == 0 ? 2 : 3;
                int maxOverlapChars = Math.Min(leftTrimmed.Length, rightTrimmed.Length);

                for (int len = maxOverlapChars; len >= minOverlapRequired; len--)
                {
                    if (leftTrimmed.Slice(leftTrimmed.Length - len).Equals(
                            rightTrimmed.Slice(0, len),
                            StringComparison.OrdinalIgnoreCase))
                    {
                        string mergedText = string.Concat(leftTrimmed, rightTrimmed.Slice(len));
                        var mergedBox = new RectBox(
                            Math.Min(left.Box.Left, right.Box.Left),
                            Math.Min(left.Box.Top, right.Box.Top),
                            Math.Max(left.Box.Right, right.Box.Right),
                            Math.Max(left.Box.Bottom, right.Box.Bottom));
                        stitched = new InternalWord(
                            mergedText,
                            mergedBox,
                            WasUpscaled2x: left.WasUpscaled2x || right.WasUpscaled2x,
                            TouchesCutEdge: left.TouchesLeftCutEdge || right.TouchesRightCutEdge,
                            TouchesLeftCutEdge: left.TouchesLeftCutEdge,
                            TouchesRightCutEdge: right.TouchesRightCutEdge);
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static List<OcrLineHit> ReconstructLines(List<InternalWord> words)
    {
        if (words.Count == 0)
        {
            return [];
        }

        var ordered = words
            .OrderBy(w => w.Box.Top)
            .ThenBy(w => w.Box.Left)
            .ToList();

        var lineGroups = new List<List<InternalWord>>();
        var groupVerticalSpan = new List<(int Top, int Bottom)>();

        foreach (InternalWord word in ordered)
        {
            int bestGroupIdx = -1;
            double bestYOverlap = 0.0;

            for (int i = 0; i < lineGroups.Count; i++)
            {
                (int gTop, int gBottom) = groupVerticalSpan[i];
                int overlapY = Math.Min(word.Box.Bottom, gBottom) - Math.Max(word.Box.Top, gTop);
                int minH = Math.Max(1, Math.Min(word.Box.Height, gBottom - gTop));
                double ratio = (double)overlapY / minH;
                if (ratio >= 0.45 && ratio > bestYOverlap)
                {
                    bestYOverlap = ratio;
                    bestGroupIdx = i;
                }
            }

            if (bestGroupIdx >= 0)
            {
                lineGroups[bestGroupIdx].Add(word);
                (int curTop, int curBottom) = groupVerticalSpan[bestGroupIdx];
                groupVerticalSpan[bestGroupIdx] = (Math.Min(curTop, word.Box.Top), Math.Max(curBottom, word.Box.Bottom));
            }
            else
            {
                lineGroups.Add([word]);
                groupVerticalSpan.Add((word.Box.Top, word.Box.Bottom));
            }
        }

        var lines = new List<OcrLineHit>(lineGroups.Count);
        foreach (List<InternalWord> group in lineGroups)
        {
            group.Sort((a, b) => a.Box.Left.CompareTo(b.Box.Left));

            int left = int.MaxValue;
            int top = int.MaxValue;
            int right = int.MinValue;
            int bottom = int.MinValue;
            bool anyUpscaled = false;

            var wordHits = new List<OcrWordHit>(group.Count);
            foreach (InternalWord w in group)
            {
                wordHits.Add(new OcrWordHit(w.Text, w.Box.TopLeft, w.Box.BottomRight, w.WasUpscaled2x));
                left = Math.Min(left, w.Box.Left);
                top = Math.Min(top, w.Box.Top);
                right = Math.Max(right, w.Box.Right);
                bottom = Math.Max(bottom, w.Box.Bottom);
                anyUpscaled |= w.WasUpscaled2x;
            }

            string rawText = string.Join(' ', group.Select(w => w.Text));
            string normalized = CjkWhitespaceNormalizer.NormalizeSingleLine(rawText);
            if (!string.IsNullOrEmpty(normalized) && right > left && bottom > top)
            {
                lines.Add(new OcrLineHit(
                    Text: normalized,
                    RawText: rawText,
                    TopLeft: new FramePx(left, top),
                    BottomRight: new FramePx(right, bottom),
                    Words: wordHits,
                    WasUpscaled2x: anyUpscaled));
            }
        }

        lines.Sort((a, b) =>
        {
            int yCmp = a.TopLeft.Y.CompareTo(b.TopLeft.Y);
            return yCmp != 0 ? yCmp : a.TopLeft.X.CompareTo(b.TopLeft.X);
        });

        return lines;
    }

    private static bool BoxesOverlap(RectBox a, RectBox b) =>
        Math.Min(a.Right, b.Right) > Math.Max(a.Left, b.Left) &&
        Math.Min(a.Bottom, b.Bottom) > Math.Max(a.Top, b.Top);

    private static bool HasSameBaselineOverlap(RectBox a, RectBox b)
    {
        int overlapY = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        int minH = Math.Max(1, Math.Min(a.Height, b.Height));
        return (double)overlapY / minH >= 0.5;
    }

    private static double ComputeOverlapRatio(RectBox a, RectBox b) =>
        ComputeOverlapOverMinArea(a, b);

    private static double ComputeOverlapOverMinArea(RectBox a, RectBox b)
    {
        int iw = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
        int ih = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        if (iw <= 0 || ih <= 0)
        {
            return 0.0;
        }

        long interArea = (long)iw * ih;
        long minArea = Math.Max(1L, Math.Min(a.Area, b.Area));
        return (double)interArea / minArea;
    }

    private static double ComputeIoU(RectBox a, RectBox b)
    {
        int iw = Math.Min(a.Right, b.Right) - Math.Max(a.Left, b.Left);
        int ih = Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Top, b.Top);
        if (iw <= 0 || ih <= 0)
        {
            return 0.0;
        }

        long interArea = (long)iw * ih;
        long unionArea = a.Area + b.Area - interArea;
        return unionArea > 0 ? (double)interArea / unionArea : 0.0;
    }

    private static bool AreDuplicateOrTruncatedTexts(string a, string b)
    {
        string na = CjkWhitespaceNormalizer.NormalizeSingleLine(a);
        string nb = CjkWhitespaceNormalizer.NormalizeSingleLine(b);
        if (string.Equals(na, nb, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return na.Contains(nb, StringComparison.OrdinalIgnoreCase) ||
               nb.Contains(na, StringComparison.OrdinalIgnoreCase);
    }

    private static int CountNonWhitespace(string text)
    {
        int count = 0;
        foreach (char c in text)
        {
            if (!char.IsWhiteSpace(c))
            {
                count++;
            }
        }

        return count;
    }

    private readonly record struct RectBox(int Left, int Top, int Right, int Bottom)
    {
        public int Width => Right - Left;
        public int Height => Bottom - Top;
        public long Area => Math.Max(0L, Width) * Math.Max(0L, Height);
        public bool IsEmpty => Width <= 0 || Height <= 0;
        public FramePx TopLeft => new(Left, Top);
        public FramePx BottomRight => new(Right, Bottom);
    }

    private sealed record InternalWord(
        string Text,
        RectBox Box,
        bool WasUpscaled2x,
        bool TouchesCutEdge,
        bool TouchesLeftCutEdge = false,
        bool TouchesRightCutEdge = false);
}
