using System.Collections.Concurrent;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using static SpireReview.StepFormatter;

namespace SpireReview;

internal static class ShopReviewView
{
    private static readonly ConcurrentDictionary<string, Task<JsonElement>> ActiveShopJobs = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim AutoQueueLock = new(1, 1);

    private static bool TryLoadValidCache(string cachePath, out JsonElement cached)
    {
        cached = default;
        if (!File.Exists(cachePath)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(cachePath));
            if (Get(doc.RootElement, "shelfSchema").TryGetInt32(out int ver) && ver >= 2)
            {
                cached = doc.RootElement.Clone();
                return true;
            }
        }
        catch { }
        return false;
    }

    internal static Task<JsonElement> GetOrStartShopReplay(string shopSave, string character, string cachePath, JsonElement? openingShelf)
    {
        return ActiveShopJobs.GetOrAdd(cachePath, key => Task.Run(async () =>
        {
            await AutoQueueLock.WaitAsync();
            try
            {
                if (TryLoadValidCache(key, out var existing))
                    return existing;
                return CombatReplayView.ExecuteShopReplay(shopSave, character, key, openingShelf);
            }
            finally
            {
                AutoQueueLock.Release();
                ActiveShopJobs.TryRemove(key, out _);
            }
        }));
    }

    internal static void EnsureBackgroundShopReplays(string journalPath, string runId, string character, JsonElement[] rawSteps)
    {
        string? reviewDir = Path.GetDirectoryName(journalPath);
        if (string.IsNullOrEmpty(reviewDir) || string.IsNullOrEmpty(runId)) return;

        var seenFloors = new HashSet<int>();
        foreach (var s in rawSteps)
        {
            if (Get(s, "kind").ToString() != "Shop") continue;
            if (!int.TryParse(Get(s, "floor").ToString(), out int floorNum) || floorNum <= 0) continue;
            if (!seenFloors.Add(floorNum)) continue;

            var branch = Get(s, "shopBranch");
            if (Get(branch, "status").ToString() == "complete") continue;

            string? shopSave = Recorder.FindArchivedShop(journalPath, runId, floorNum);
            if (shopSave == null) continue;

            string cachePath = Path.Combine(reviewDir, "reports", $"shop-{runId}-f{floorNum}.json");
            if (TryLoadValidCache(cachePath, out var cached) && Get(cached, "status").ToString() == "complete")
                continue;

            var shelf = Get(s, "shopOpening");
            if (shelf.ValueKind != JsonValueKind.Object) shelf = Get(s, "shopSnapshot");
            JsonElement? shelfClone = shelf.ValueKind == JsonValueKind.Object ? shelf.Clone() : null;

            _ = GetOrStartShopReplay(shopSave, character, cachePath, shelfClone).ContinueWith(t =>
            {
                if (t.IsFaulted && t.Exception != null)
                    Log.Warn($"SpireReview auto shop replay f{floorNum} skipped: {t.Exception.GetBaseException().Message}");
            }, TaskScheduler.Default);
        }
    }
    internal static void Open(Node host, Theme theme, string journalPath, string runId, string character, JsonElement[] steps)
    {
        if (steps.Length == 0) return;
        var first = steps.FirstOrDefault(s => Get(s, "kind").ToString() == "Shop");
        if (first.ValueKind != JsonValueKind.Object) first = steps[0];
        var floorStr = Get(first, "floor").ToString();
        int floorNum = int.TryParse(floorStr, out int fVal) ? fVal : 0;

        var (_, body, _) = ReviewTheme.CreateOverlay(
            host,
            $"第 {floorStr} 层 · 商店复盘",
            "开店货架对照与模型独立购物推演",
            new Vector2(1060, 680),
            theme,
            layerOrder: 105);

        // Top section: Opening shelf card
        var shelf = Get(first, "shopOpening");
        bool atEntry = shelf.ValueKind == JsonValueKind.Object;
        if (!atEntry) shelf = Get(first, "shopSnapshot");

        var shelfCard = ReviewTheme.MakeCard(padH: 14, padV: 10);
        body.AddChild(shelfCard);
        var shelfBox = new VBoxContainer();
        shelfBox.AddThemeConstantOverride("separation", 8);
        shelfCard.AddChild(shelfBox);

        if (shelf.ValueKind == JsonValueKind.Object)
        {
            var topRow = new HBoxContainer();
            topRow.AddThemeConstantOverride("separation", 10);
            shelfBox.AddChild(topRow);
            topRow.AddChild(ReviewTheme.MakeLabel(atEntry ? "开店货架快照" : "首次记录货架", 15, ReviewTheme.Gold));
            topRow.AddChild(ReviewTheme.MakePill($"{Get(shelf, "gold")} 金币", ReviewTheme.Gold, 13));

            var beltItems = Get(shelf, "belt").ValueKind == JsonValueKind.Object
                ? Get(shelf, "belt").EnumerateObject()
                    .Select(b => $"槽{int.Parse(b.Name) + 1}: {Loc("potions", b.Value + ".title", b.Value.ToString())}")
                    .ToArray()
                : [];
            string beltText = beltItems.Length > 0 ? string.Join(" · ", beltItems) : "空";
            topRow.AddChild(ReviewTheme.MakePill($"药水栏 ({Get(shelf, "capacity")} 格)：{beltText}", ReviewTheme.Aqua, 12));

            foreach (var group in Items(Get(shelf, "entries")).GroupBy(e => Get(e, "section").ToString()))
            {
                string table = group.Key switch { "POTION" => "potions", "RELIC" => "relics", _ => "cards" };
                string category = group.Key switch
                {
                    "POTION" => "药水",
                    "RELIC" => "遗物",
                    "CHARACTER_CARD" => "职业牌",
                    "COLORLESS_CARD" => "无色牌",
                    "CARD_REMOVAL" => "服务",
                    _ => "其他"
                };
                var row = new HBoxContainer();
                row.AddThemeConstantOverride("separation", 8);
                shelfBox.AddChild(row);

                var catLbl = ReviewTheme.MakeLabel(category, 13, ReviewTheme.Muted);
                catLbl.CustomMinimumSize = new Vector2(56, 0);
                row.AddChild(catLbl);

                var flow = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                flow.AddThemeConstantOverride("h_separation", 6);
                flow.AddThemeConstantOverride("v_separation", 4);
                row.AddChild(flow);

                foreach (var entry in group)
                {
                    string id = Get(entry, "item").ToString();
                    string name = group.Key == "CARD_REMOVAL" ? "删牌" : Loc(table, id + ".title", id);
                    bool stocked = Get(entry, "stocked").ValueKind != JsonValueKind.False;
                    string label = !stocked
                        ? $"{name}（售罄）"
                        : name + (Get(entry, "upgrade").ToString() is "" or "0" ? "" : "+") + $" · {Get(entry, "price")}金";
                    flow.AddChild(ReviewTheme.MakePill(
                        label,
                        stocked ? ReviewTheme.Cream : ReviewTheme.Subtle,
                        12,
                        stocked ? ReviewTheme.CardInnerBg : new Color("111C24")));
                }
            }
        }
        else
        {
            shelfBox.AddChild(ReviewTheme.MakeLabel("旧报告缺少开店货架快照。", 14, ReviewTheme.Muted));
        }

        // Bottom section: Two-column comparison (Actual vs Model Branch)
        var split = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        split.AddThemeConstantOverride("separation", 14);
        body.AddChild(split);

        // Left column: Actual player purchases
        var leftCard = ReviewTheme.MakeCard(padH: 14, padV: 12);
        leftCard.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        leftCard.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        split.AddChild(leftCard);

        var leftBox = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        leftBox.AddThemeConstantOverride("separation", 8);
        leftCard.AddChild(leftBox);
        leftBox.AddChild(ReviewTheme.MakeLabel("实际购物流程（与当时模型首选对照）", 15, ReviewTheme.PlayerBlue));

        var leftScroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        leftBox.AddChild(leftScroll);
        var leftList = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        leftList.AddThemeConstantOverride("separation", 6);
        leftScroll.AddChild(leftList);

        foreach (var s in steps)
        {
            var actualRows = Items(Get(s, "actual", "rows"));
            string mine = Get(s, "actual", "status").ToString() is "confirmed" or "confirmed_selection"
                ? string.Join("、", actualRows.Select(row => ActionText(s, row)))
                : "未确认";
            string rec = ActionText(s, Get(s, "recommendedRow"));
            bool diff = IsDisagreement(s);
            bool same = IsAgreement(s);

            var itemCard = ReviewTheme.MakeCard(
                ReviewTheme.CardInnerBg,
                diff ? new Color(ReviewTheme.DisagreeRed.R, ReviewTheme.DisagreeRed.G, ReviewTheme.DisagreeRed.B, 0.45f)
                    : same ? new Color(ReviewTheme.AgreeGreen.R, ReviewTheme.AgreeGreen.G, ReviewTheme.AgreeGreen.B, 0.35f)
                    : ReviewTheme.CardBorder,
                padH: 10, padV: 7);
            var itemBox = new VBoxContainer();
            itemBox.AddThemeConstantOverride("separation", 3);
            itemCard.AddChild(itemBox);

            var head = new HBoxContainer();
            head.AddThemeConstantOverride("separation", 8);
            head.AddChild(ReviewTheme.MakePill($"{Get(s, "publicView", "gold")} 金", ReviewTheme.Gold, 12));
            head.AddChild(ReviewTheme.MakeLabel(mine, 14, ReviewTheme.Cream, wrap: true));
            if (diff) head.AddChild(ReviewTheme.MakePill("分歧", ReviewTheme.DisagreeRed, 11));
            else if (same) head.AddChild(ReviewTheme.MakePill("一致", ReviewTheme.AgreeGreen, 11));
            itemBox.AddChild(head);

            itemBox.AddChild(ReviewTheme.MakeLabel($"当时模型首选：{rec}", 12, ReviewTheme.Muted, wrap: true));
            leftList.AddChild(itemCard);
        }

        // Right column: Model independent shop branch
        var rightCard = ReviewTheme.MakeCard(padH: 14, padV: 12);
        rightCard.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        rightCard.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        split.AddChild(rightCard);

        var rightBox = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        rightBox.AddThemeConstantOverride("separation", 8);
        rightCard.AddChild(rightBox);
        rightBox.AddChild(ReviewTheme.MakeLabel("模型独立购物推演", 15, ReviewTheme.ModelPurple));

        var rightScroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        rightBox.AddChild(rightScroll);
        var rightList = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        rightList.AddThemeConstantOverride("separation", 6);
        rightScroll.AddChild(rightList);

        string? shopSave = Recorder.FindArchivedShop(journalPath, runId, floorNum);
        string shopCachePath = Path.Combine(Path.GetDirectoryName(journalPath)!, "reports", $"shop-{runId}-f{floorNum}.json");

        JsonElement branch = Get(first, "shopBranch");
        if (TryLoadValidCache(shopCachePath, out var cachedBranch))
            branch = cachedBranch;

        void PopulateBranch(JsonElement activeBranch)
        {
            foreach (var ch in rightList.GetChildren()) { rightList.RemoveChild(ch); ch.QueueFree(); }
            if (activeBranch.ValueKind != JsonValueKind.Object)
            {
                rightList.AddChild(ReviewTheme.MakeLabel("这份报告没有模型独立购物推演结果。", 14, ReviewTheme.Muted, wrap: true));
            }
            else
            {
                string Describe(JsonElement row)
                {
                    if (Get(row, "verb").ToString() == "13") return "离开商店";
                    string nested = Get(row, "nested").ToString();
                    if (nested.Length > 0)
                    {
                        string srcId = Get(row, "source").ToString();
                        string src = srcId.Length > 0 ? ItemName(srcId) + " · " : "";
                        return nested switch
                        {
                            "card_reward" => $"{src}选牌：{ItemName(Get(row, "card").ToString())}{(Get(row, "upgrade").ToString() is "" or "0" ? "" : "+")}",
                            "card_reward_skip" => $"{src}跳过选牌",
                            "card_reward_alt" => $"{src}奖励选项：{Loc("card_reward_ui", Get(row, "alt").ToString(), Get(row, "alt").ToString())}",
                            "potion" => $"{src}领取药水：{ItemName(Get(row, "item").ToString())}",
                            "relic" => $"{src}领取遗物：{ItemName(Get(row, "item").ToString())}",
                            "gold" => $"{src}领取 {Get(row, "amount")} 金币",
                            "card_select" => $"{src}选择卡牌：{string.Join("、", Items(Get(row, "cards")).Select(c => ItemName(c.ToString())))}",
                            _ => $"{src}{nested}"
                        };
                    }
                    string name = ItemName(Get(row, "item").ToString());
                    if (Get(row, "verb").ToString() == "5") return $"丢弃 {name}（槽 {Get(row, "slot").GetInt32() + 1}）";
                    if (Get(row, "cancelled").ValueKind == JsonValueKind.True) return "取消删牌";
                    if (Get(row, "removed").ValueKind == JsonValueKind.String)
                        name = "移除 " + ItemName(Get(row, "removed").ToString()) + (Get(row, "upgrade").ToString() == "0" ? "" : "+");
                    else if (Get(row, "duplicated").ValueKind == JsonValueKind.String)
                        name += "（复制 " + ItemName(Get(row, "duplicated").ToString()) + "）";
                    else if (Get(row, "enchanted").ValueKind == JsonValueKind.Array && Get(row, "enchanted").GetArrayLength() > 0)
                        name += "（附魔 " + string.Join("、", Items(Get(row, "enchanted")).Select(c => ItemName(c.ToString()))) + "）";
                    return $"{name}（{Get(row, "price")} 金）";
                }

                var simulated = Items(Get(activeBranch, "steps"));
                for (int idx = 0; idx < simulated.Length; idx++)
                {
                    var row = simulated[idx];
                    var stepCard = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, ReviewTheme.CardBorder, padH: 10, padV: 7);
                    var hbox = new HBoxContainer();
                    hbox.AddThemeConstantOverride("separation", 8);
                    hbox.AddChild(ReviewTheme.MakeLabel($"#{idx + 1}", 12, ReviewTheme.Subtle));
                    hbox.AddChild(ReviewTheme.MakePill($"{Get(row, "gold")} 金", ReviewTheme.Gold, 12));
                    hbox.AddChild(ReviewTheme.MakeLabel(Describe(row), 14, ReviewTheme.Cream, wrap: true));
                    stepCard.AddChild(hbox);
                    rightList.AddChild(stepCard);
                }

                if (Get(activeBranch, "status").ToString() == "complete" && simulated.Length > 0)
                {
                    var leave = steps.LastOrDefault(s => Get(s, "actual", "status").ToString() == "confirmed" &&
                        Items(Get(s, "actual", "rows")).Any(i => i.TryGetInt32(out int n) && n >= 0 && n < Items(Get(s, "rows")).Length &&
                            Get(Items(Get(s, "rows"))[n], "verb").ToString() == "13"));
                    string remaining = Get(leave, "publicView", "gold").ToString();
                    var summary = ReviewTheme.MakePill(
                        $"离店余额对比 · 我 {(remaining.Length > 0 ? remaining : "未确认")} 金 ／ 模型 {Get(simulated[^1], "gold")} 金",
                        ReviewTheme.AgreeGreen, 13);
                    rightList.AddChild(summary);
                }
                else
                {
                    var pending = Get(activeBranch, "pending");
                    if (pending.ValueKind == JsonValueKind.Object)
                        rightList.AddChild(ReviewTheme.MakePill("待结算：" + Describe(pending), ReviewTheme.EnergyOrange, 12));
                    rightList.AddChild(ReviewTheme.MakeLabel("推演中止原因：" + Get(activeBranch, "reason"), 13, ReviewTheme.DisagreeRed, wrap: true));
                }
            }

            if (Get(activeBranch, "status").ToString() != "complete" && shopSave != null)
            {
                JsonElement? shelfArg = shelf.ValueKind == JsonValueKind.Object ? shelf.Clone() : null;
                bool alreadyRunning = ActiveShopJobs.TryGetValue(shopCachePath, out var inflightTask);
                var runBtn = ReviewTheme.MakeAccentButton(
                    alreadyRunning ? "后台正在自动推演本层商店..." : "使用后台原生引擎完整推演",
                    ReviewTheme.ModelPurple);
                runBtn.Disabled = alreadyRunning;

                async Task AttachTask(Task<JsonElement> task)
                {
                    try
                    {
                        var nativeResult = await task;
                        Callable.From(() =>
                        {
                            if (GodotObject.IsInstanceValid(rightList))
                                PopulateBranch(nativeResult);
                        }).CallDeferred();
                    }
                    catch (Exception ex)
                    {
                        Callable.From(() =>
                        {
                            if (GodotObject.IsInstanceValid(runBtn))
                            {
                                runBtn.Disabled = false;
                                runBtn.Text = "重试后台引擎推演";
                                rightList.AddChild(ReviewTheme.MakeLabel("引擎推演失败：" + ex.Message, 12, ReviewTheme.DisagreeRed, wrap: true));
                            }
                        }).CallDeferred();
                    }
                }

                if (alreadyRunning && inflightTask != null)
                {
                    _ = AttachTask(inflightTask);
                }

                runBtn.Pressed += () =>
                {
                    runBtn.Disabled = true;
                    runBtn.Text = "正在后台引擎中推演（约 1~3 秒）...";
                    _ = AttachTask(GetOrStartShopReplay(shopSave, character, shopCachePath, shelfArg));
                };
                rightList.AddChild(runBtn);
            }
        }

        PopulateBranch(branch);
    }
}
