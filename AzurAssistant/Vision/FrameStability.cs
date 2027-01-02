using AzurAssistant.Contracts;

namespace AzurAssistant.Vision;

/// <summary>
/// 视觉画面静止与区域稳定判定原语（标量实现，便于维护与跨模块复用）：
/// - <see cref="IsQuiescent"/>：分块网格对比，允许极少数局部动态粒子/光效块变化，但拒绝全局淡入淡出、滚动惯性与大面积切页动画；
/// - <see cref="IsRegionStable"/>：局部采样像素变化率判定，用于点击前复核按钮/卡片区域未发生突变；
/// - <see cref="AreAnchorsConverged"/>：检查目标锚点坐标是否已收敛到极小抖动范围内。
/// </summary>
internal static class FrameStability
{
    public const int DefaultBlockSize = 16;
    public const int DefaultBlockDiffThreshold = 14;
    public const double DefaultMaxDirtyBlockRatio = 0.08;

    /// <summary>
    /// 网格级静止判定：将 <paramref name="region"/> 按 <paramref name="blockSize"/>×<paramref name="blockSize"/> 分块，
    /// 计算每块内 B/G/R 三通道平均绝对差；当超过阈值的“脏块”比例不超过 <paramref name="maxDirtyBlockRatio"/> 时判为静止。
    /// </summary>
    public static bool IsQuiescent(
        FrameSnapshot earlier,
        FrameSnapshot current,
        PixelRegion region,
        int blockSize = DefaultBlockSize,
        int blockDiffThreshold = DefaultBlockDiffThreshold,
        double maxDirtyBlockRatio = DefaultMaxDirtyBlockRatio)
    {
        if (!ValidPair(earlier, current, region) || blockSize <= 0) return false;

        var before = earlier.Pixels.Span;
        var after = current.Pixels.Span;
        var stride = current.Stride;
        var endX = region.X + region.Width;
        var endY = region.Y + region.Height;
        var totalBlocks = 0;
        var dirtyBlocks = 0;

        for (var by = region.Y; by < endY; by += blockSize)
        {
            var maxY = Math.Min(by + blockSize, endY);
            for (var bx = region.X; bx < endX; bx += blockSize)
            {
                var maxX = Math.Min(bx + blockSize, endX);
                long sumDiff = 0;
                var samples = 0;

                // 块内按步长 2 采样，兼顾精度与速度。
                for (var y = by; y < maxY; y += 2)
                {
                    var row = y * stride;
                    for (var x = bx; x < maxX; x += 2)
                    {
                        var i = row + x * 4;
                        sumDiff += Math.Abs(before[i] - after[i])
                            + Math.Abs(before[i + 1] - after[i + 1])
                            + Math.Abs(before[i + 2] - after[i + 2]);
                        samples++;
                    }
                }

                if (samples == 0) continue;
                totalBlocks++;
                if (sumDiff > (long)blockDiffThreshold * 3 * samples) dirtyBlocks++;
            }
        }

        if (totalBlocks == 0) return false;
        // 至少允许 1 个局部粒子块（仅当总块数足够多时），防止小区域把单个变化误放过。
        var allowedDirty = totalBlocks >= 16
            ? Math.Max(1, (int)Math.Floor(totalBlocks * maxDirtyBlockRatio))
            : (int)Math.Floor(totalBlocks * maxDirtyBlockRatio);
        return dirtyBlocks <= allowedDirty;
    }

    /// <summary>
    /// 局部区域采样稳定性检查（用于替代散落的逐像素采样复核，如 HomeActionCheck / MillSession）。
    /// </summary>
    public static bool IsRegionStable(
        FrameSnapshot earlier,
        FrameSnapshot current,
        PixelRegion region,
        int step,
        int channelDeltaLimit,
        int sumDeltaLimit,
        double maxChangedRatio)
    {
        if (!ValidPair(earlier, current, region) || step <= 0) return false;

        var before = earlier.Pixels.Span;
        var after = current.Pixels.Span;
        var stride = current.Stride;
        var endX = region.X + region.Width;
        var endY = region.Y + region.Height;
        var count = 0;
        var changed = 0;

        for (var y = region.Y; y < endY; y += step)
        {
            var row = y * stride;
            for (var x = region.X; x < endX; x += step)
            {
                var i = row + x * 4;
                var db = Math.Abs(before[i] - after[i]);
                var dg = Math.Abs(before[i + 1] - after[i + 1]);
                var dr = Math.Abs(before[i + 2] - after[i + 2]);
                count++;
                var dirty = channelDeltaLimit > 0
                    ? db > channelDeltaLimit || dg > channelDeltaLimit || dr > channelDeltaLimit
                    : db + dg + dr > sumDeltaLimit;
                if (dirty) changed++;
            }
        }

        return count > 0 && changed <= count * maxChangedRatio;
    }

    /// <summary>
    /// 判断指定锚点集合在连续两帧之间的坐标漂移是否已收敛在 <paramref name="maxPixelDrift"/> 以内。
    /// </summary>
    public static bool AreAnchorsConverged(
        IReadOnlyDictionary<string, ClientPoint> earlier,
        IReadOnlyDictionary<string, ClientPoint> current,
        IEnumerable<string> keys,
        int maxPixelDrift = 2)
    {
        var checkedAny = false;
        foreach (var key in keys)
        {
            if (!earlier.TryGetValue(key, out var a) || !current.TryGetValue(key, out var b)) return false;
            if (Math.Abs(a.X - b.X) > maxPixelDrift || Math.Abs(a.Y - b.Y) > maxPixelDrift) return false;
            checkedAny = true;
        }
        return checkedAny;
    }

    /// <summary>构造围绕某锚点中心的检测区域并安全裁剪到帧边界内。</summary>
    public static PixelRegion? AnchorRegion(FrameSnapshot frame, ClientPoint center, int halfWidth = 96, int halfHeight = 48)
    {
        var x0 = Math.Clamp(center.X - halfWidth, 0, frame.Width);
        var y0 = Math.Clamp(center.Y - halfHeight, 0, frame.Height);
        var x1 = Math.Clamp(center.X + halfWidth, 0, frame.Width);
        var y1 = Math.Clamp(center.Y + halfHeight, 0, frame.Height);
        var w = x1 - x0;
        var h = y1 - y0;
        return w >= 16 && h >= 16 ? new PixelRegion(x0, y0, w, h) : null;
    }

    /// <summary>构造覆盖拖拽起点与终点的列表带区域，用于判断滚动惯性是否已停止。</summary>
    public static PixelRegion? DragBandRegion(FrameSnapshot frame, ClientPoint from, ClientPoint to, int pad = 120)
    {
        var x0 = Math.Clamp(Math.Min(from.X, to.X) - pad, 0, frame.Width);
        var y0 = Math.Clamp(Math.Min(from.Y, to.Y) - pad, 0, frame.Height);
        var x1 = Math.Clamp(Math.Max(from.X, to.X) + pad, 0, frame.Width);
        var y1 = Math.Clamp(Math.Max(from.Y, to.Y) + pad, 0, frame.Height);
        var w = x1 - x0;
        var h = y1 - y0;
        return w >= 32 && h >= 32 ? new PixelRegion(x0, y0, w, h) : null;
    }

    private static bool ValidPair(FrameSnapshot earlier, FrameSnapshot current, PixelRegion region) =>
        earlier.SameViewport(current)
        && current.Id >= earlier.Id
        && current.SystemTimestamp >= earlier.SystemTimestamp
        && region.X >= 0 && region.Y >= 0
        && region.Width > 0 && region.Height > 0
        && (long)region.X + region.Width <= current.Width
        && (long)region.Y + region.Height <= current.Height
        && earlier.Pixels.Length >= (long)earlier.Stride * earlier.Height
        && current.Pixels.Length >= (long)current.Stride * current.Height;
}
