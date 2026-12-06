using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.RunHistoryScreen;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using static SpireReview.StepFormatter;

namespace SpireReview;

public static partial class Recorder
{
    internal static string RunIdentity(long start, string character, string seed) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{start}|{character}|{seed}")));

    private const string HistoryPanel = "SpireReviewPanel";

    [HarmonyPatch(typeof(NRunHistory), "RefreshAndSelectRun")]
    private static class RemovePreviousReview
    {
        static void Prefix(NRunHistory __instance)
        {
            if (__instance.GetNodeOrNull<Control>(HistoryPanel) is { } old)
            {
                old.GetParent().RemoveChild(old);
                old.QueueFree();
            }
        }
    }

    [HarmonyPatch(typeof(NRunHistory), "DisplayRun")]
    private static class HistoryEntry
    {
        static void Postfix(NRunHistory __instance, RunHistory history)
        {
            if (history.Players.Count != 1 || __instance.GetNodeOrNull<Control>("ShareButton") is not { } share) return;
            var button = GD.Load<PackedScene>("res://scenes/ui/share_button.tscn").Instantiate<NShareButton>();
            button.Name = HistoryPanel;
            __instance.AddChild(button);
            button.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomRight);
            button.OffsetRight = share.OffsetLeft - 12;
            button.OffsetLeft = button.OffsetRight - Math.Max(share.Size.X, 180);
            button.OffsetTop = share.OffsetTop;
            button.OffsetBottom = share.OffsetBottom;
            button.GetNode<Control>("LabelContainer/HBoxContainer/Icon").Hide();
            button.GetNode<MegaLabel>("%Label").SetTextAutoSize(ReviewI18n.T("赛后复盘", "Review"));
            var btnImg = button.GetNode<Control>("ButtonImage");
            var lblBox = button.GetNode<Control>("LabelContainer");
            var idleBg = new Color("000000C0");
            var hoverBg = new Color("7B1B15");
            var idleLbl = new Color("FFF6E2D8");
            btnImg.Modulate = idleBg;
            lblBox.Modulate = idleLbl;
            button.Connect(Control.SignalName.MouseEntered, Callable.From(() => { btnImg.Modulate = hoverBg; lblBox.Modulate = Colors.White; }));
            button.Connect(Control.SignalName.MouseExited, Callable.From(() => { btnImg.Modulate = idleBg; lblBox.Modulate = idleLbl; }));
            button.Enable();
            var character = history.Players[0].Character.Entry;
            var folder = Path.Combine(ProjectSettings.GlobalizePath(UserDataPathProvider.GetProfileScopedBasePath(
                SaveManager.Instance.CurrentProfileId)), "spire-review");
            string id = RunIdentity(history.StartTime, character, history.Seed);
            var actAncients = history.MapPointHistory.Select(actPoints =>
                actPoints.FirstOrDefault(p => p.MapPointType == MegaCrit.Sts2.Core.Map.MapPointType.Ancient)
                    ?.Rooms.FirstOrDefault()?.ModelId?.Entry).ToArray();
            var actBosses = history.MapPointHistory.Select(actPoints =>
                actPoints.FirstOrDefault(p => p.MapPointType == MegaCrit.Sts2.Core.Map.MapPointType.Boss)
                    ?.Rooms.FirstOrDefault()?.ModelId?.Entry).ToArray();
            var reader = new HistoryReader(__instance, button, Path.Combine(folder, $"{history.StartTime}-{id}.review.jsonl"), id, character,
                history.MapPointHistory.Sum(act => act.Count),
                history.WasAbandoned ? ReviewI18n.T("放弃", "Abandoned") : history.Win ? ReviewI18n.T("胜利", "Victory") : ReviewI18n.T("落败", "Defeat"),
                history.Acts.ToArray(), actAncients, actBosses);
            button.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ => reader.Open()));
        }
    }
}

internal sealed class HistoryReader(Node screen, NButton button, string journal, string id, string character, int finalFloor, string outcome, MegaCrit.Sts2.Core.Models.ModelId[] acts, string?[] actAncients, string?[] actBosses)
{
    private CanvasLayer? overlay;
    private VBoxContainer? body;
    private Label? statusLabel;
    private Theme? theme;
    private JsonElement? cachedReport;
    private bool loading;

    // Accessed on the Godot main thread. Reopening the history screen can reuse an active job.
    private static readonly Dictionary<string, Task<JsonElement>> active = new();

    internal async void Open()
    {
        if (overlay != null && GodotObject.IsInstanceValid(overlay))
            return;

        theme ??= ReviewTheme.Create(ReviewTheme.FindGameFont(screen));
        if (ReviewConfig.Current.WarmupMode == WorkerWarmupMode.OnReviewOpen)
            CombatReplayView.Warmup(character);
        var (layer, container, _) = ReviewTheme.CreateOverlay(
            screen,
            ReviewI18n.T($"赛后复盘 · {CharacterName(character)}", $"Post-Game Review · {CharacterName(character)}"),
            ReviewI18n.T($"末层 {finalFloor} · {outcome}", $"Floor {finalFloor} · {outcome}"),
            new Vector2(1160, 740),
            theme,
            layerOrder: 100,
            onClose: () => { overlay = null; body = null; statusLabel = null; });
        overlay = layer;
        body = container;

        if (cachedReport is { } ready)
        {
            RenderReport(ready);
            return;
        }

        if (!File.Exists(journal))
        {
            ShowStatus("本局没有找到逐步记录。", ReviewTheme.Muted);
            return;
        }

        ShowStatus("正在查找本局的模型复盘报告，首次分析可能需要 1~3 分钟...", ReviewTheme.Gold);
        if (loading) return;
        loading = true;

        if (!active.TryGetValue(journal, out var job))
            active[journal] = job = Task.Run(ResolveReport);
        try
        {
            var report = await job;
            cachedReport = report;
            if (!GodotObject.IsInstanceValid(button) || !button.IsInsideTree()) return;
            if (overlay != null && GodotObject.IsInstanceValid(overlay))
                RenderReport(report);
        }
        catch (Exception e)
        {
            if (statusLabel != null && GodotObject.IsInstanceValid(statusLabel))
            {
                statusLabel.Text = "复盘未能打开 · " + e.Message;
                statusLabel.AddThemeColorOverride("font_color", ReviewTheme.DisagreeRed);
            }
        }
        finally
        {
            loading = false;
            if (active.TryGetValue(journal, out var pending) && ReferenceEquals(pending, job))
                active.Remove(journal);
        }
    }

    private void ShowStatus(string text, Color color)
    {
        if (body == null) return;
        ClearChildren(body);
        var card = ReviewTheme.MakeCard(padH: 20, padV: 24);
        statusLabel = ReviewTheme.MakeLabel(text, 16, color, wrap: true);
        card.AddChild(statusLabel);
        body.AddChild(card);
    }

    private async Task<JsonElement> ResolveReport()
    {
        var env = EnvironmentResolver.Resolve();
        if (string.IsNullOrEmpty(env.PythonPath))
            throw new InvalidDataException(ReviewI18n.T("未找到 Python 环境，请在 Mod 设置中配置路径或安装 SpireAdvisor。", "Python not found. Configure path in Mod Settings or install SpireAdvisor."));
        if (string.IsNullOrEmpty(env.ModelsDir))
            throw new InvalidDataException(ReviewI18n.T("未找到模型权重目录，请在 Mod 设置中配置或安装 SpireAdvisor。", "Checkpoints folder not found. Configure in Mod Settings or install SpireAdvisor."));
        var info = new ProcessStartInfo(env.PythonPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        info.Environment["PYTHONUTF8"] = "1";
        info.ArgumentList.Add(env.ResolverScript);
        info.ArgumentList.Add(journal);
        info.ArgumentList.Add(env.ModelsDir);
        using var process = Process.Start(info) ?? throw new IOException("无法启动本地分析器");
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidDataException((await errors).Trim().Split('\n').TakeLast(3).Aggregate("", (s, l) => s + l + " "));
        return ReadReport((await output).Trim(), id, character);
    }

    internal static JsonElement ReadReport(string file, string id, string character)
    {
        using var stream = File.OpenRead(file);
        using var doc = JsonDocument.Parse(stream);
        var root = doc.RootElement;
        if (Get(root, "runId").ToString() != id || Get(root, "character").ToString() != character)
            throw new InvalidDataException("这份报告与当前战绩不匹配。");
        if (Get(root, "mode").ToString() != "inference" || Get(root, "steps").ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("请选择已完成模型分析的 JSON 报告。");
        return root.Clone();
    }

    // Preserved for Tests/Program.cs compatibility
    internal static JsonElement Get(JsonElement value, params string[] keys) => StepFormatter.Get(value, keys);

    private static void ClearChildren(Node node)
    {
        foreach (var child in node.GetChildren())
        {
            node.RemoveChild(child);
            child.QueueFree();
        }
    }

    private void RenderReport(JsonElement report)
    {
        if (body == null) return;
        ClearChildren(body);
        var steps = report.GetProperty("steps").EnumerateArray()
            .Where(s => Get(s, "actual", "status").ToString() != "room_declined")
            .ToArray();
        if (steps.Length == 0)
        {
            ShowStatus("没有可浏览的步骤。", ReviewTheme.Muted);
            return;
        }

        // Top summary strip
        int agrees = steps.Count(IsAgreement);
        int diffs = steps.Count(IsDisagreement);
        int compared = agrees + diffs;
        string modelFile = Get(report, "model", "file").ToString();

        var summaryRow = new HBoxContainer();
        summaryRow.AddThemeConstantOverride("separation", 10);
        body.AddChild(summaryRow);
        summaryRow.AddChild(ReviewTheme.MakePill($"共 {steps.Length} 步", ReviewTheme.Cream, 12, ReviewTheme.CardInnerBg));
        if (compared > 0)
        {
            summaryRow.AddChild(ReviewTheme.MakePill($"一致率 {(double)agrees / compared:P1} ({agrees}/{compared})", ReviewTheme.AgreeGreen, 12));
            summaryRow.AddChild(ReviewTheme.MakePill($"分歧 {diffs} 处", diffs > 0 ? ReviewTheme.DisagreeRed : ReviewTheme.Muted, 12));
        }
        var modelLbl = ReviewTheme.MakeLabel(modelFile, 12, ReviewTheme.Subtle);
        modelLbl.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        modelLbl.HorizontalAlignment = HorizontalAlignment.Right;
        summaryRow.AddChild(modelLbl);

        // Floor win-rate trend card
        var trendHolder = new VBoxContainer();
        body.AddChild(trendHolder);

        // Navigation toolbar card
        var navCard = ReviewTheme.MakeCard(padH: 12, padV: 8);
        body.AddChild(navCard);
        var nav = new HBoxContainer();
        nav.AddThemeConstantOverride("separation", 8);
        navCard.AddChild(nav);

        var floors = new OptionButton { CustomMinimumSize = new Vector2(104, 0) };
        var phase = new OptionButton { CustomMinimumSize = new Vector2(106, 0) };
        var picker = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true };
        var previous = new Button { Text = "◀ 上一步" };
        var next = new Button { Text = "下一步 ▶" };
        var prevDiff = ReviewTheme.MakeAccentButton("◀ 上一分歧", ReviewTheme.DisagreeRed);
        var nextDiff = ReviewTheme.MakeAccentButton("下一分歧 ▶", ReviewTheme.DisagreeRed);
        var mapButton = ReviewTheme.MakeAccentButton(ReviewI18n.T("查看当时地图", "View Map"), ReviewTheme.Gold);
        var shopButton = ReviewTheme.MakeAccentButton(ReviewI18n.T("商店复盘", "Shop Review"), ReviewTheme.Aqua);
        var replayButton = ReviewTheme.MakeAccentButton(ReviewI18n.T("模型重打本场", "Model Replay"), ReviewTheme.ModelPurple);

        foreach (var ctrl in new Control[] { floors, phase, picker, previous, next, prevDiff, nextDiff, mapButton, shopButton, replayButton })
            nav.AddChild(ctrl);

        // Main two-column detail area
        var split = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        split.AddThemeConstantOverride("separation", 14);
        body.AddChild(split);

        var leftCard = ReviewTheme.MakeCard(padH: 14, padV: 12);
        leftCard.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        leftCard.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        split.AddChild(leftCard);
        var leftScroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        leftCard.AddChild(leftScroll);
        var leftCol = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        leftCol.AddThemeConstantOverride("separation", 10);
        leftScroll.AddChild(leftCol);

        var rightCard = ReviewTheme.MakeCard(padH: 14, padV: 12);
        rightCard.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        rightCard.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        split.AddChild(rightCard);
        var rightScroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        rightCard.AddChild(rightScroll);
        var rightCol = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        rightCol.AddThemeConstantOverride("separation", 10);
        rightScroll.AddChild(rightCol);

        var phases = Phases(steps);
        var floorKeys = steps.Select(s => Get(s, "floor").ToString()).Distinct().ToList();
        foreach (var key in floorKeys)
            floors.AddItem(key.Length == 0 ? "楼层未知" : $"第 {key} 层");

        int[] diffIndexes = Enumerable.Range(0, steps.Length).Where(i => IsDisagreement(steps[i])).ToArray();
        int current = -1;
        Action<int>? focusFloor = null;

        void Select(int i)
        {
            if (i < 0 || i >= steps.Length) return;
            var s = steps[i];
            var floor = Get(s, "floor").ToString();

            if (current < 0 || Get(steps[current], "floor").ToString() != floor)
            {
                floors.Select(floorKeys.IndexOf(floor));
                phase.Clear();
                var seen = new HashSet<string>();
                for (int j = 0; j < steps.Length; j++)
                    if (Get(steps[j], "floor").ToString() == floor && seen.Add(phases[j]))
                        phase.AddItem(phases[j], j);
            }

            if (current < 0 || Get(steps[current], "floor").ToString() != floor || phases[current] != phases[i])
            {
                phase.Select(Array.FindIndex(Enumerable.Range(0, phase.ItemCount).Select(k => phase.GetItemText(k)).ToArray(), x => x == phases[i]));
                picker.Clear();
                for (int j = 0; j < steps.Length; j++)
                {
                    var e = steps[j];
                    if (Get(e, "floor").ToString() != floor || phases[j] != phases[i]) continue;
                    var turn = Get(e, "turn").ToString();
                    var battle = Get(e, "combat").ToString();
                    string location = phases[j] == "战斗过程" && turn.Length > 0 ? $" · 战{battle} 回合{turn}" : "";
                    string mark = IsDisagreement(e) ? " [分歧]" : "";
                    picker.AddItem($"#{j + 1} {Kind(e)}{location}{mark}", j);
                }
            }

            current = i;
            focusFloor?.Invoke(int.TryParse(floor, out int n) ? n : -1);
            picker.Select(picker.GetItemIndex(i));
            previous.Disabled = i == 0;
            next.Disabled = i + 1 == steps.Length;
            prevDiff.Disabled = !diffIndexes.Any(d => d < i);
            nextDiff.Disabled = !diffIndexes.Any(d => d > i);

            shopButton.Visible = phases[i] == ReviewI18n.T("商店", "Shop");
            bool isCombatPhase = phases[i] == ReviewI18n.T("战斗过程", "Combat");
            replayButton.Visible = isCombatPhase;
            if (isCombatPhase)
            {
                int fl = int.TryParse(floor, out int fVal) ? fVal : 0;
                int cb = Get(s, "combat").ValueKind == JsonValueKind.Number ? Get(s, "combat").GetInt32() : 0;
                bool hasMcr = Recorder.FindArchivedReplay(journal, id, fl, cb) != null;
                replayButton.Disabled = !hasMcr;
                replayButton.Text = hasMcr
                    ? ReviewI18n.T("模型重打本场", "Model Replay")
                    : ReviewI18n.T("无本场录像", "No Replay");
            }
            mapButton.Visible = Get(s, "kind").ToString() == "Map";
            var nodes = Get(s, "mapSnapshot", "nodes");
            mapButton.Disabled = nodes.ValueKind != JsonValueKind.Array || nodes.GetArrayLength() == 0;
            mapButton.Text = mapButton.Disabled ? "无地图快照" : "查看当时地图";

            RenderStepDetail(steps, i, leftCol, rightCol);
        }

        shopButton.Pressed += () =>
        {
            if (current < 0) return;
            var shopSteps = steps.Where((s, idx) =>
                phases[idx] == "商店" &&
                Get(s, "floor").ToString() == Get(steps[current], "floor").ToString() &&
                Get(s, "segment").ToString() == Get(steps[current], "segment").ToString()).ToArray();
            ShopReviewView.Open(screen, theme!, journal, id, character, shopSteps);
        };

        replayButton.Pressed += () =>
        {
            if (current < 0) return;
            var cur = steps[current];
            int fl = Get(cur, "floor").ValueKind == JsonValueKind.Number ? Get(cur, "floor").GetInt32() : 0;
            int cb = Get(cur, "combat").ValueKind == JsonValueKind.Number ? Get(cur, "combat").GetInt32() : 0;
            int focusTurn = Get(cur, "turn").ValueKind == JsonValueKind.Number ? Get(cur, "turn").GetInt32() : 1;
            string? mcr = Recorder.FindArchivedReplay(journal, id, fl, cb);
            if (mcr == null) return;
            var combatSteps = steps.Where(st =>
                Get(st, "segment").ToString() == Get(cur, "segment").ToString() &&
                Get(st, "floor").ToString() == Get(cur, "floor").ToString() &&
                Get(st, "combat").ToString() == Get(cur, "combat").ToString() &&
                Get(st, "kind").ToString() is "Combat" or "CardSelect").ToArray();
            CombatReplayView.Open(screen, theme!, journal, id, character, fl, cb, mcr, combatSteps, focusTurn);
        };

        mapButton.Pressed += () =>
        {
            if (current < 0) return;
            var step = steps[current];
            var actual = Items(Get(step, "actual", "rows"));
            HistoryMap.Open(screen, theme!, step, acts, actAncients, actBosses,
                actual.Length == 1 ? ActionText(step, actual[0]) : ReviewI18n.T("未确认", "Unconfirmed"),
                ActionText(step, Get(step, "recommendedRow")));
        };

        focusFloor = FloorTrend.Add(trendHolder, FloorTrend.Read(steps, finalFloor), outcome, Select);
        floors.ItemSelected += f => Select(Array.FindIndex(steps, s => Get(s, "floor").ToString() == floorKeys[(int)f]));
        phase.ItemSelected += idx => Select(phase.GetItemId((int)idx));
        picker.ItemSelected += idx => Select(picker.GetItemId((int)idx));
        previous.Pressed += () => Select(current - 1);
        next.Pressed += () => Select(current + 1);
        prevDiff.Pressed += () =>
        {
            int target = diffIndexes.LastOrDefault(d => d < current, -1);
            if (target >= 0) Select(target);
        };
        nextDiff.Pressed += () =>
        {
            int target = diffIndexes.FirstOrDefault(d => d > current, -1);
            if (target >= 0) Select(target);
        };

        Select(0);
    }

    private static void RenderStepDetail(JsonElement[] allSteps, int stepIndex, VBoxContainer leftCol, VBoxContainer rightCol)
    {
        var s = allSteps[stepIndex];
        ClearChildren(leftCol);
        ClearChildren(rightCol);

        var actual = Get(s, "actual");
        var actualRows = Items(Get(actual, "rows"));
        var playerRowSet = new HashSet<int>();
        foreach (var r in actualRows)
            if (r.ValueKind == JsonValueKind.Number && r.TryGetInt32(out int idx))
                playerRowSet.Add(idx);

        var best = Get(s, "recommendedRow");
        int bestRow = best.ValueKind == JsonValueKind.Number && best.TryGetInt32(out int b) ? b : -1;

        // ===== LEFT COLUMN: PUBLIC STATE =====
        var leftHead = new HBoxContainer();
        leftHead.AddThemeConstantOverride("separation", 8);
        leftCol.AddChild(leftHead);
        leftHead.AddChild(ReviewTheme.MakeLabel("当时局面", 16, ReviewTheme.Gold));

        if (Get(s, "estimatedPwin") is { ValueKind: JsonValueKind.Number } pwin && pwin.TryGetDouble(out double pv))
            leftHead.AddChild(ReviewTheme.MakePill($"局面胜率 {pv:P1}", ReviewTheme.Aqua, 12));
        if (Get(s, "observationSource").ToString() == "verified_combat_replay")
            leftHead.AddChild(ReviewTheme.MakePill("战斗录像还原", ReviewTheme.ModelPurple, 12));

        var view = Get(s, "publicView");
        var statsFlow = new HFlowContainer();
        statsFlow.AddThemeConstantOverride("h_separation", 8);
        statsFlow.AddThemeConstantOverride("v_separation", 6);
        leftCol.AddChild(statsFlow);

        if (Get(view, "energy").ValueKind == JsonValueKind.Number)
            statsFlow.AddChild(ReviewTheme.MakePill($"能量 {Get(view, "energy")}", ReviewTheme.EnergyOrange, 13));
        if (Get(view, "hp").ValueKind == JsonValueKind.Number)
        {
            var maxHp = Get(view, "maxHp");
            string hpText = maxHp.ValueKind == JsonValueKind.Number ? $"生命 {Get(view, "hp")}/{maxHp}" : $"生命 {Get(view, "hp")}";
            statsFlow.AddChild(ReviewTheme.MakePill(hpText, ReviewTheme.HpRed, 13));
        }
        if (Get(view, "block").ValueKind == JsonValueKind.Number)
            statsFlow.AddChild(ReviewTheme.MakePill($"格挡 {Get(view, "block")}", ReviewTheme.BlockBlue, 13));
        if (Get(view, "gold").ValueKind == JsonValueKind.Number)
            statsFlow.AddChild(ReviewTheme.MakePill($"金币 {Get(view, "gold")}", ReviewTheme.Gold, 13));
        if (Get(view, "stars").ValueKind == JsonValueKind.Number && Get(view, "stars").GetInt32() > 0)
            statsFlow.AddChild(ReviewTheme.MakePill(ReviewI18n.T($"星辰 ★{Get(view, "stars")}", $"Stars ★{Get(view, "stars")}"), ReviewTheme.Gold, 13));

        // Orbs (Defect)
        var orbs = Items(Get(view, "orbs"));
        int orbCap = Get(view, "orbCapacity").ValueKind == JsonValueKind.Number ? Get(view, "orbCapacity").GetInt32() : 0;
        if (orbCap > 0 || orbs.Length > 0)
        {
            leftCol.AddChild(ReviewTheme.MakeLabel(
                ReviewI18n.T($"充能球（{orbs.Length}/{Math.Max(orbCap, orbs.Length)}）", $"Orbs ({orbs.Length}/{Math.Max(orbCap, orbs.Length)})"),
                13, ReviewTheme.Muted));
            var orbFlow = new HFlowContainer();
            orbFlow.AddThemeConstantOverride("h_separation", 6);
            orbFlow.AddThemeConstantOverride("v_separation", 6);
            leftCol.AddChild(orbFlow);
            foreach (var o in orbs)
            {
                string oid = Get(o, "orb").ToString();
                string oname = Loc("orbs", oid + ".title", oid);
                int passive = Get(o, "passive").ValueKind == JsonValueKind.Number ? Get(o, "passive").GetInt32() : 0;
                int evoke = Get(o, "evoke").ValueKind == JsonValueKind.Number ? Get(o, "evoke").GetInt32() : 0;
                orbFlow.AddChild(ReviewTheme.MakePill($"{oname} {passive}/{evoke}", ReviewTheme.Aqua, 12));
            }
            for (int empty = orbs.Length; empty < orbCap; empty++)
                orbFlow.AddChild(ReviewTheme.MakePill(ReviewI18n.T("空槽", "Empty"), ReviewTheme.Subtle, 12, ReviewTheme.CardInnerBg));
        }

        // Allies / Pets (e.g. Necrobinder's Osty)
        var allies = Items(Get(view, "allies"));
        if (allies.Length > 0)
        {
            leftCol.AddChild(ReviewTheme.MakeLabel(ReviewI18n.T("友方召唤物", "Allies"), 13, ReviewTheme.Muted));
            foreach (var ally in allies)
            {
                string model = Get(ally, "model").ToString();
                string name = MonsterName(model);
                bool alive = Get(ally, "alive").ValueKind != JsonValueKind.False;
                var aCard = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, new Color(ReviewTheme.AgreeGreen.R, ReviewTheme.AgreeGreen.G, ReviewTheme.AgreeGreen.B, 0.45f), padH: 10, padV: 6);
                var aRow = new HBoxContainer();
                aRow.AddThemeConstantOverride("separation", 8);
                aCard.AddChild(aRow);
                var aName = ReviewTheme.MakeLabel(alive ? name : $"{name}（已倒下）", 14, alive ? ReviewTheme.Cream : ReviewTheme.Subtle);
                aName.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
                aRow.AddChild(aName);
                if (Get(ally, "hp").ValueKind == JsonValueKind.Number)
                {
                    var mhp = Get(ally, "maxHp");
                    string hpTxt = mhp.ValueKind == JsonValueKind.Number ? $"HP {Get(ally, "hp")}/{mhp}" : $"HP {Get(ally, "hp")}";
                    aRow.AddChild(ReviewTheme.MakePill(hpTxt, ReviewTheme.AgreeGreen, 12));
                }
                if (Get(ally, "block").ValueKind == JsonValueKind.Number && Get(ally, "block").GetInt32() > 0)
                    aRow.AddChild(ReviewTheme.MakePill($"格挡 {Get(ally, "block")}", ReviewTheme.BlockBlue, 12));
                leftCol.AddChild(aCard);
            }
        }

        // Enemies
        var enemies = Items(Get(view, "enemies"));
        if (enemies.Length > 0)
        {
            leftCol.AddChild(ReviewTheme.MakeLabel("场上敌人", 13, ReviewTheme.Muted));
            foreach (var enemy in enemies)
            {
                string model = Get(enemy, "model").ToString();
                string name = MonsterName(model);
                var eCard = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, ReviewTheme.CardBorder, padH: 10, padV: 6);
                var eRow = new HBoxContainer();
                eRow.AddThemeConstantOverride("separation", 8);
                eCard.AddChild(eRow);

                var eName = ReviewTheme.MakeLabel($"{name} #{Get(enemy, "target")}", 14, ReviewTheme.Cream);
                eName.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
                eRow.AddChild(eName);

                if (Get(enemy, "hp").ValueKind == JsonValueKind.Number)
                    eRow.AddChild(ReviewTheme.MakePill($"HP {Get(enemy, "hp")}", ReviewTheme.HpRed, 12));
                if (Get(enemy, "block").ValueKind == JsonValueKind.Number && Get(enemy, "block").GetInt32() > 0)
                    eRow.AddChild(ReviewTheme.MakePill($"格挡 {Get(enemy, "block")}", ReviewTheme.BlockBlue, 12));

                foreach (var intent in Items(Get(enemy, "intents")))
                {
                    string ik = Get(intent, "kind").ToString();
                    var ic = ik is "Attack" or "MultiAttack" ? ReviewTheme.DisagreeRed
                        : ik == "Defend" ? ReviewTheme.BlockBlue
                        : ReviewTheme.EnergyOrange;
                    eRow.AddChild(ReviewTheme.MakePill(IntentText(intent), ic, 12));
                }
                leftCol.AddChild(eCard);
            }
        }

        // Hand cards
        var hand = Items(Get(view, "hand"));
        if (hand.Length > 0)
        {
            var rows = Items(Get(s, "rows"));
            var playedInsts = new HashSet<string>();
            foreach (int r in playerRowSet)
                if ((uint)r < rows.Length && Get(rows[r], "instance").ValueKind == JsonValueKind.Number)
                    playedInsts.Add(Get(rows[r], "instance").ToString());
            string recInst = (uint)bestRow < rows.Length && Get(rows[bestRow], "instance").ValueKind == JsonValueKind.Number
                ? Get(rows[bestRow], "instance").ToString() : "";

            leftCol.AddChild(ReviewTheme.MakeLabel($"当前手牌（{hand.Length} 张）", 13, ReviewTheme.Muted));
            var handFlow = new HFlowContainer();
            handFlow.AddThemeConstantOverride("h_separation", 6);
            handFlow.AddThemeConstantOverride("v_separation", 6);
            leftCol.AddChild(handFlow);

            for (int idx = 0; idx < hand.Length; idx++)
            {
                string inst = Get(hand[idx], "instance").ToString();
                bool isMine = inst.Length > 0 && playedInsts.Contains(inst);
                bool isRec = inst.Length > 0 && inst == recInst;
                Color accent = isMine && isRec ? ReviewTheme.AgreeGreen
                    : isMine ? ReviewTheme.PlayerBlue
                    : isRec ? ReviewTheme.ModelPurple
                    : ReviewTheme.Cream;
                Color? bg = isMine || isRec ? null : ReviewTheme.CardInnerBg;
                handFlow.AddChild(ReviewTheme.MakePill($"{idx + 1}. {Card(hand[idx])}", accent, 13, bg));
            }
        }

        // Event room context card (native localized event title, story, and all options)
        if (ExtractEventInfo(s) is { } evInfo)
        {
            var evCard = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, ReviewTheme.GoldBorder, padH: 12, padV: 10);
            var evBox = new VBoxContainer();
            evBox.AddThemeConstantOverride("separation", 6);
            evCard.AddChild(evBox);
            evBox.AddChild(ReviewTheme.MakeLabel($"事件：{evInfo.EventTitle}", 15, ReviewTheme.Gold));
            if (evInfo.PageDesc.Length > 0)
                evBox.AddChild(ReviewTheme.MakeLabel(evInfo.PageDesc, 13, ReviewTheme.Muted, wrap: true));

            foreach (var (rowIdx, optTitle, optDesc) in evInfo.Options)
            {
                bool isMine = playerRowSet.Contains(rowIdx);
                bool isRec = rowIdx == bestRow;
                Color border = isMine && isRec ? ReviewTheme.AgreeGreen
                    : isMine ? ReviewTheme.PlayerBlue
                    : isRec ? ReviewTheme.ModelPurple
                    : ReviewTheme.CardBorder;
                var optCard = ReviewTheme.MakeCard(ReviewTheme.PanelBg, border, padH: 10, padV: 6);
                var optBox = new VBoxContainer();
                optBox.AddThemeConstantOverride("separation", 3);
                optCard.AddChild(optBox);

                var optHead = new HBoxContainer();
                optHead.AddThemeConstantOverride("separation", 6);
                optHead.AddChild(ReviewTheme.MakeLabel(optTitle, 14, ReviewTheme.Cream, wrap: true));
                if (isMine) optHead.AddChild(ReviewTheme.MakePill("我的选择", ReviewTheme.PlayerBlue, 11));
                if (isRec) optHead.AddChild(ReviewTheme.MakePill("模型首选", ReviewTheme.ModelPurple, 11));
                optBox.AddChild(optHead);

                if (optDesc.Length > 0)
                    optBox.AddChild(ReviewTheme.MakeLabel(optDesc, 12, ReviewTheme.Muted, wrap: true));
                evBox.AddChild(optCard);
            }
            leftCol.AddChild(evCard);
        }

        // Candidates (card select / reward)
        var candidates = Items(Get(s, "candidates"));
        if (candidates.Length > 0)
        {
            leftCol.AddChild(ReviewTheme.MakeLabel("候选牌", 13, ReviewTheme.Muted));
            var candFlow = new HFlowContainer();
            candFlow.AddThemeConstantOverride("h_separation", 6);
            candFlow.AddThemeConstantOverride("v_separation", 6);
            leftCol.AddChild(candFlow);
            foreach (var c in candidates)
            {
                string title = Loc("cards", Get(c, "card") + ".title", Get(c, "card").ToString());
                candFlow.AddChild(ReviewTheme.MakePill(title, ReviewTheme.Cream, 13, ReviewTheme.CardInnerBg));
            }
        }

        // ===== RIGHT COLUMN: DECISION COMPARISON & TOP-K =====
        var rightHead = new HBoxContainer();
        rightHead.AddThemeConstantOverride("separation", 8);
        rightCol.AddChild(rightHead);
        rightHead.AddChild(ReviewTheme.MakeLabel("决策对比", 16, ReviewTheme.Gold));

        if (Get(s, "step").ValueKind != JsonValueKind.Number)
        {
            rightHead.AddChild(ReviewTheme.MakePill("记录缺口", ReviewTheme.DisagreeRed, 12));
            string reason = Get(s, "data", "reason").ToString() + Get(s, "reason").ToString();
            rightCol.AddChild(ReviewTheme.MakeLabel(reason.Length > 0 ? reason : "该处存在采集或存档断层。", 14, ReviewTheme.Muted, wrap: true));
            return;
        }

        if (IsIdenticalCardChoice(s))
            rightHead.AddChild(ReviewTheme.MakePill(ReviewI18n.T("等价牌一致", "Equivalent Card"), ReviewTheme.AgreeGreen, 12));
        else if (IsAgreement(s))
            rightHead.AddChild(ReviewTheme.MakePill(ReviewI18n.T("与模型一致", "Agreed"), ReviewTheme.AgreeGreen, 12));
        else if (IsDisagreement(s))
        {
            rightHead.AddChild(ReviewTheme.MakePill(ReviewI18n.T("存在分歧", "Diff"), ReviewTheme.DisagreeRed, 12));
            int later = FindPlayedLaterInTurn(allSteps, stepIndex);
            if (later > 0)
                rightHead.AddChild(ReviewTheme.MakePill(ReviewI18n.T($"同回合第 #{later} 步已打出", $"Played at #{later}"), ReviewTheme.EnergyOrange, 12));
        }
        else if (Get(s, "status").ToString() == "unavailable")
            rightHead.AddChild(ReviewTheme.MakePill(ReviewI18n.T("分析不可用", "Unavailable"), ReviewTheme.EnergyOrange, 12));

        var chosen = actualRows.Select(row => ActionText(s, row)).ToArray();
        string actualStatus = Get(actual, "status").ToString();
        string mineText = chosen.Length > 0
            ? string.Join("、", chosen)
            : actualStatus switch
            {
                "confirmed_selection" => ReviewI18n.T("空选", "None"),
                "room_declined" or "rejected_cancelled_or_faulted" => ReviewI18n.T("已取消", "Canceled"),
                _ => ReviewI18n.T("未确认", "Unconfirmed")
            };
        string recText = ActionText(s, best);

        var compareCard = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, ReviewTheme.CardBorder, padH: 12, padV: 10);
        var compareBox = new VBoxContainer();
        compareBox.AddThemeConstantOverride("separation", 8);
        compareCard.AddChild(compareBox);
        rightCol.AddChild(compareCard);

        var mineRow = new HBoxContainer();
        mineRow.AddThemeConstantOverride("separation", 8);
        mineRow.AddChild(ReviewTheme.MakePill("我的操作", ReviewTheme.PlayerBlue, 12));
        mineRow.AddChild(ReviewTheme.MakeLabel(mineText, 15, ReviewTheme.Cream, wrap: true));
        compareBox.AddChild(mineRow);

        var recRow = new HBoxContainer();
        recRow.AddThemeConstantOverride("separation", 8);
        recRow.AddChild(ReviewTheme.MakePill("模型首选", ReviewTheme.ModelPurple, 12));
        recRow.AddChild(ReviewTheme.MakeLabel(recText, 15, ReviewTheme.Cream, wrap: true));
        compareBox.AddChild(recRow);

        if (Get(s, "guardEvent") is { ValueKind: JsonValueKind.String } ge && ge.GetString() is { Length: > 0 } guardName)
        {
            string guardReason = Get(s, "guardReason").ToString();
            compareBox.AddChild(ReviewTheme.MakeLabel(
                $"UXGuard 修正：{guardName}" + (guardReason.Length > 0 ? $" · {guardReason}" : ""),
                12, ReviewTheme.EnergyOrange, wrap: true));
        }

        if (Get(s, "status").ToString() == "unavailable")
        {
            rightCol.AddChild(ReviewTheme.MakeLabel("不可用原因：" + Get(s, "reason"), 13, ReviewTheme.EnergyOrange, wrap: true));
        }

        // Top-K model ranking bars
        var ranking = Items(Get(s, "ranking"));
        if (ranking.Length > 0)
        {
            rightCol.AddChild(ReviewTheme.MakeLabel($"模型偏好分布（前 {Math.Min(5, ranking.Length)} 项）", 13, ReviewTheme.Muted));
            var shownRows = new HashSet<int>();
            foreach (var r in ranking.Take(5))
            {
                var rowEl = Get(r, "row");
                int rowIdx = rowEl.ValueKind == JsonValueKind.Number && rowEl.TryGetInt32(out int ri) ? ri : -1;
                double prob = Get(r, "probability").ValueKind == JsonValueKind.Number ? Get(r, "probability").GetDouble() : 0;
                shownRows.Add(rowIdx);
                rightCol.AddChild(ReviewTheme.MakeProbabilityRow(
                    ActionText(s, rowEl), prob, playerRowSet.Contains(rowIdx), rowIdx == bestRow));
            }

            // If player's choice was outside Top-5, show it too so the gap is visible
            foreach (int pr in playerRowSet.Where(r => !shownRows.Contains(r)))
            {
                var match = ranking.FirstOrDefault(x => Get(x, "row").TryGetInt32(out int ri) && ri == pr);
                if (match.ValueKind == JsonValueKind.Object)
                {
                    double prob = Get(match, "probability").ValueKind == JsonValueKind.Number ? Get(match, "probability").GetDouble() : 0;
                    rightCol.AddChild(ReviewTheme.MakeProbabilityRow(
                        ActionText(s, Get(match, "row")), prob, isPlayer: true, isRecommended: pr == bestRow));
                }
            }
        }
    }
}
