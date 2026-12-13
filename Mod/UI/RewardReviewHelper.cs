using System.Collections.Concurrent;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using static SpireReview.ReviewI18n;
using static SpireReview.StepFormatter;

namespace SpireReview;

internal static class RewardReviewHelper
{
    private static readonly ConcurrentDictionary<string, Task<JsonElement>> activeRewardRuns = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> autoAttempted = new(StringComparer.OrdinalIgnoreCase);

    internal static void ResetAutoAttempts() => autoAttempted.Clear();

    internal static string CachePath(string journalPath, string runId, int floor) =>
        Path.Combine(Path.GetDirectoryName(journalPath)!, "reports", $"reward-{runId}-f{floor}.json");

    internal static string? FindPostCombatSave(string journalPath, string runId, int floor)
    {
        string? reviewDir = Path.GetDirectoryName(journalPath);
        if (string.IsNullOrEmpty(reviewDir) || string.IsNullOrEmpty(runId) || floor <= 0) return null;
        string exact = Path.Combine(reviewDir, "saves", runId, $"floor{floor}.post.run.json");
        return File.Exists(exact) ? exact : null;
    }

    internal static bool TryLoadValidCache(string cachePath, string character, out JsonElement data)
    {
        data = default;
        if (!File.Exists(cachePath)) return false;
        try
        {
            using var fs = new FileStream(cachePath, FileMode.Open, System.IO.FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            if (!CombatReplayView.MatchesCurrentModel(doc.RootElement, character)) return false;
            if (Get(doc.RootElement, "status").ToString() != "completed") return false;
            data = doc.RootElement.Clone();
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsRunning(string journalPath, string runId, int floor) =>
        activeRewardRuns.TryGetValue(CachePath(journalPath, runId, floor), out var t) && !t.IsCompleted;

    internal static void EnsureBackgroundRewardReplays(string journalPath, string runId, string character, JsonElement[] rawSteps, Action? onAnyCompleted = null)
    {
        string? reviewDir = Path.GetDirectoryName(journalPath);
        if (string.IsNullOrEmpty(reviewDir) || string.IsNullOrEmpty(runId)) return;

        var byFloor = new Dictionary<int, List<int>>();
        for (int i = 0; i < rawSteps.Length; i++)
        {
            string k = Get(rawSteps[i], "kind").ToString();
            if (k is not ("Reward" or "CardReward")) continue;
            if (!int.TryParse(Get(rawSteps[i], "floor").ToString(), out int fl) || fl <= 0) continue;
            if (!byFloor.TryGetValue(fl, out var list)) byFloor[fl] = list = new();
            list.Add(i);
        }

        foreach (var (fl, idxs) in byFloor)
        {
            // Simulate whenever claim order can matter (2+ non-gold rewards after AutoGold, or gold + non-gold where gold wasn't claimed first)
            string? postSave = FindPostCombatSave(journalPath, runId, fl);
            if (postSave == null) continue;
            if (!NeedsOrderSimulation(rawSteps, idxs)) continue;

            string cachePath = CachePath(journalPath, runId, fl);
            if (TryLoadValidCache(cachePath, character, out _)) continue;
            if (!autoAttempted.TryAdd($"{cachePath}|{character}", 0)) continue;

            _ = activeRewardRuns.GetOrAdd(cachePath, key => Task.Run(() =>
            {
                try
                {
                    if (TryLoadValidCache(key, character, out var existing))
                        return existing;
                    return CombatReplayView.ExecuteRewardReplay(postSave, character, key);
                }
                finally
                {
                    activeRewardRuns.TryRemove(key, out _);
                }
            })).ContinueWith(t =>
            {
                if (t.IsFaulted && t.Exception != null)
                    Log.Warn($"SpireReview auto reward replay f{fl} skipped: {t.Exception.GetBaseException().Message}");
                else if (t.IsCompletedSuccessfully)
                    onAnyCompleted?.Invoke();
            }, TaskScheduler.Default);
        }
    }

    private static bool NeedsOrderSimulation(JsonElement[] rawSteps, List<int> idxs)
    {
        int firstRewIdx = idxs.FirstOrDefault(i => Get(rawSteps[i], "kind").ToString() == "Reward", -1);
        if (firstRewIdx < 0) return false;
        var rewards = Items(Get(rawSteps[firstRewIdx], "publicView", "rewards"));
        int nonGold = 0, gold = 0;
        foreach (var r in rewards)
        {
            if (Get(r, "type").ToString() == "Gold") gold++;
            else nonGold++;
        }
        // Multiple non-gold rewards always have claim-order sensitivity (e.g. Relic/Potion/Card)
        if (nonGold >= 2) return true;
        // If Gold + 1 non-gold reward, order matters when the player did not claim Gold first
        if (nonGold == 1 && gold >= 1)
        {
            var rows = Items(Get(rawSteps[firstRewIdx], "rows"));
            var chosen = Items(Get(rawSteps[firstRewIdx], "actual", "rows"));
            string firstChosen = chosen.Length == 1 && chosen[0].TryGetInt32(out int ci) && (uint)ci < rows.Length
                ? Get(rows[ci], "label").ToString() : "";
            if (firstChosen != "GoldReward") return true;
        }
        return false;
    }

    internal static (List<(string Segment, int Floor)> Equivalent, List<(string Segment, int Floor)> Different) ComputeRewardOutcomes(
        string journalPath, string runId, string character, JsonElement[] rawSteps)
    {
        var eq = new List<(string, int)>();
        var diff = new List<(string, int)>();
        if (string.IsNullOrEmpty(runId)) return (eq, diff);

        var seen = new HashSet<(string, int)>();
        for (int i = 0; i < rawSteps.Length; i++)
        {
            if (Get(rawSteps[i], "kind").ToString() is not ("Reward" or "CardReward")) continue;
            string seg = Get(rawSteps[i], "segment").ToString();
            if (!int.TryParse(Get(rawSteps[i], "floor").ToString(), out int fl) || fl <= 0) continue;
            if (!seen.Add((seg, fl))) continue;

            string cachePath = CachePath(journalPath, runId, fl);
            if (TryLoadValidCache(cachePath, character, out var modelData))
            {
                bool? outcome = IsFinalOutcomeEquivalent(rawSteps, seg, fl, modelData);
                if (outcome == true)
                    eq.Add((seg, fl));
                else if (outcome == false)
                    diff.Add((seg, fl));
            }
        }
        return (eq, diff);
    }

    internal static bool? IsFinalOutcomeEquivalent(JsonElement[] rawSteps, string seg, int floor, JsonElement modelData)
    {
        int firstIdx = -1, lastIdx = -1;
        for (int i = 0; i < rawSteps.Length; i++)
        {
            if (Get(rawSteps[i], "segment").ToString() != seg) continue;
            if (!int.TryParse(Get(rawSteps[i], "floor").ToString(), out int fl) || fl != floor) continue;
            if (Get(rawSteps[i], "kind").ToString() is "Reward" or "CardReward")
            {
                if (firstIdx < 0) firstIdx = i;
                lastIdx = i;
            }
        }
        if (firstIdx < 0 || lastIdx < 0) return null;

        // First non-reward step after rewards on the same floor and segment (typically Map on the same floor)
        int postIdx = -1;
        for (int i = lastIdx + 1; i < rawSteps.Length; i++)
        {
            if (Get(rawSteps[i], "segment").ToString() != seg) break;
            if (int.TryParse(Get(rawSteps[i], "floor").ToString(), out int stepFl) && stepFl != floor) break;
            if (Items(Get(rawSteps[i], "publicView", "deck")).Length > 0)
            {
                postIdx = i;
                break;
            }
        }
        if (postIdx < 0) return null;

        var preView = Get(rawSteps[firstIdx], "publicView");
        var postView = Get(rawSteps[postIdx], "publicView");

        // 1. Gold
        if (Get(postView, "gold").ValueKind != JsonValueKind.Number ||
            Get(modelData, "finalGold").ValueKind != JsonValueKind.Number ||
            Get(postView, "gold").GetInt32() != Get(modelData, "finalGold").GetInt32())
            return false;

        // 1b. HP & MaxHP (e.g. Strawberry/Pear/Mango or healing rewards)
        if (Get(postView, "hp").ValueKind == JsonValueKind.Number &&
            Get(modelData, "finalHp").ValueKind == JsonValueKind.Number &&
            Get(postView, "hp").GetInt32() != Get(modelData, "finalHp").GetInt32())
            return false;
        if (Get(postView, "maxHp").ValueKind == JsonValueKind.Number &&
            Get(modelData, "finalMaxHp").ValueKind == JsonValueKind.Number &&
            Get(postView, "maxHp").GetInt32() != Get(modelData, "finalMaxHp").GetInt32())
            return false;

        // 2. Relics (sorted IDs)
        static string[] SortedIds(JsonElement arr) =>
            Items(arr).Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : Get(x, "id").ToString())
                .Where(s => s.Length > 0).OrderBy(s => s, StringComparer.Ordinal).ToArray();
        if (!SortedIds(Get(postView, "relics")).SequenceEqual(SortedIds(Get(modelData, "relics")), StringComparer.Ordinal))
            return false;

        // 3. Potions (sorted non-empty IDs)
        if (!SortedIds(Get(postView, "potions")).SequenceEqual(SortedIds(Get(modelData, "potions")), StringComparer.Ordinal))
            return false;

        // 4. Deck delta (added & removed cards)
        static Dictionary<(string Card, int Level), int> CountViewDeck(JsonElement arr)
        {
            var map = new Dictionary<(string, int), int>();
            foreach (var x in Items(arr))
            {
                string cid = Get(x, "card").ToString();
                int lvl = Get(x, "level").ValueKind == JsonValueKind.Number ? Get(x, "level").GetInt32() : 0;
                int cnt = Get(x, "count").ValueKind == JsonValueKind.Number ? Get(x, "count").GetInt32() : 1;
                if (string.IsNullOrEmpty(cid) || cnt <= 0) continue;
                var k = (cid, lvl);
                map[k] = map.TryGetValue(k, out int n) ? n + cnt : cnt;
            }
            return map;
        }
        static Dictionary<(string Card, int Level), int> CountListDeck(JsonElement arr)
        {
            var map = new Dictionary<(string, int), int>();
            foreach (var x in Items(arr))
            {
                string cid = Get(x, "card").ToString();
                int lvl = Get(x, "level").ValueKind == JsonValueKind.Number ? Get(x, "level").GetInt32() : 0;
                if (string.IsNullOrEmpty(cid)) continue;
                var k = (cid, lvl);
                map[k] = map.TryGetValue(k, out int n) ? n + 1 : 1;
            }
            return map;
        }

        var preMap = CountViewDeck(Get(preView, "deck"));
        var postMap = CountViewDeck(Get(postView, "deck"));
        var pAdded = new Dictionary<(string, int), int>();
        var pRemoved = new Dictionary<(string, int), int>();
        foreach (var kv in postMap)
        {
            int diff = kv.Value - (preMap.TryGetValue(kv.Key, out int n) ? n : 0);
            if (diff > 0) pAdded[kv.Key] = diff;
        }
        foreach (var kv in preMap)
        {
            int diff = kv.Value - (postMap.TryGetValue(kv.Key, out int n) ? n : 0);
            if (diff > 0) pRemoved[kv.Key] = diff;
        }

        var mAdded = CountListDeck(Get(modelData, "deckAdded"));
        var mRemoved = CountListDeck(Get(modelData, "deckRemoved"));
        static bool DictEq(Dictionary<(string, int), int> a, Dictionary<(string, int), int> b) =>
            a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out int v) && v == kv.Value);

        return DictEq(pAdded, mAdded) && DictEq(pRemoved, mRemoved);
    }

    internal static void AppendRewardSimulationCard(VBoxContainer rightCol, string journalPath, string runId,
        string character, string seg, int floor, JsonElement[] rawSteps)
    {
        if (floor <= 0 || string.IsNullOrEmpty(runId)) return;
        string cachePath = CachePath(journalPath, runId, floor);
        bool hasCache = TryLoadValidCache(cachePath, character, out var data);
        if (!hasCache && !IsRunning(journalPath, runId, floor)) return;

        var card = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, new Color(ReviewTheme.ModelPurple.R, ReviewTheme.ModelPurple.G, ReviewTheme.ModelPurple.B, 0.55f), 12, 10);
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 6);
        card.AddChild(box);

        var head = new HBoxContainer();
        head.AddThemeConstantOverride("separation", 8);
        head.AddChild(ReviewTheme.MakeLabel(T("模型战后奖励推演", "Model Post-Combat Reward Simulation"), 14, ReviewTheme.ModelPurple));
        if (hasCache)
        {
            bool? eq = IsFinalOutcomeEquivalent(rawSteps, seg, floor, data);
            if (eq.HasValue)
            {
                head.AddChild(ReviewTheme.MakePill(
                    eq.Value ? T("最终结果一致", "Outcome Equivalent") : T("最终结果存在差异", "Outcome Differs"),
                    eq.Value ? ReviewTheme.AgreeGreen : ReviewTheme.DisagreeRed, 11));
            }
        }
        box.AddChild(head);

        if (!hasCache)
        {
            box.AddChild(ReviewTheme.MakeLabel(T("正在后台推演模型战后奖励领取顺序与最终结果...", "Simulating model reward sequence in background..."), 12, ReviewTheme.Muted, wrap: true));
            rightCol.AddChild(card);
            return;
        }

        var flow = new HFlowContainer();
        flow.AddThemeConstantOverride("h_separation", 6);
        flow.AddThemeConstantOverride("v_separation", 4);
        foreach (var act in Items(Get(data, "actions")))
        {
            string kind = Get(act, "kind").ToString();
            if (kind == "proceed") continue;
            string txt = kind switch
            {
                "gold" => T($"金币 +{Get(act, "amount")}{(Get(act, "autoGold").ValueKind == JsonValueKind.True ? "（自动）" : "")}",
                            $"Gold +{Get(act, "amount")}{(Get(act, "autoGold").ValueKind == JsonValueKind.True ? " (Auto)" : "")}"),
                "relic" => T("遗物：", "Relic: ") + RelicTitle(Get(act, "item").ToString()),
                "potion" => T("药水：", "Potion: ") + Loc("potions", Get(act, "item") + ".title", Get(act, "item").ToString()),
                "discard_potion" => T("丢药：", "Discard: ") + Loc("potions", Get(act, "item") + ".title", Get(act, "item").ToString()),
                "card" => T("选卡：", "Pick: ") + string.Join("、", Items(Get(act, "cards")).Select(Card)),
                "card_skip" => T("跳过卡牌奖励", "Skip Card"),
                _ => kind
            };
            flow.AddChild(ReviewTheme.MakePill(txt, ReviewTheme.Cream, 12, ReviewTheme.PanelBg));
        }
        box.AddChild(flow);
        rightCol.AddChild(card);
    }
}
