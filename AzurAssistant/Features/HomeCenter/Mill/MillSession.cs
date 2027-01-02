using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal sealed partial class MillSession
{
    private enum FillResult { Submitted, Insufficient, QueueChanged }
    private static readonly PixelRegion[] QueueRegions = [HomeCraftCatalog.TitleRegion];
    private static readonly PixelRegion[] MaterialRegions = [HomeCraftCatalog.TitleRegion,
        HomeCraftCatalog.DetailTitleRegion, MillLayout.MaterialCountRegion, HomeCraftCatalog.CraftQtyRegion];
    private static readonly PixelRegion[] PopupRegions = [MillLayout.StarPopupTitleRegion,
        MillLayout.StarPopupCardsCountStrip, MillLayout.StarPopupUseButtonRegion];

    private async Task<FillResult> FillOneAsync(ObservedUi production, string recipe, CancellationToken token)
    {
        if (!await reader.DetailTitleMatchesAsync(production, recipe, token))
        {
            RecipeLabel? label = null;
            for (var i = 0; i < 3 && label is null; i++)
            {
                if (i != 0) production = await MillPageAsync(token);
                label = await reader.FindRecipeAsync(production, recipe, token);
            }
            if (label is not { } item) throw new UiStepException($"未能识别配方「{recipe}」，无法判定库存。");
            // 卡片变暗可能只表示所用品级不足。必须查看品级栏，不能据此跳过全部品级。
            await ClickAsync(production, item.Point, $"选择配方「{recipe}」", token,
                [HomeCraftCatalog.TitleRegion, new(item.Left, item.Top, item.Width, item.Height)]);
        }

        var (selected, initial) = await ReadMaterialAsync(recipe, token);
        var before = MillQueue.Read(selected);
        if (before.Done != 0 || before.Free == 0) return FillResult.QueueChanged;
        await ClickAsync(selected, MillLayout.MaterialIconPoint, $"打开「{recipe}」原料品级", token, MaterialRegions);
        var (popup, cards) = await WaitForPopupAsync(token);
        if (!cards.Any(c => c.Stock == initial.Owned))
            throw new UiStepException("品级库存与当前原料数量不一致，无法判定是否足够。");
        var grade = Enumerable.Range(0, cards.Count).FirstOrDefault(i => cards[i].Stock >= initial.UnitCost, -1);
        if (cards.Take(grade < 0 ? cards.Count : grade).Any(c => c.Approximate))
            throw new UiStepException("低星库存为万位近似数，不能确认不足，未选择更高品级。");
        if (grade < 0)
        {
            await ClickAsync(popup, MillLayout.StarPopupClosePoint, "关闭原料品级弹窗", token, PopupRegions);
            await MillPageAsync(token);
            return FillResult.Insufficient;
        }

        var card = cards[grade];
        // 详情页只显示库存。若两个品级的库存相同，单靠数量无法确认点击是否切换到了低星。
        if (cards.Count(c => c.Stock == card.Stock) != 1)
            throw new UiStepException($"「{recipe}」多个品级显示相同库存，无法确认选中品级，未提交。");
        await ClickAsync(popup, new ClientPoint(card.CenterX, MillLayout.StarPopupCardCenterY),
            $"选择 {grade + 1} 星原料，库存 {card.Stock}，单份消耗 {initial.UnitCost}", token, PopupRegions);
        var (chosen, checkedCards) = await WaitForPopupAsync(token);
        if (!SameRow(cards, checkedCards)) throw new UiStepException("选择期间品级库存发生变化，未确认使用。");
        await ClickAsync(chosen, MillLayout.StarPopupUsePoint, "使用选中品级", token, PopupRegions);

        var (aligned, material) = await ReadMaterialAsync(recipe, token);
        if (material.UnitCost != initial.UnitCost || material.Owned != card.Stock || material.Owned < initial.UnitCost)
            throw new UiStepException($"「{recipe}」切换后库存与选中品级不符，未提交生产。");
        if (MillQueue.Read(aligned) != before) return FillResult.QueueChanged;
        if (!aligned.Ui.Targets.TryGetValue("max", out var max)) throw new UiStepException("未识别到 MAX 按钮。");
        await ClickAsync(aligned, max, $"将「{recipe}」数量设为 MAX", token, MaterialRegions);

        var (ready, batch) = await ReadMaterialAsync(recipe, token);
        var queue = MillQueue.Read(ready);
        if (queue != before) return FillResult.QueueChanged;
        if (batch.UnitCost != initial.UnitCost || batch.Owned != card.Stock || batch.Red || batch.Owned < batch.Required
            || !ready.Ui.Targets.TryGetValue("start", out var point))
            throw new UiStepException($"「{recipe}」数量、原料或生产按钮未确认，未提交。");
        await ClickAsync(ready, point, $"开始生产「{recipe}」{batch.Quantity} 份", token, MaterialRegions,
            new MillAction(queue, recipe));
        await ConfirmActionAsync(token);
        return FillResult.Submitted;
    }

    private async Task<ObservedUi> MillPageAsync(CancellationToken token)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var page = await navigator.WaitAsync("确认磨坊制作页", token, "close", DailyPage.HomeProduction);
            if (await reader.TitleAsync(session, page, token) == MillLayout.MillBuildingName
                && context.Execution.IsObservationCurrent(page.Frame)) return page;
        }
        throw new UiStepException("未确认当前建筑为磨坊。");
    }

    private async Task<(ObservedUi Page, MillMaterial Material)> ReadMaterialAsync(string recipe, CancellationToken token)
    {
        MillMaterial? previous = null;
        var generation = context.Execution.Generation;
        for (var i = 0; i < 5; i++)
        {
            var page = await MillPageAsync(token);
            var current = await reader.DetailTitleMatchesAsync(page, recipe, token)
                ? await reader.MaterialAsync(page, token) : null;
            if (context.Execution.Generation != generation) throw new ObservationInvalidatedException();
            if (current is { UnitCost: > 0 } material && current == previous
                && context.Execution.IsObservationCurrent(page.Frame)) return (page, material);
            previous = current;
        }
        throw new UiStepException($"「{recipe}」详情、原料用量或制作数量未能稳定识别，未判定为耗尽。");
    }

    private static bool SameRow(IReadOnlyList<MillLayout.StarCardStock> a, IReadOnlyList<MillLayout.StarCardStock> b)
        => a.Count == b.Count && a.Zip(b).All(pair => pair.First.Stock == pair.Second.Stock
            && pair.First.Approximate == pair.Second.Approximate
            && Math.Abs(pair.First.CenterX - pair.Second.CenterX) <= 6);

    private async Task<(ObservedUi Page, IReadOnlyList<MillLayout.StarCardStock> Cards)> WaitForPopupAsync(CancellationToken token)
    {
        IReadOnlyList<MillLayout.StarCardStock>? previous = null;
        var seen = false;
        var complete = false;
        var generation = context.Execution.Generation;
        var until = context.Execution.Elapsed + timing.StepTimeout;
        for (var attempt = 0; attempt < 8 && context.Execution.Elapsed < until; attempt++)
        {
            var page = await navigator.ObserveFreshAsync("确认原料品级弹窗", token);
            var cards = await reader.PopupAsync(page.Frame, token);
            if (context.Execution.Generation != generation) throw new ObservationInvalidatedException();
            seen |= cards is not null;
            if (cards is not null && MillLayout.CompleteRow(cards) && context.Execution.IsObservationCurrent(page.Frame))
            {
                complete = true;
                if (previous is not null && SameRow(previous, cards)) return (page, cards);
                previous = cards;
            }
            else previous = null;
            await context.Execution.DelayAsync(timing.PollInterval, token);
        }
        throw new UiStepException(!seen ? "原料品级弹窗未确认打开，无法判定库存。"
            : complete ? "品级库存尚未稳定，未选择原料。" : "弹窗已打开，使用按钮或五档库存识别不完整，无法判定库存。");
    }

    // OCR may take longer than the input budget. Revalidate the exact evidence on a newer frame.
    private async Task ClickAsync(ObservedUi source, ClientPoint point, string step, CancellationToken token,
        PixelRegion[] regions, MillAction? action = null)
    {
        var generation = context.Execution.Generation;
        if (!context.Execution.IsObservationCurrent(source.Frame)) throw new ObservationInvalidatedException();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var fresh = await navigator.ObserveFreshAsync(step + "前复核", token);
            if (generation != context.Execution.Generation || !source.Frame.SameViewport(fresh.Frame)
                || source.Ui.Page != fresh.Ui.Page || source.Ui.Targets.Count != fresh.Ui.Targets.Count
                || !source.Ui.Targets.All(pair => fresh.Ui.Targets.TryGetValue(pair.Key, out var p) && pair.Value == p)
                || regions.Any(r => source.Frame.DeferIfObscured(r.X, r.Y, r.Width, r.Height)
                    || fresh.Frame.DeferIfObscured(r.X, r.Y, r.Width, r.Height)
                    || !Unchanged(source.Frame, fresh.Frame, r)))
                throw new ObservationInvalidatedException();
            if (!HomeBuildingSession.IsQualifiedObservationAge(fresh.Frame)) continue;
            context.Log(step);
            if (action is not null) progress.Pending = action;
            try
            {
                await context.Input.ClickMenuAsync(fresh.Frame, point, token);
            }
            catch (ObservationInvalidatedException)
            {
                // The input coordinator only issues this exception before dispatch.
                if (action is not null) progress.Pending = null;
                if (generation != context.Execution.Generation) throw;
                continue;
            }
            var settleRegion = BoundingRegion(fresh.Frame, regions);
            await SettlePolicy.WaitVisualAsync(context, timing.SettleTimeout, timing.PollInterval, token, settleRegion);
            return;
        }
        throw new ObservationInvalidatedException();
    }

    private static PixelRegion? BoundingRegion(FrameSnapshot frame, IReadOnlyList<PixelRegion> regions)
    {
        if (regions.Count == 0) return null;
        var minX = regions.Min(r => r.X);
        var minY = regions.Min(r => r.Y);
        var maxX = regions.Max(r => r.X + r.Width);
        var maxY = regions.Max(r => r.Y + r.Height);
        var x0 = Math.Clamp(minX, 0, frame.Width);
        var y0 = Math.Clamp(minY, 0, frame.Height);
        var x1 = Math.Clamp(maxX, 0, frame.Width);
        var y1 = Math.Clamp(maxY, 0, frame.Height);
        return x1 - x0 >= 16 && y1 - y0 >= 16 ? new PixelRegion(x0, y0, x1 - x0, y1 - y0) : null;
    }

    private static bool Unchanged(FrameSnapshot a, FrameSnapshot b, PixelRegion region) =>
        FrameStability.IsRegionStable(a, b, region, step: 2, channelDeltaLimit: 0, sumDeltaLimit: 85, maxChangedRatio: 0.01);
}
