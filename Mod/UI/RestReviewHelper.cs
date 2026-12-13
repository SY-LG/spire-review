using System.Collections.Concurrent;
using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Logging;
using static SpireReview.ReviewI18n;
using static SpireReview.StepFormatter;

namespace SpireReview;

internal static class RestReviewHelper
{
    private static readonly ConcurrentDictionary<string, Task<JsonElement>> activeRestRuns = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> autoAttempted = new(StringComparer.OrdinalIgnoreCase);

    internal static void ResetAutoAttempts() => autoAttempted.Clear();

    internal static string CachePath(string journalPath, string runId, int floor) =>
        Path.Combine(Path.GetDirectoryName(journalPath)!, "reports", $"rest-{runId}-f{floor}.json");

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
        activeRestRuns.TryGetValue(CachePath(journalPath, runId, floor), out var t) && !t.IsCompleted;

    private static bool IsProceedOnlyRestStep(JsonElement s)
    {
        var rows = Items(Get(s, "rows"));
        if (rows.Length == 0) return true;
        var actRows = Items(Get(s, "actual", "rows"));
        if (actRows.Length == 1 && actRows[0].TryGetInt32(out int ai) && (uint)ai < rows.Length &&
            Get(rows[ai], "verb").ToString() == "13")
            return true;
        return rows.All(r => Get(r, "verb").ToString() == "13");
    }

    internal static void EnsureBackgroundRestReplays(string journalPath, string runId, string character, JsonElement[] rawSteps, Action? onAnyCompleted = null)
    {
        string? reviewDir = Path.GetDirectoryName(journalPath);
        if (string.IsNullOrEmpty(reviewDir) || string.IsNullOrEmpty(runId)) return;

        var byFloor = new Dictionary<int, List<int>>();
        for (int i = 0; i < rawSteps.Length; i++)
        {
            string k = Get(rawSteps[i], "kind").ToString();
            if (k is not ("Rest" or "CardSelect")) continue;
            if (Get(rawSteps[i], "combat").ValueKind == JsonValueKind.Number && Get(rawSteps[i], "combat").GetInt32() > 0 && k == "CardSelect")
                continue;
            if (!int.TryParse(Get(rawSteps[i], "floor").ToString(), out int fl) || fl <= 0) continue;
            if (!byFloor.TryGetValue(fl, out var list)) byFloor[fl] = list = new();
            list.Add(i);
        }

        foreach (var (fl, idxs) in byFloor)
        {
            var restIdxs = idxs.Where(i => Get(rawSteps[i], "kind").ToString() == "Rest" && !IsProceedOnlyRestStep(rawSteps[i])).ToList();
            if (restIdxs.Count == 0) continue;
            bool hasAnyDiff = idxs.Any(i => IsDisagreement(rawSteps, i));
            if (!hasAnyDiff) continue;

            bool hasMultiTent = restIdxs.Count > 1 ||
                Items(Get(rawSteps[restIdxs[0]], "publicView", "relics")).Any(r =>
                {
                    string rid = r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : Get(r, "id").ToString();
                    return rid is "MINIATURE_TENT" or "TINY_TENT";
                });

            if (!hasMultiTent && restIdxs.Count == 1)
            {
                var rs = rawSteps[restIdxs[0]];
                var rows = Items(Get(rs, "rows"));
                var actRows = Items(Get(rs, "actual", "rows"));
                string actLbl = actRows.Length == 1 && actRows[0].TryGetInt32(out int ai) && (uint)ai < rows.Length
                    ? Get(rows[ai], "label").ToString() : "";
                string recLbl = Get(rs, "recommendedRow").TryGetInt32(out int ri) && (uint)ri < rows.Length
                    ? Get(rows[ri], "label").ToString() : "";
                // Skip when model chose Heal (nothing extra to reveal) or when both chose Smith (CardSelect already compares cards)
                if (recLbl.Equals("HEAL", StringComparison.OrdinalIgnoreCase)) continue;
                if (actLbl.Equals("SMITH", StringComparison.OrdinalIgnoreCase) &&
                    recLbl.Equals("SMITH", StringComparison.OrdinalIgnoreCase)) continue;
            }

            string? floorSave = Recorder.FindArchivedFloorSave(journalPath, runId, fl, postRoom: false);
            if (floorSave == null) continue;

            string cachePath = CachePath(journalPath, runId, fl);
            if (TryLoadValidCache(cachePath, character, out _)) continue;
            if (!autoAttempted.TryAdd($"{cachePath}|{character}", 0)) continue;

            _ = activeRestRuns.GetOrAdd(cachePath, key => Task.Run(() =>
            {
                try
                {
                    if (TryLoadValidCache(key, character, out var existing))
                        return existing;
                    return CombatReplayView.ExecuteRestReplay(floorSave, character, key);
                }
                finally
                {
                    activeRestRuns.TryRemove(key, out _);
                }
            })).ContinueWith(t =>
            {
                if (t.IsFaulted && t.Exception != null)
                    Log.Warn($"SpireReview auto rest replay f{fl} skipped: {t.Exception.GetBaseException().Message}");
                else if (t.IsCompletedSuccessfully)
                    onAnyCompleted?.Invoke();
            }, TaskScheduler.Default);
        }
    }

    internal static void AppendRestSimulationCard(VBoxContainer rightCol, string journalPath, string runId, string character, int floor)
    {
        if (floor <= 0 || string.IsNullOrEmpty(runId)) return;
        string cachePath = CachePath(journalPath, runId, floor);
        bool hasCache = TryLoadValidCache(cachePath, character, out var data);
        if (!hasCache && !IsRunning(journalPath, runId, floor)) return;

        var card = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, new Color(ReviewTheme.ModelPurple.R, ReviewTheme.ModelPurple.G, ReviewTheme.ModelPurple.B, 0.55f), 12, 10);
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 6);
        card.AddChild(box);
        box.AddChild(ReviewTheme.MakeLabel(T("模型火堆推演", "Model Campfire Simulation"), 14, ReviewTheme.ModelPurple));

        if (!hasCache)
        {
            box.AddChild(ReviewTheme.MakeLabel(T("正在后台推演模型火堆选择，稍后切换或重开即可查看...", "Simulating model campfire choices in background..."), 12, ReviewTheme.Muted, wrap: true));
            rightCol.AddChild(card);
            return;
        }

        var flow = new HFlowContainer();
        flow.AddThemeConstantOverride("h_separation", 6);
        flow.AddThemeConstantOverride("v_separation", 4);
        foreach (var act in Items(Get(data, "actions")))
        {
            string opt = Get(act, "option").ToString();
            if (opt == "PROCEED") continue;
            string optName = ItemName(opt);
            int hpDelta = Get(act, "hpDelta").ValueKind == JsonValueKind.Number ? Get(act, "hpDelta").GetInt32() : 0;
            var added = Items(Get(act, "deckAdded")).Select(Card).ToArray();
            var removed = Items(Get(act, "deckRemoved")).Select(Card).ToArray();
            string detail = optName;
            if (hpDelta > 0) detail += $" (+{hpDelta} HP)";
            if (opt.Equals("SMITH", StringComparison.OrdinalIgnoreCase) && added.Length > 0)
                detail += "：" + string.Join("、", added);
            else if (removed.Length > 0 && added.Length == 0)
                detail += "：-" + string.Join("、", removed);
            else if (added.Length > 0)
                detail += "：+" + string.Join("、", added);
            flow.AddChild(ReviewTheme.MakePill(detail, ReviewTheme.Cream, 12, ReviewTheme.PanelBg));
        }
        box.AddChild(flow);
        rightCol.AddChild(card);
    }
}
