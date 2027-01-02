using AzurAssistant.Contracts;

namespace AzurAssistant.Vision;

/// <summary>
/// OCR 局部 ROI 脏区缓存（本地抓帧与云端视频流统一规则；由调用方 <see cref="PpOcrReader"/> 串行访问）：
/// - 非空识别结果：有效区域内所有像素的 B/G/R 三通道差值均不超过 MaxChannelDelta（默认 3，允许 0 个越界像素）时复用缓存；
/// - 空识别结果（0 块）：要求有效区域内所有像素逐字节完全一致（delta == 0）才复用缓存，
///   既避免静止空白区域反复冷推理，又确保画面发生任意微变时立即重新推理；
/// - 缓存键包含帧宽高，支持 1920×1080 主帧与合成裁剪小帧共存，不互相清空。
/// </summary>
internal sealed class OcrDirtyRegionCache(int capacity = 64, int maxChannelDelta = 3, int maxTotalBytes = 16 * 1024 * 1024)
{
    private const int LocalContrastRadius = 2;

    private readonly record struct CacheKey(int FrameWidth, int FrameHeight, PixelRegion EffectiveRoi, PixelRegion Roi, int Scale, OcrPreprocessing Preprocessing);

    private sealed class CacheEntry(CacheKey key, byte[] bgrSnapshot, IReadOnlyList<TextRegion> result)
    {
        public CacheKey Key { get; } = key;
        public byte[] BgrSnapshot { get; set; } = bgrSnapshot;
        public IReadOnlyList<TextRegion> Result { get; set; } = result;
    }

    private readonly List<CacheEntry> _entries = new(Math.Max(0, capacity));
    private long _totalBytes;

    public long Hits { get; private set; }
    public long Misses { get; private set; }

    public static PixelRegion EffectiveRegion(FrameSnapshot frame, PixelRegion roi, OcrPreprocessing preprocessing)
    {
        if (preprocessing != OcrPreprocessing.LocalContrast) return roi;
        var x0 = Math.Max(0, roi.X - LocalContrastRadius);
        var y0 = Math.Max(0, roi.Y - LocalContrastRadius);
        var x1 = Math.Min(frame.Width, roi.X + roi.Width + LocalContrastRadius);
        var y1 = Math.Min(frame.Height, roi.Y + roi.Height + LocalContrastRadius);
        return new(x0, y0, x1 - x0, y1 - y0);
    }

    public bool TryGet(FrameSnapshot frame, PixelRegion roi, int scale, OcrPreprocessing preprocessing,
        out IReadOnlyList<TextRegion> result)
    {
        result = Array.Empty<TextRegion>();
        if (capacity <= 0 || maxTotalBytes <= 0 || !HasValidPixels(frame, roi))
        {
            Misses++;
            return false;
        }

        var effective = EffectiveRegion(frame, roi, preprocessing);
        var key = new CacheKey(frame.Width, frame.Height, effective, roi, scale, preprocessing);
        for (var i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            if (entry.Key != key) continue;
            var allowedDelta = entry.Result.Count == 0 ? 0 : maxChannelDelta;
            if (!IsClean(frame, effective, entry.BgrSnapshot, allowedDelta))
            {
                Misses++;
                return false;
            }
            if (i > 0)
            {
                _entries.RemoveAt(i);
                _entries.Insert(0, entry);
            }
            Hits++;
            result = entry.Result;
            return true;
        }

        Misses++;
        return false;
    }

    public void Store(FrameSnapshot frame, PixelRegion roi, int scale, OcrPreprocessing preprocessing,
        IReadOnlyList<TextRegion> result)
    {
        if (capacity <= 0 || maxTotalBytes <= 0 || !HasValidPixels(frame, roi)) return;

        var effective = EffectiveRegion(frame, roi, preprocessing);
        if (!HasValidPixels(frame, effective)) return;
        var byteCountLong = (long)effective.Width * effective.Height * 3;
        if (byteCountLong <= 0 || byteCountLong > maxTotalBytes || byteCountLong > int.MaxValue) return;
        var byteCount = (int)byteCountLong;

        var key = new CacheKey(frame.Width, frame.Height, effective, roi, scale, preprocessing);
        for (var i = 0; i < _entries.Count; i++)
        {
            var existing = _entries[i];
            if (existing.Key != key) continue;
            CopyBgr(frame, effective, existing.BgrSnapshot);
            existing.Result = result;
            if (i > 0)
            {
                _entries.RemoveAt(i);
                _entries.Insert(0, existing);
            }
            return;
        }

        while (_entries.Count >= capacity || _totalBytes > maxTotalBytes - byteCount)
        {
            if (_entries.Count == 0) break;
            var lastIndex = _entries.Count - 1;
            _totalBytes -= _entries[lastIndex].BgrSnapshot.Length;
            _entries.RemoveAt(lastIndex);
        }

        var snapshot = GC.AllocateUninitializedArray<byte>(byteCount);
        CopyBgr(frame, effective, snapshot);
        _entries.Insert(0, new CacheEntry(key, snapshot, result));
        _totalBytes += byteCount;
    }

    public void Clear()
    {
        _entries.Clear();
        _totalBytes = 0;
    }

    private static bool HasValidPixels(FrameSnapshot frame, PixelRegion region)
        => frame.Width > 0 && frame.Height > 0 && frame.Stride >= frame.Width * 4
            && region.X >= 0 && region.Y >= 0 && region.Width > 0 && region.Height > 0
            && (long)region.X + region.Width <= frame.Width
            && (long)region.Y + region.Height <= frame.Height
            && frame.Pixels.Length >= (long)frame.Stride * frame.Height;

    private static bool IsClean(FrameSnapshot frame, PixelRegion region, byte[] cachedBgr, int allowedDelta)
    {
        if (!HasValidPixels(frame, region)) return false;
        var expectedBytes = (long)region.Width * region.Height * 3;
        if (cachedBgr.Length != expectedBytes) return false;

        var pixels = frame.Pixels.Span;
        var dst = 0;
        var endY = region.Y + region.Height;
        var endX = region.X + region.Width;
        var stride = frame.Stride;

        for (var y = region.Y; y < endY; y++)
        {
            var rowOffset = y * stride;
            for (var x = region.X; x < endX; x++)
            {
                var src = rowOffset + x * 4;
                if (Math.Abs(pixels[src] - cachedBgr[dst]) > allowedDelta
                    || Math.Abs(pixels[src + 1] - cachedBgr[dst + 1]) > allowedDelta
                    || Math.Abs(pixels[src + 2] - cachedBgr[dst + 2]) > allowedDelta)
                    return false;
                dst += 3;
            }
        }

        return true;
    }

    private static void CopyBgr(FrameSnapshot frame, PixelRegion region, byte[] destination)
    {
        var pixels = frame.Pixels.Span;
        var dst = 0;
        var endY = region.Y + region.Height;
        var endX = region.X + region.Width;
        var stride = frame.Stride;

        for (var y = region.Y; y < endY; y++)
        {
            var rowOffset = y * stride;
            for (var x = region.X; x < endX; x++)
            {
                var src = rowOffset + x * 4;
                destination[dst] = pixels[src];
                destination[dst + 1] = pixels[src + 1];
                destination[dst + 2] = pixels[src + 2];
                dst += 3;
            }
        }
    }
}
