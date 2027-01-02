using AzurAssistant.Contracts;

namespace AzurAssistant.Vision;

/// <summary>
/// 统一的局部画面稳定性与抗粒子视觉静止判定工具。
/// 用于动作前复核目标区域未变化，以及动作后确认过渡动画已停稳。
/// </summary>
public static class FrameStability
{
    /// <summary>
    /// 检查指定区域在两帧之间是否基本未变（默认 2×2 降采样 + RGB L1 阈值 + 变化像素占比上限）。
    /// </summary>
    public static bool IsRegionUnchanged(
        FrameSnapshot earlier,
        FrameSnapshot current,
        PixelRegion region,
        int stride = 2,
        int rgbL1Threshold = 85,
        double maxChangedRatio = 0.01)
    {
        if (stride <= 0 || rgbL1Threshold < 0 || maxChangedRatio < 0) return false;
        if (region.X < 0 || region.Y < 0 || region.Width <= 0 || region.Height <= 0) return false;
        if (earlier.Width != current.Width || earlier.Height != current.Height) return false;
        if (region.X + region.Width > earlier.Width || region.Y + region.Height > earlier.Height) return false;
        if (!HasValidPixels(earlier) || !HasValidPixels(current)) return false;

        var left = earlier.Pixels.Span;
        var right = current.Pixels.Span;
        var maxChanges = (int)Math.Floor((double)region.Width * region.Height * maxChangedRatio / (stride * stride) + 1e-9);
        var changes = 0;

        for (var y = region.Y; y < region.Y + region.Height; y += stride)
        for (var x = region.X; x < region.X + region.Width; x += stride)
        {
            var ka = y * earlier.Stride + x * 4;
            var kb = y * current.Stride + x * 4;
            var delta = Math.Abs(left[ka] - right[kb])
                + Math.Abs(left[ka + 1] - right[kb + 1])
                + Math.Abs(left[ka + 2] - right[kb + 2]);
            if (delta > rgbL1Threshold && ++changes > maxChanges) return false;
        }

        return true;
    }

    /// <summary>
    /// 检查点击锚点附近区域在两帧之间是否仍为同一块内容（供 OCR/异步读图后、点击前复核）。
    /// </summary>
    public static bool IsAnchorUnchanged(
        FrameSnapshot earlier,
        FrameSnapshot current,
        ClientPoint point,
        int halfWidth = 72,
        int halfHeight = 24,
        int stride = 3,
        int channelThreshold = 40,
        double maxChangedRatio = 0.10)
    {
        if (stride <= 0 || halfWidth <= 0 || halfHeight <= 0 || channelThreshold < 0 || maxChangedRatio < 0) return false;
        if (!IsOrderedSameViewport(earlier, current)) return false;
        if (point.X < 0 || point.Y < 0 || point.X >= current.Width || point.Y >= current.Height) return false;

        var before = earlier.Pixels.Span;
        var after = current.Pixels.Span;
        var startY = Math.Max(0, point.Y - halfHeight);
        var endY = Math.Min(current.Height, point.Y + halfHeight);
        var startX = Math.Max(0, point.X - halfWidth);
        var endX = Math.Min(current.Width, point.X + halfWidth);

        int count = 0, changed = 0;
        for (var y = startY; y < endY; y += stride)
        for (var x = startX; x < endX; x += stride)
        {
            var ka = y * earlier.Stride + x * 4;
            var kb = y * current.Stride + x * 4;
            count++;
            if (Math.Abs(before[ka] - after[kb]) > channelThreshold
                || Math.Abs(before[ka + 1] - after[kb + 1]) > channelThreshold
                || Math.Abs(before[ka + 2] - after[kb + 2]) > channelThreshold)
                changed++;
        }

        return count > 0 && changed <= count * maxChangedRatio + 1e-9;
    }

    /// <summary>
    /// 抗粒子分块静止检测：将局部 ROI 切分为 gridSize×gridSize 网格，
    /// 只要大多数网格内变化像素占比低于阈值即判定视觉静止（屏蔽零星粒子/角标扫光，同时拦住整体淡入/滑动/滚动）。
    /// </summary>
    public static bool IsQuiescent(
        FrameSnapshot earlier,
        FrameSnapshot current,
        PixelRegion region,
        int stride = 2,
        int channelThreshold = 18,
        int gridSize = 4,
        double maxChangedBlockRatio = 0.25,
        double maxBlockChangedPixelRatio = 0.05)
    {
        if (stride <= 0 || channelThreshold < 0 || gridSize <= 0
            || maxChangedBlockRatio < 0 || maxBlockChangedPixelRatio < 0)
            return false;
        if (!IsOrderedSameViewport(earlier, current)) return false;

        var left = Math.Max(0, region.X);
        var top = Math.Max(0, region.Y);
        var right = Math.Min(current.Width, region.X + region.Width);
        var bottom = Math.Min(current.Height, region.Y + region.Height);
        var width = right - left;
        var height = bottom - top;
        if (width <= 0 || height <= 0) return false;

        var cols = Math.Clamp(gridSize, 1, Math.Max(1, width / Math.Max(1, stride * 2)));
        var rows = Math.Clamp(gridSize, 1, Math.Max(1, height / Math.Max(1, stride * 2)));
        var totalBlocks = rows * cols;
        var maxNoisyBlocks = (int)Math.Floor(totalBlocks * maxChangedBlockRatio + 1e-9);
        var noisyBlocks = 0;

        var before = earlier.Pixels.Span;
        var after = current.Pixels.Span;

        for (var r = 0; r < rows; r++)
        {
            var y0 = top + r * height / rows;
            var y1 = top + (r + 1) * height / rows;
            var sampledRows = (y1 - y0 + stride - 1) / stride;
            if (sampledRows <= 0) continue;

            for (var c = 0; c < cols; c++)
            {
                var x0 = left + c * width / cols;
                var x1 = left + (c + 1) * width / cols;
                var sampledCols = (x1 - x0 + stride - 1) / stride;
                var sampled = sampledRows * sampledCols;
                if (sampled <= 0) continue;

                var maxBlockChanged = (int)Math.Floor(sampled * maxBlockChangedPixelRatio + 1e-9);
                var changed = 0;
                var blockNoisy = false;

                for (var y = y0; y < y1 && !blockNoisy; y += stride)
                for (var x = x0; x < x1; x += stride)
                {
                    var ka = y * earlier.Stride + x * 4;
                    var kb = y * current.Stride + x * 4;
                    if (Math.Abs(before[ka] - after[kb]) > channelThreshold
                        || Math.Abs(before[ka + 1] - after[kb + 1]) > channelThreshold
                        || Math.Abs(before[ka + 2] - after[kb + 2]) > channelThreshold)
                    {
                        if (++changed > maxBlockChanged) { blockNoisy = true; break; }
                    }
                }

                if (blockNoisy && ++noisyBlocks > maxNoisyBlocks)
                    return false;
            }
        }

        return totalBlocks > 0;
    }

    /// <summary>围绕锚点构造裁切到画面边界内的局部静止检测区域。</summary>
    public static PixelRegion AnchorRegion(ClientPoint center, int frameWidth, int frameHeight, int halfWidth = 64, int halfHeight = 28)
    {
        if (frameWidth <= 0 || frameHeight <= 0 || halfWidth <= 0 || halfHeight <= 0)
            return new(0, 0, 0, 0);
        var x0 = Math.Clamp(center.X - halfWidth, 0, frameWidth - 1);
        var y0 = Math.Clamp(center.Y - halfHeight, 0, frameHeight - 1);
        var x1 = Math.Clamp(center.X + halfWidth, x0 + 1, frameWidth);
        var y1 = Math.Clamp(center.Y + halfHeight, y0 + 1, frameHeight);
        return new(x0, y0, x1 - x0, y1 - y0);
    }

    /// <summary>
    /// 校验关键锚点坐标锁定（漂移 ≤ maxDriftPixels）且模板/OCR 置信度收敛（|Δscore| ≤ maxScoreDelta）。
    /// </summary>
    public static bool AreAnchorsConverged(
        IReadOnlyDictionary<string, ClientPoint> earlierTargets,
        IReadOnlyDictionary<string, ClientPoint> currentTargets,
        IReadOnlyDictionary<string, double>? earlierScores,
        IReadOnlyDictionary<string, double>? currentScores,
        IEnumerable<string> keys,
        int maxDriftPixels = 2,
        double maxScoreDelta = 0.015)
    {
        if (maxDriftPixels < 0 || maxScoreDelta < 0) return false;
        var checkedCount = 0;
        foreach (var key in keys)
        {
            if (!earlierTargets.TryGetValue(key, out var a) || !currentTargets.TryGetValue(key, out var b))
                return false;
            if (Math.Abs(a.X - b.X) > maxDriftPixels || Math.Abs(a.Y - b.Y) > maxDriftPixels)
                return false;
            if (earlierScores is not null && currentScores is not null
                && earlierScores.TryGetValue(key, out var sa) && currentScores.TryGetValue(key, out var sb)
                && Math.Abs(sa - sb) > maxScoreDelta)
                return false;
            checkedCount++;
        }

        return checkedCount > 0;
    }

    private static bool IsOrderedSameViewport(FrameSnapshot earlier, FrameSnapshot current) =>
        earlier.SameViewport(current)
        && current.Id >= earlier.Id
        && current.SystemTimestamp >= earlier.SystemTimestamp
        && HasValidPixels(earlier)
        && HasValidPixels(current);

    private static bool HasValidPixels(FrameSnapshot frame) =>
        frame.Width > 0 && frame.Height > 0 && frame.Stride >= frame.Width * 4
        && frame.Pixels.Length >= frame.Stride * frame.Height;
}
