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

    private static bool TryLoadValidCache(string cachePath, string? character, out JsonElement cached)
    {
        cached = default;
        if (!File.Exists(cachePath)) return false;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(cachePath));
            if (ReviewConfig.IsVersionCompatible(Get(doc.RootElement, "modVersion").ToString(), ReviewConfig.MinShopCacheVersion) &&
                CombatReplayView.MatchesCurrentModel(doc.RootElement, character))
            {
                cached = doc.RootElement.Clone();
                return true;
            }
        }
        catch { }
        return false;
    }

    internal static bool IsFinalStateEquivalent(JsonElement[] rawSteps, string segment, int floorNum, JsonElement branch)
    {
        if (branch.ValueKind != JsonValueKind.Object) return false;
        if (Get(branch, "status").ToString() != "complete") return false;
        var mState = Get(branch, "finalState");
        if (mState.ValueKind != JsonValueKind.Object) return false;

        // Locate the first step immediately after leaving this shop on the same segment to read player's exact post-shop state.
        int lastShopIdx = -1;
        for (int i = 0; i < rawSteps.Length; i++)
        {
            var st = rawSteps[i];
            if (Get(st, "segment").ToString() == segment &&
                int.TryParse(Get(st, "floor").ToString(), out int fl) && fl == floorNum &&
                Get(st, "kind").ToString() == "Shop")
            {
                lastShopIdx = i;
            }
        }
        if (lastShopIdx < 0) return false;

        JsonElement pView = default;
        for (int i = lastShopIdx + 1; i < rawSteps.Length; i++)
        {
            var st = rawSteps[i];
            if (Get(st, "segment").ToString() != segment) break;
            if (Get(st, "kind").ToString() == "Shop") continue;
            var pv = Get(st, "publicView");
            if (pv.ValueKind == JsonValueKind.Object &&
                Get(pv, "gold").ValueKind == JsonValueKind.Number &&
                Get(pv, "deck").ValueKind == JsonValueKind.Array &&
                Get(pv, "relics").ValueKind == JsonValueKind.Array)
            {
                pView = pv;
                break;
            }
        }
        if (pView.ValueKind != JsonValueKind.Object) return false;

        if (!Get(mState, "gold").TryGetInt32(out int mGold) || !Get(pView, "gold").TryGetInt32(out int pGold) || mGold != pGold)
            return false;
        if (Get(mState, "hp").TryGetInt32(out int mHp) && Get(pView, "hp").TryGetInt32(out int pHp) && mHp != pHp)
            return false;
        if (Get(mState, "maxHp").TryGetInt32(out int mMaxHp) && Get(pView, "maxHp").TryGetInt32(out int pMaxHp) && mMaxHp != pMaxHp)
            return false;

        var mRelics = Items(Get(mState, "relics")).Select(x => x.ToString()).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var pRelics = Items(Get(pView, "relics")).Select(x => Get(x, "id").ToString()).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        if (!mRelics.SequenceEqual(pRelics)) return false;

        var mPotions = Items(Get(mState, "potions")).Select(x => x.ToString()).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var pPotions = Items(Get(pView, "potions")).Select(x => x.ToString()).Where(x => x.Length > 0).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        if (!mPotions.SequenceEqual(pPotions)) return false;

        var mDeck = Items(Get(mState, "deck")).Select(x => x.ToString()).OrderBy(x => x, StringComparer.Ordinal).ToArray();
        var pDeckList = new List<string>();
        foreach (var c in Items(Get(pView, "deck")))
        {
            string cid = Get(c, "card").ToString();
            int lvl = Get(c, "level").TryGetInt32(out int lv) ? lv : 0;
            string ench = Get(c, "enchant").ToString();
            int enchAmt = Get(c, "enchantAmount").TryGetInt32(out int ea) ? ea : 0;
            int cnt = Get(c, "count").TryGetInt32(out int cn) && cn > 0 ? cn : 1;
            string key = $"{cid}:{lvl}:{ench}:{enchAmt}";
            for (int k = 0; k < cnt; k++) pDeckList.Add(key);
        }
        pDeckList.Sort(StringComparer.Ordinal);
        return mDeck.SequenceEqual(pDeckList);
    }

    internal static HashSet<(string Segment, int Floor)> ComputeEquivalentShopFloors(string journalPath, string runId, string character, JsonElement[] rawSteps)
    {
        var result = new HashSet<(string, int)>();
        string? reviewDir = Path.GetDirectoryName(journalPath);
        if (string.IsNullOrEmpty(reviewDir) || string.IsNullOrEmpty(runId)) return result;

        var seen = new HashSet<(string, int)>();
        foreach (var s in rawSteps)
        {
            if (Get(s, "kind").ToString() != "Shop") continue;
            string seg = Get(s, "segment").ToString();
            if (!int.TryParse(Get(s, "floor").ToString(), out int floorNum) || floorNum <= 0) continue;
            if (!seen.Add((seg, floorNum))) continue;

            string cachePath = Path.Combine(reviewDir, "reports", $"shop-{runId}-f{floorNum}.json");
            if (TryLoadValidCache(cachePath, character, out var cached) && IsFinalStateEquivalent(rawSteps, seg, floorNum, cached))
                result.Add((seg, floorNum));
        }
        return result;
    }

    internal static Task<JsonElement> GetOrStartShopReplay(string shopSave, string character, string cachePath)
    {
        return ActiveShopJobs.GetOrAdd(cachePath, key => Task.Run(async () =>
        {
            await AutoQueueLock.WaitAsync();
            try
            {
                if (TryLoadValidCache(key, character, out var existing) &&
                    Get(existing, "status").ToString() == "complete")
                    return existing;
                return CombatReplayView.ExecuteShopReplay(shopSave, character, key);
            }
            finally
            {
                AutoQueueLock.Release();
                ActiveShopJobs.TryRemove(key, out _);
            }
        }));
    }

    private static readonly ConcurrentDictionary<string, byte> AutoAttempted = new(StringComparer.OrdinalIgnoreCase);

    internal static void ResetAutoAttempts() => AutoAttempted.Clear();

    internal static void EnsureBackgroundShopReplays(string journalPath, string runId, string character, JsonElement[] rawSteps, Action? onAnyCompleted = null)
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
            if (TryLoadValidCache(cachePath, character, out var cached) && Get(cached, "status").ToString() == "complete")
                continue;
            if (!AutoAttempted.TryAdd($"{cachePath}|{character}", 0))
                continue;

            _ = GetOrStartShopReplay(shopSave, character, cachePath).ContinueWith(t =>
            {
                if (t.IsFaulted && t.Exception != null)
                    Log.Warn($"SpireReview auto shop replay f{floorNum} skipped: {t.Exception.GetBaseException().Message}");
                else if (t.IsCompletedSuccessfully)
                    onAnyCompleted?.Invoke();
            }, TaskScheduler.Default);
        }
    }
    internal static void Open(Node host, Theme theme, string journalPath, string runId, string character, JsonElement[] steps, JsonElement[]? allRawSteps = null)
    {
        if (steps.Length == 0) return;
        var first = steps.FirstOrDefault(s => Get(s, "kind").ToString() == "Shop");
        if (first.ValueKind != JsonValueKind.Object) first = steps[0];
        var floorStr = Get(first, "floor").ToString();

        var (_, body, _) = ReviewTheme.CreateOverlay(
            host,
            $"第 {floorStr} 层 · 商店复盘",
            "开店货架对照与模型独立购物推演",
            new Vector2(1060, 680),
            theme,
            layerOrder: 105);

        RenderEmbedded(body, journalPath, runId, character, steps, allRawSteps);
    }

    internal static void RenderEmbedded(VBoxContainer body, string journalPath, string runId, string character, JsonElement[] steps, JsonElement[]? allRawSteps = null)
    {
        if (steps.Length == 0) return;
        var first = steps.FirstOrDefault(s => Get(s, "kind").ToString() == "Shop");
        if (first.ValueKind != JsonValueKind.Object) first = steps[0];
        var floorStr = Get(first, "floor").ToString();
        int floorNum = int.TryParse(floorStr, out int fVal) ? fVal : 0;

        // Top section: Opening shelf card
        var shelf = Get(first, "shopOpening");
        bool atEntry = shelf.ValueKind == JsonValueKind.Object;
        if (!atEntry) shelf = Get(first, "shopSnapshot");

        var shelfCard = ReviewTheme.MakeCard(padH: 12, padV: 8);
        body.AddChild(shelfCard);
        var shelfBox = new VBoxContainer();
        shelfBox.AddThemeConstantOverride("separation", 5);
        shelfCard.AddChild(shelfBox);

        if (shelf.ValueKind == JsonValueKind.Object)
        {
            var topRow = new HBoxContainer();
            topRow.AddThemeConstantOverride("separation", 10);
            shelfBox.AddChild(topRow);
            topRow.AddChild(ReviewTheme.MakeLabel(atEntry ? "开店货架快照" : "首次记录货架", 14, ReviewTheme.Gold));
            topRow.AddChild(ReviewTheme.MakePill($"{Get(shelf, "gold")} 金币", ReviewTheme.Gold, 12));

            var beltItems = Get(shelf, "belt").ValueKind == JsonValueKind.Object
                ? Get(shelf, "belt").EnumerateObject()
                    .Select(b => $"槽{int.Parse(b.Name) + 1}: {Loc("potions", b.Value + ".title", b.Value.ToString())}")
                    .ToArray()
                : [];
            string beltText = beltItems.Length > 0 ? string.Join(" · ", beltItems) : "空";
            topRow.AddChild(ReviewTheme.MakePill($"药水栏 ({Get(shelf, "capacity")} 格)：{beltText}", ReviewTheme.Aqua, 11));

            var shelfGrid = new HBoxContainer();
            shelfGrid.AddThemeConstantOverride("separation", 16);
            shelfBox.AddChild(shelfGrid);
            var shelfLeft = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            shelfLeft.AddThemeConstantOverride("separation", 4);
            var shelfRight = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            shelfRight.AddThemeConstantOverride("separation", 4);
            shelfGrid.AddChild(shelfLeft);
            shelfGrid.AddChild(shelfRight);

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
                row.AddThemeConstantOverride("separation", 6);
                (group.Key is "CHARACTER_CARD" or "COLORLESS_CARD" ? shelfLeft : shelfRight).AddChild(row);

                var catLbl = ReviewTheme.MakeLabel(category, 12, ReviewTheme.Muted);
                catLbl.CustomMinimumSize = new Vector2(46, 0);
                row.AddChild(catLbl);

                var flow = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                flow.AddThemeConstantOverride("h_separation", 5);
                flow.AddThemeConstantOverride("v_separation", 3);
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
                        11,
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

        string shopSegment = Get(first, "segment").ToString();
        string? shopSave = Recorder.FindArchivedShop(journalPath, runId, floorNum);
        string shopCachePath = Path.Combine(Path.GetDirectoryName(journalPath)!, "reports", $"shop-{runId}-f{floorNum}.json");

        JsonElement branch = Get(first, "shopBranch");
        if (TryLoadValidCache(shopCachePath, character, out var cachedBranch))
            branch = cachedBranch;

        bool initialEq = allRawSteps != null && IsFinalStateEquivalent(allRawSteps, shopSegment, floorNum, branch);

        void PopulateLeft(bool finalEq)
        {
            foreach (var ch in leftList.GetChildren()) { leftList.RemoveChild(ch); ch.QueueFree(); }
            foreach (var s in steps)
            {
                var actualRows = Items(Get(s, "actual", "rows"));
                string mine = Get(s, "actual", "status").ToString() is "confirmed" or "confirmed_selection"
                    ? string.Join("、", actualRows.Select(row => ActionText(s, row)))
                    : "未确认";
                string rec = ActionText(s, Get(s, "recommendedRow"));
                bool rawDiff = IsDisagreement(s);
                bool diff = rawDiff && !finalEq;
                bool orderEq = rawDiff && finalEq;
                bool same = IsAgreement(s);

                var itemCard = ReviewTheme.MakeCard(
                    ReviewTheme.CardInnerBg,
                    diff ? new Color(ReviewTheme.DisagreeRed.R, ReviewTheme.DisagreeRed.G, ReviewTheme.DisagreeRed.B, 0.45f)
                        : (same || orderEq) ? new Color(ReviewTheme.AgreeGreen.R, ReviewTheme.AgreeGreen.G, ReviewTheme.AgreeGreen.B, 0.35f)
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
                else if (orderEq) head.AddChild(ReviewTheme.MakePill("终态一致", ReviewTheme.AgreeGreen, 11));
                else if (same) head.AddChild(ReviewTheme.MakePill("一致", ReviewTheme.AgreeGreen, 11));
                itemBox.AddChild(head);

                itemBox.AddChild(ReviewTheme.MakeLabel($"当时模型首选：{rec}", 12, ReviewTheme.Muted, wrap: true));
                leftList.AddChild(itemCard);
            }
        }
        PopulateLeft(initialEq);

        void PopulateBranch(JsonElement activeBranch)
        {
            bool eq = allRawSteps != null && IsFinalStateEquivalent(allRawSteps, shopSegment, floorNum, activeBranch);
            PopulateLeft(eq);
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
                        eq
                            ? $"离店终态完全一致（金币/血量/遗物/药水/牌组） · 余额 {Get(simulated[^1], "gold")} 金"
                            : $"离店余额对比 · 我 {(remaining.Length > 0 ? remaining : "未确认")} 金 ／ 模型 {Get(simulated[^1], "gold")} 金",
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
                    _ = AttachTask(GetOrStartShopReplay(shopSave, character, shopCachePath));
                };
                rightList.AddChild(runBtn);
            }
        }

        PopulateBranch(branch);
    }
}
