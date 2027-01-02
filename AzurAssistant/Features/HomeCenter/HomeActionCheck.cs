using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

/// <summary>仅限看板及商店。OCR 完成后复核目标附近是否仍是同一块内容，动作只使用新帧。</summary>
internal static class HomeActionCheck
{
    internal static bool Matches(FrameSnapshot earlier, FrameSnapshot current, ClientPoint point) =>
        FrameStability.IsAnchorUnchanged(earlier, current, point);
}
