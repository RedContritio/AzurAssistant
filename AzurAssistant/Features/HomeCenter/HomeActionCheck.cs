using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

/// <summary>仅限看板及商店。OCR 完成后复核目标附近是否仍是同一块内容，动作只使用新帧。</summary>
internal static class HomeActionCheck
{
    internal static bool Matches(FrameSnapshot earlier, FrameSnapshot current, ClientPoint point)
    {
        if (point.X < 0 || point.Y < 0 || point.X >= current.Width || point.Y >= current.Height) return false;
        var x0 = Math.Max(0, point.X - 72);
        var y0 = Math.Max(0, point.Y - 24);
        var x1 = Math.Min(current.Width, point.X + 72);
        var y1 = Math.Min(current.Height, point.Y + 24);
        if (x1 <= x0 || y1 <= y0) return false;
        return FrameStability.IsRegionStable(earlier, current, new(x0, y0, x1 - x0, y1 - y0),
            step: 3, channelDeltaLimit: 40, sumDeltaLimit: 0, maxChangedRatio: 0.1);
    }
}
