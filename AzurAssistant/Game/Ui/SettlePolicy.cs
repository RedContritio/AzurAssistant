using System.Diagnostics;
using AzurAssistant.Contracts;
using AzurAssistant.Vision;

namespace AzurAssistant.Game.Ui;

/// <summary>
/// UI 操作后的视觉稳定等待策略：
/// 当新页面或操作区域已通过连续帧的锚点收敛与像素静止校验时，无需干等完整的 <see cref="DailyUiTiming.SettleTimeout"/>；
/// 若画面仍在过渡或存在持续背景动画，则自动回退到 <see cref="DailyUiTiming.SettleTimeout"/> 兜底，保障低配与复杂场景安全。
/// </summary>
internal readonly record struct SettlePolicy(
    TimeSpan MinSettle,
    TimeSpan DragMinSettle,
    int RequiredStableFrames,
    int MaxAnchorDriftPixels,
    bool AllowVisualEarlySettle)
{
    public static SettlePolicy Normal { get; } = new(
        MinSettle: TimeSpan.FromMilliseconds(150),
        DragMinSettle: TimeSpan.FromMilliseconds(200),
        RequiredStableFrames: 2,
        MaxAnchorDriftPixels: 2,
        AllowVisualEarlySettle: true);

    public static SettlePolicy LowPerformance { get; } = new(
        MinSettle: TimeSpan.FromMilliseconds(350),
        DragMinSettle: TimeSpan.FromMilliseconds(450),
        RequiredStableFrames: 3,
        MaxAnchorDriftPixels: 2,
        AllowVisualEarlySettle: false);

    public static SettlePolicy ForMode(bool lowPerformance) => lowPerformance ? LowPerformance : Normal;

    /// <summary>
    /// 通用操作后视觉静止等待（供 <c>HomeSeedShop</c>、<c>CommissionSession</c>、<c>MillSession</c> 等直接输入后的短等待复用）：
    /// 正常模式下先越过极短起效下限，再连续观察 2 帧静止即返回；若画面持续变化或处于低配模式，则以 <paramref name="settleTimeout"/> 兜底。
    /// </summary>
    public static async Task WaitVisualAsync(
        TaskContext context,
        TimeSpan settleTimeout,
        TimeSpan pollInterval,
        CancellationToken token,
        PixelRegion? region = null,
        bool isDrag = false)
    {
        if (settleTimeout <= TimeSpan.Zero) return;
        var policy = ForMode(context.Execution.LowPerformance);
        if (!policy.AllowVisualEarlySettle)
        {
            await context.Execution.DelayAsync(settleTimeout, token);
            return;
        }

        var started = context.Execution.Elapsed;
        var deadlineAt = started + settleTimeout;
        var minWait = isDrag ? policy.DragMinSettle : policy.MinSettle;
        if (minWait >= settleTimeout)
        {
            await context.Execution.DelayAsync(settleTimeout, token);
            return;
        }

        await context.Execution.DelayAsync(minWait, token);
        var after = TimeSpan.FromSeconds((double)Stopwatch.GetTimestamp() / Stopwatch.Frequency);
        FrameSnapshot? previous = null;
        var stableFrames = 0;

        while (true)
        {
            var remaining = deadlineAt - context.Execution.Elapsed;
            if (remaining <= TimeSpan.Zero) return;

            using var stepCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            stepCts.CancelAfter(remaining);
            FrameSnapshot frame;
            try { frame = await context.Frames.ReadAfterAsync(after, stepCts.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return; }

            await context.Execution.WaitAsync(token);
            if (!context.Execution.IsObservationCurrent(frame))
            {
                previous = null;
                stableFrames = 0;
                continue;
            }

            if (frame.SystemTimestamp > after) after = frame.SystemTimestamp;
            if (previous is not null && previous.SameViewport(frame))
            {
                var roi = region ?? new PixelRegion(frame.Width / 6, frame.Height / 6,
                    frame.Width * 2 / 3, frame.Height * 2 / 3);
                if (FrameStability.IsQuiescent(previous, frame, roi))
                {
                    if (++stableFrames >= policy.RequiredStableFrames) return;
                }
                else stableFrames = 1;
            }
            else stableFrames = 1;

            previous = frame;
            remaining = deadlineAt - context.Execution.Elapsed;
            if (remaining <= TimeSpan.Zero) return;
            var sleep = pollInterval < remaining ? pollInterval : remaining;
            if (sleep > TimeSpan.Zero) await context.Execution.DelayAsync(sleep, token);
        }
    }
}
