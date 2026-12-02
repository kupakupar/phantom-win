using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace PhantomWin.Ocr;

public sealed partial class WindowsMediaOcrEngine
{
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
        var candidateRegions = new List<(ImageBufferHelper.PixelRegion Region, bool FromInitialLine)>();

        if (forceUpscale)
        {
            candidateRegions.Add((new ImageBufferHelper.PixelRegion(0, 0, fullWidth, fullHeight), false));
        }
        else
        {
            // 1. 对 1x 已识别但高度偏小的行做 2x 局部重识以提升准确率与字符完整性；
            //    对同行跨大段空白（> 64px）的双列/多控件宽行按词聚类拆分为紧致 ROI，避免 2x 超限退化或拖宽合图。
            foreach (OcrLineHit line in initialLines)
            {
                if (line.Height > 0 && line.Height < _options.SmallLineHeightThresholdPx)
                {
                    AddCompactSmallLineRegions(candidateRegions, line, fullWidth, fullHeight);
                }
            }

            // 2. 扫描未覆盖的高对比度小字条带（捕捉 1x 因字号过小而整行漏识的文本）
            List<ImageBufferHelper.PixelRegion> missedBands = ImageBufferHelper.FindMissedTextBands(
                bgraPixels,
                fullWidth,
                fullHeight,
                initialLines,
                _options.SmallLineHeightThresholdPx);
            foreach (ImageBufferHelper.PixelRegion band in missedBands)
            {
                candidateRegions.Add((band, false));
            }
        }

        if (candidateRegions.Count == 0)
        {
            return (false, 0);
        }

        List<(ImageBufferHelper.PixelRegion Region, bool FromInitialLine)> mergedRegions =
            MergeOverlappingRegionsWithSource(candidateRegions, fullWidth, fullHeight);
        int appliedCount = 0;

        if (!forceUpscale && mergedRegions.Count >= 2)
        {
            const int atlasPadX = 16;
            const int atlasPadY = 16;

            var lightBucket = new List<(ImageBufferHelper.PixelRegion Region, ImageBufferHelper.BgraColor Bg, bool FromInitialLine)>();
            var darkBucket = new List<(ImageBufferHelper.PixelRegion Region, ImageBufferHelper.BgraColor Bg, bool FromInitialLine)>();
            var individualRegions = new List<ImageBufferHelper.PixelRegion>();

            foreach ((ImageBufferHelper.PixelRegion roi, bool fromInitial) in mergedRegions)
            {
                int paddedW = (roi.Width * 2) + (atlasPadX * 2);
                int paddedH = (roi.Height * 2) + (atlasPadY * 2);
                if (paddedW <= maxDim && paddedH <= maxDim)
                {
                    ImageBufferHelper.BgraColor bg = ImageBufferHelper.SampleBorderColor(bgraPixels, fullWidth, fullHeight, roi);
                    if (bg.Luminance >= 128)
                    {
                        lightBucket.Add((roi, bg, fromInitial));
                    }
                    else
                    {
                        darkBucket.Add((roi, bg, fromInitial));
                    }
                }
                else
                {
                    individualRegions.Add(roi);
                }
            }

            // 按浅色/深色背景极性分桶打包合图：既避免明暗混排干扰 WinRT 二值化阈值，又把多 ROI 串行 OCR 压缩为 1~2 次调用。
            appliedCount += await ProcessAtlasBucketAsync(
                engine, bgraPixels, fullWidth, fullHeight, lightBucket, wordPool, maxDim, atlasPadX, atlasPadY, ct).ConfigureAwait(false);
            appliedCount += await ProcessAtlasBucketAsync(
                engine, bgraPixels, fullWidth, fullHeight, darkBucket, wordPool, maxDim, atlasPadX, atlasPadY, ct).ConfigureAwait(false);

            foreach (ImageBufferHelper.PixelRegion roi in individualRegions)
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
        }
        else
        {
            foreach ((ImageBufferHelper.PixelRegion roi, _) in mergedRegions)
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
        }

        if (appliedCount > 0)
        {
            List<InternalWord> deduped = DeduplicateWords(wordPool);
            wordPool.Clear();
            wordPool.AddRange(deduped);
        }

        return (appliedCount > 0, appliedCount);
    }

    private static async Task<int> ProcessAtlasBucketAsync(
        OcrEngine engine,
        byte[] bgraPixels,
        int fullWidth,
        int fullHeight,
        List<(ImageBufferHelper.PixelRegion Region, ImageBufferHelper.BgraColor Bg, bool FromInitialLine)> bucket,
        List<InternalWord> wordPool,
        int maxDim,
        int atlasPadX,
        int atlasPadY,
        CancellationToken ct)
    {
        if (bucket.Count == 0)
        {
            return 0;
        }

        int applied = 0;
        if (bucket.Count == 1)
        {
            ct.ThrowIfCancellationRequested();
            ImageBufferHelper.PixelRegion roi = bucket[0].Region;
            List<InternalWord> words = await RecognizeSingle2xChunkAsync(engine, bgraPixels, fullWidth, fullHeight, roi, ct).ConfigureAwait(false);
            if (words.Count > 0 && MergeUpscaledWordsIntoPool(wordPool, words, roi))
            {
                applied++;
            }

            return applied;
        }

        int idx = 0;
        while (idx < bucket.Count)
        {
            ct.ThrowIfCancellationRequested();
            var slots = new List<ImageBufferHelper.AtlasSlot>(bucket.Count - idx);
            int curY = 0;
            int atlasWidth = 0;

            while (idx < bucket.Count)
            {
                var item = bucket[idx];
                int destW = item.Region.Width * 2;
                int destH = item.Region.Height * 2;
                int bandH = destH + (atlasPadY * 2);
                int neededW = destW + (atlasPadX * 2);

                if (slots.Count > 0 && curY + bandH > maxDim)
                {
                    break;
                }

                slots.Add(new ImageBufferHelper.AtlasSlot(
                    SourceRegion: item.Region,
                    DestX: atlasPadX,
                    DestY: curY + atlasPadY,
                    DestWidth: destW,
                    DestHeight: destH,
                    BandTop: curY,
                    BandBottom: curY + bandH,
                    BackgroundColor: item.Bg,
                    FromInitialSmallLine: item.FromInitialLine));

                curY += bandH;
                if (neededW > atlasWidth)
                {
                    atlasWidth = neededW;
                }

                idx++;
            }

            if (slots.Count == 1)
            {
                ImageBufferHelper.PixelRegion soloRoi = slots[0].SourceRegion;
                List<InternalWord> soloWords = await RecognizeSingle2xChunkAsync(engine, bgraPixels, fullWidth, fullHeight, soloRoi, ct).ConfigureAwait(false);
                if (soloWords.Count > 0 && MergeUpscaledWordsIntoPool(wordPool, soloWords, soloRoi))
                {
                    applied++;
                }

                continue;
            }

            List<InternalWord>[] perSlotWords = await RecognizeUpscaled2xAtlasAsync(
                engine,
                bgraPixels,
                fullWidth,
                fullHeight,
                slots,
                atlasWidth,
                curY,
                ct).ConfigureAwait(false);

            for (int s = 0; s < slots.Count; s++)
            {
                ImageBufferHelper.AtlasSlot slot = slots[s];
                List<InternalWord> words = perSlotWords[s];

                // 保守兜底：若原本 1x 已识别出的小字行在合图中意外返回空，单独重识一次确保零召回率退化。
                if (words.Count == 0 && slot.FromInitialSmallLine)
                {
                    words = await RecognizeSingle2xChunkAsync(
                        engine,
                        bgraPixels,
                        fullWidth,
                        fullHeight,
                        slot.SourceRegion,
                        ct).ConfigureAwait(false);
                }

                if (words.Count > 0 && MergeUpscaledWordsIntoPool(wordPool, words, slot.SourceRegion))
                {
                    applied++;
                }
            }
        }

        return applied;
    }

    private static async Task<List<InternalWord>[]> RecognizeUpscaled2xAtlasAsync(
        OcrEngine engine,
        byte[] bgraPixels,
        int fullWidth,
        int fullHeight,
        IReadOnlyList<ImageBufferHelper.AtlasSlot> slots,
        int atlasWidth,
        int atlasHeight,
        CancellationToken ct)
    {
        OcrResult ocrResult;
        using (SoftwareBitmap atlasBitmap = ImageBufferHelper.CreateUpscaled2xAtlasSoftwareBitmap(
                   bgraPixels,
                   fullWidth,
                   fullHeight,
                   slots,
                   atlasWidth,
                   atlasHeight,
                   BitmapAlphaMode.Ignore))
        {
            ocrResult = await RecognizeBitmapAsync(engine, atlasBitmap, ct).ConfigureAwait(false);
        }

        var perSlotWords = new List<InternalWord>[slots.Count];
        for (int i = 0; i < slots.Count; i++)
        {
            perSlotWords[i] = new List<InternalWord>(8);
        }

        foreach (OcrLine ocrLine in ocrResult.Lines)
        {
            foreach (OcrWord word in ocrLine.Words)
            {
                if (string.IsNullOrWhiteSpace(word.Text))
                {
                    continue;
                }

                Windows.Foundation.Rect r = word.BoundingRect;
                double midY = r.Y + (r.Height * 0.5);
                int slotIdx = FindAtlasSlotByY(slots, midY);
                if (slotIdx < 0)
                {
                    continue;
                }

                ImageBufferHelper.AtlasSlot slot = slots[slotIdx];
                double localLeft = Math.Max(0.0, r.X - slot.DestX);
                double localTop = Math.Max(0.0, r.Y - slot.DestY);
                double localRight = Math.Min(slot.DestWidth, (r.X + r.Width) - slot.DestX);
                double localBottom = Math.Min(slot.DestHeight, (r.Y + r.Height) - slot.DestY);
                if (localRight <= localLeft || localBottom <= localTop)
                {
                    continue;
                }

                var localRect = new Windows.Foundation.Rect(
                    localLeft,
                    localTop,
                    localRight - localLeft,
                    localBottom - localTop);

                ImageBufferHelper.PixelRegion roi = slot.SourceRegion;
                RectBox box = ProjectWordBox(
                    localRect,
                    scaleFactor: 2.0,
                    offsetX: roi.X,
                    offsetY: roi.Y,
                    clampMaxX: roi.X + roi.Width,
                    clampMaxY: roi.Y + roi.Height);

                if (box.IsEmpty)
                {
                    continue;
                }

                bool touchesLeft = CheckTouchesLeftCutEdge(box, roi);
                bool touchesRight = CheckTouchesRightCutEdge(box, roi, fullWidth);
                bool touchesCut = touchesLeft || touchesRight || CheckTouchesVerticalCutEdge(box, roi, fullHeight);
                perSlotWords[slotIdx].Add(new InternalWord(word.Text, box, WasUpscaled2x: true, touchesCut, touchesLeft, touchesRight));
            }
        }

        return perSlotWords;
    }

    private static int FindAtlasSlotByY(IReadOnlyList<ImageBufferHelper.AtlasSlot> slots, double y)
    {
        int lo = 0;
        int hi = slots.Count - 1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            ImageBufferHelper.AtlasSlot slot = slots[mid];
            if (y < slot.BandTop)
            {
                hi = mid - 1;
            }
            else if (y >= slot.BandBottom)
            {
                lo = mid + 1;
            }
            else
            {
                return mid;
            }
        }

        return -1;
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

    private static void AddCompactSmallLineRegions(
        List<(ImageBufferHelper.PixelRegion Region, bool FromInitialLine)> target,
        OcrLineHit line,
        int fullWidth,
        int fullHeight)
    {
        const int padX = 16;
        const int maxWordGapPx = 64;

        if (line.Words is null || line.Words.Count <= 1)
        {
            int padY = Math.Max(8, line.Height / 2);
            int left = Math.Max(0, line.TopLeft.X - padX);
            int top = Math.Max(0, line.TopLeft.Y - padY);
            int right = Math.Min(fullWidth, line.BottomRight.X + padX);
            int bottom = Math.Min(fullHeight, line.BottomRight.Y + padY);
            if (right > left && bottom > top)
            {
                target.Add((new ImageBufferHelper.PixelRegion(left, top, right - left, bottom - top), true));
            }

            return;
        }

        // Words 已按行内从左到右排列；防御性确保有序后再按 > 64px 空白拆分
        var sortedWords = new List<OcrWordHit>(line.Words.Count);
        foreach (OcrWordHit w in line.Words)
        {
            if (w.Width > 0 && w.Height > 0)
            {
                sortedWords.Add(w);
            }
        }

        if (sortedWords.Count == 0)
        {
            return;
        }

        sortedWords.Sort(static (a, b) => a.TopLeft.X.CompareTo(b.TopLeft.X));

        int cLeft = sortedWords[0].TopLeft.X;
        int cTop = sortedWords[0].TopLeft.Y;
        int cRight = sortedWords[0].BottomRight.X;
        int cBottom = sortedWords[0].BottomRight.Y;

        for (int i = 1; i < sortedWords.Count; i++)
        {
            OcrWordHit w = sortedWords[i];
            if (w.TopLeft.X - cRight > maxWordGapPx)
            {
                EmitPaddedSmallCluster(target, cLeft, cTop, cRight, cBottom, padX, fullWidth, fullHeight);
                cLeft = w.TopLeft.X;
                cTop = w.TopLeft.Y;
                cRight = w.BottomRight.X;
                cBottom = w.BottomRight.Y;
            }
            else
            {
                if (w.TopLeft.Y < cTop) cTop = w.TopLeft.Y;
                if (w.BottomRight.X > cRight) cRight = w.BottomRight.X;
                if (w.BottomRight.Y > cBottom) cBottom = w.BottomRight.Y;
            }
        }

        EmitPaddedSmallCluster(target, cLeft, cTop, cRight, cBottom, padX, fullWidth, fullHeight);
    }

    private static void EmitPaddedSmallCluster(
        List<(ImageBufferHelper.PixelRegion Region, bool FromInitialLine)> target,
        int cLeft,
        int cTop,
        int cRight,
        int cBottom,
        int padX,
        int fullWidth,
        int fullHeight)
    {
        int height = Math.Max(1, cBottom - cTop);
        int padY = Math.Max(8, height / 2);
        int left = Math.Max(0, cLeft - padX);
        int top = Math.Max(0, cTop - padY);
        int right = Math.Min(fullWidth, cRight + padX);
        int bottom = Math.Min(fullHeight, cBottom + padY);
        if (right > left && bottom > top)
        {
            target.Add((new ImageBufferHelper.PixelRegion(left, top, right - left, bottom - top), true));
        }
    }

    private static List<(ImageBufferHelper.PixelRegion Region, bool FromInitialLine)> MergeOverlappingRegionsWithSource(
        List<(ImageBufferHelper.PixelRegion Region, bool FromInitialLine)> regions,
        int fullWidth,
        int fullHeight)
    {
        var merged = new List<(ImageBufferHelper.PixelRegion Region, bool FromInitialLine)>(regions.Count);
        foreach ((ImageBufferHelper.PixelRegion candidate, bool fromInitial) in regions)
        {
            bool absorbed = false;
            for (int i = 0; i < merged.Count; i++)
            {
                ImageBufferHelper.PixelRegion cur = merged[i].Region;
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
                    merged[i] = (
                        new ImageBufferHelper.PixelRegion(uLeft, uTop, uRight - uLeft, uBottom - uTop),
                        merged[i].FromInitialLine || fromInitial);
                    absorbed = true;
                    break;
                }
            }

            if (!absorbed)
            {
                merged.Add((candidate, fromInitial));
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
}
