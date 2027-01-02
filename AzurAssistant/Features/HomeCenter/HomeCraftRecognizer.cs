using AzurAssistant.Contracts;
using AzurAssistant.Game.Ui;
using AzurAssistant.Vision;

namespace AzurAssistant.Features.HomeCenter;

internal sealed class HomeCraftRecognizer(IDailyUiRecognizer inner, TemplateCatalog daily, TemplateCatalog templates,
    bool millQueue = false) : IDailyUiRecognizer
{
    public async Task<DailyUiObservation> ObserveAsync(FrameSnapshot frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var targets = new Dictionary<string, ClientPoint>();
        var targetScores = new Dictionary<string, double>();
        bool Find(TemplateCatalog catalog, string id, string? asName = null, PixelRegion? region = null)
        {
            if (catalog.Match(frame, id, out var score, region) is not { } hit) return false;
            var key = asName ?? id;
            targets[key] = hit.Center;
            targetScores[key] = score;
            return true;
        }
        DailyUiObservation Page(DailyPage page) => new(page, targets)
        {
            EvidenceKey = string.Join(",", targets.Keys),
            Diagnostic = string.Join("、", targets.Keys),
            TargetScores = targetScores
        };

        if (Find(daily, "home-level-title") && Find(daily, "home-level-rewards")) return Page(DailyPage.HomeLevelUp);
        if (Find(daily, "home-reward") && Find(daily, "home-reward-close")) return Page(DailyPage.HomeReward);

        targets.Clear();
        targetScores.Clear();
        if (Find(templates, "seed-title"))
        {
            var closed = Find(templates, "close");
            Find(templates, "seed-add");
            return Page(closed ? DailyPage.SeedWarehouse : DailyPage.Unknown);
        }
        if (Find(templates, "farm-title"))
        {
            var closed = Find(templates, "close") || Find(daily, "dining-close", "close");
            Find(templates, "farm-seeds");
            return Page(closed ? DailyPage.FarmHut : DailyPage.Unknown);
        }

        // Hatchery and production share a close button and a left-side "空闲中" label.
        // Check hatchery templates first (without invoking DailyUiRecognizer fallback OCR),
        // then match HomeProduction templates directly so crafting pages never run world/title OCR.
        DailyUiObservation? innerObserved = null;
        if (inner is HatcheryRecognizer hatchery)
        {
            innerObserved = hatchery.ObserveHatcheryOnly(frame);
            if (innerObserved is { Page: DailyPage.Hatchery or DailyPage.HatchConfirmation
                or DailyPage.HatchedPet or DailyPage.HatchCardDepleted })
                return innerObserved;
        }
        else if (inner is not DailyUiRecognizer)
        {
            innerObserved = await inner.ObserveAsync(frame, token);
            if (innerObserved.Page is DailyPage.Hatchery or DailyPage.HatchConfirmation
                or DailyPage.HatchedPet or DailyPage.HatchCardDepleted)
                return innerObserved;
        }

        targets.Clear();
        targetScores.Clear();
        var close = Find(templates, "close") || Find(daily, "dining-close", "close");
        if (close)
        {
            Find(templates, "start");
            Find(templates, "max");
            Find(templates, "tab-all-selected");
            Find(templates, "tab-goods-selected");
            // close + idle/done is not enough: the hatchery queue also shows 空闲中 / 孵化完成.
            if (targets.ContainsKey("start") || targets.ContainsKey("max"))
            {
                for (var i = 0; i < HomeCraftCatalog.QueueSlots; i++)
                {
                    var slot = millQueue ? MillLayout.QueueSlot(i) : HomeCraftCatalog.QueueSlot(i);
                    if (templates.Match(frame, "done", out var doneScore, slot) is { } done)
                    {
                        targets[$"done-{i}"] = done.Center;
                        targetScores[$"done-{i}"] = doneScore;
                    }
                    else if (templates.Match(frame, "idle", out var idleScore, slot) is { } idle)
                    {
                        targets[$"idle-{i}"] = idle.Center;
                        targetScores[$"idle-{i}"] = idleScore;
                    }
                }
                return Page(DailyPage.HomeProduction);
            }
        }

        innerObserved ??= inner is HatcheryRecognizer fallbackHatchery
            ? await fallbackHatchery.ObserveFallbackAsync(frame, token)
            : await inner.ObserveAsync(frame, token);

        // Keep a visible close button on unknown facility pages (for example a mine)
        // so a mistaken open can be closed without waiting out the confirmation timeout.
        if (close && innerObserved.Page == DailyPage.Unknown && !innerObserved.Has("close"))
        {
            var merged = new Dictionary<string, ClientPoint>(innerObserved.Targets) { ["close"] = targets["close"] };
            var mergedScores = innerObserved.TargetScores is null
                ? new Dictionary<string, double>()
                : new Dictionary<string, double>(innerObserved.TargetScores);
            if (targetScores.TryGetValue("close", out var closeScore)) mergedScores["close"] = closeScore;
            return innerObserved with
            {
                Targets = merged,
                TargetScores = mergedScores,
                EvidenceKey = string.IsNullOrEmpty(innerObserved.EvidenceKey) ? "close" : innerObserved.EvidenceKey + ",close",
                Diagnostic = string.IsNullOrEmpty(innerObserved.Diagnostic) ? "close" : innerObserved.Diagnostic + "、close"
            };
        }

        return innerObserved;
    }
}
