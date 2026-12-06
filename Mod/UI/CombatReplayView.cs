using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Godot;
using static SpireReview.ReviewI18n;
using static SpireReview.StepFormatter;

namespace SpireReview;

internal static class CombatReplayView
{
    private static readonly Dictionary<string, Task<JsonElement>> activeRuns = new();
    private static readonly HashSet<string> warmedCharacters = new();

    private static string IdleTimeoutSeconds()
    {
        int mins = ReviewConfig.Current.WorkerIdleMinutes;
        return (mins <= 0 ? 86400 : mins * 60).ToString();
    }

    internal static void Warmup(string character)
    {
        if (!warmedCharacters.Add(character)) return;
        _ = Task.Run(() =>
        {
            try
            {
                var env = EnvironmentResolver.Resolve();
                if (string.IsNullOrEmpty(env.PythonPath) || string.IsNullOrEmpty(env.CombatReplayScript)) return;
                string? modelFile = !string.IsNullOrEmpty(env.ModelsDir) && Directory.Exists(env.ModelsDir)
                    ? Directory.EnumerateFiles(env.ModelsDir, $"{character}-*.pt").FirstOrDefault()
                    : null;
                var info = new ProcessStartInfo(env.PythonPath)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                info.Environment["PYTHONUTF8"] = "1";
                info.ArgumentList.Add(env.CombatReplayScript);
                info.ArgumentList.Add("--warmup");
                if (modelFile != null)
                {
                    info.ArgumentList.Add("--model");
                    info.ArgumentList.Add(modelFile);
                }
                info.ArgumentList.Add("--game");
                info.ArgumentList.Add(env.GameDir);
                info.ArgumentList.Add("--parent-pid");
                info.ArgumentList.Add(System.Environment.ProcessId.ToString());
                info.ArgumentList.Add("--idle-timeout");
                info.ArgumentList.Add(IdleTimeoutSeconds());
                using var proc = Process.Start(info);
                proc?.WaitForExit(15000);
            }
            catch { }
        });
    }

    internal static JsonElement ExecuteShopReplay(string savePath, string character, string cachePath)
    {
        var env = EnvironmentResolver.Resolve();
        if (string.IsNullOrEmpty(env.PythonPath) || string.IsNullOrEmpty(env.ModelsDir))
            throw new InvalidDataException(T("未找到推理环境或模型权重，请在 Mod 设置中检查。", "Inference environment or models not found."));
        string? modelFile = Directory.EnumerateFiles(env.ModelsDir, $"{character}-*.pt").FirstOrDefault();
        if (modelFile == null)
            throw new FileNotFoundException(T($"未找到 {character} 的默认权重", $"Missing checkpoint for {character}"));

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
        info.ArgumentList.Add(env.CombatReplayScript);
        info.ArgumentList.Add("--shop-save");
        info.ArgumentList.Add(savePath);
        info.ArgumentList.Add("--model");
        info.ArgumentList.Add(modelFile);
        info.ArgumentList.Add("--game");
        info.ArgumentList.Add(env.GameDir);
        info.ArgumentList.Add("--output");
        info.ArgumentList.Add(cachePath);
        info.ArgumentList.Add("--parent-pid");
        info.ArgumentList.Add(System.Environment.ProcessId.ToString());
        info.ArgumentList.Add("--idle-timeout");
        info.ArgumentList.Add(IdleTimeoutSeconds());

        using var proc = Process.Start(info) ?? throw new IOException("Failed to launch combat_replay.py --shop-save");
        string err = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0 || !File.Exists(cachePath))
            throw new InvalidOperationException(err.Trim().Split('\n').TakeLast(4).Aggregate("", (s, l) => s + l + " "));

        using var doc = JsonDocument.Parse(File.ReadAllBytes(cachePath));
        return doc.RootElement.Clone();
    }

    internal static void Open(Node host, Theme theme, string journalPath, string runId, string character,
        int floor, int combatIndex, string mcrPath, JsonElement[] playerCombatSteps)
    {
        var (_, body, _) = ReviewTheme.CreateOverlay(
            host,
            T($"第 {floor} 层 · 战斗回合复盘", $"Floor {floor} · Turn-by-Turn Combat Replay"),
            T("真实引擎同种子模型接管重打 vs 玩家实战", "Headless native-engine model takeover vs actual play"),
            new Vector2(1140, 740),
            theme,
            layerOrder: 105);

        string reviewDir = Path.GetDirectoryName(journalPath)!;
        string cachePath = Path.Combine(reviewDir, "reports", $"combat-{runId}-f{floor}-c{combatIndex}.json");

        if (File.Exists(cachePath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllBytes(cachePath));
                RenderComparison(body, playerCombatSteps, doc.RootElement.Clone());
                return;
            }
            catch { }
        }

        var statusCard = ReviewTheme.MakeCard(padH: 20, padV: 24);
        var statusLbl = ReviewTheme.MakeLabel(
            T("正在后台静音引擎中由模型接管重打本场战斗（首次预热约 25 秒，后续场次约 5~8 秒）...",
              "Running model takeover in warm headless engine (~25s first time, ~5-8s afterwards)..."),
            15, ReviewTheme.Gold, wrap: true);
        statusCard.AddChild(statusLbl);
        body.AddChild(statusCard);

        RunAsync(body, statusLbl, mcrPath, character, cachePath, playerCombatSteps);
    }

    private static async void RunAsync(VBoxContainer body, Label statusLbl, string mcrPath, string character,
        string cachePath, JsonElement[] playerCombatSteps)
    {
        if (!activeRuns.TryGetValue(cachePath, out var job))
            activeRuns[cachePath] = job = Task.Run(() => ExecuteReplay(mcrPath, character, cachePath));

        try
        {
            var modelData = await job;
            if (!GodotObject.IsInstanceValid(body)) return;
            foreach (var child in body.GetChildren())
            {
                body.RemoveChild(child);
                child.QueueFree();
            }
            RenderComparison(body, playerCombatSteps, modelData);
        }
        catch (Exception ex)
        {
            if (GodotObject.IsInstanceValid(statusLbl))
            {
                statusLbl.Text = T("模型重打失败 · ", "Model takeover failed · ") + ex.Message;
                statusLbl.AddThemeColorOverride("font_color", ReviewTheme.DisagreeRed);
            }
        }
        finally
        {
            if (activeRuns.TryGetValue(cachePath, out var pending) && ReferenceEquals(pending, job))
                activeRuns.Remove(cachePath);
        }
    }

    private static JsonElement ExecuteReplay(string mcrPath, string character, string cachePath)
    {
        var env = EnvironmentResolver.Resolve();
        if (string.IsNullOrEmpty(env.PythonPath) || string.IsNullOrEmpty(env.ModelsDir))
            throw new InvalidDataException(T("未找到推理环境或模型权重，请在 Mod 设置中检查。", "Inference environment or models not found."));
        string? modelFile = Directory.EnumerateFiles(env.ModelsDir, $"{character}-*.pt").FirstOrDefault();
        if (modelFile == null)
            throw new FileNotFoundException(T($"未找到 {character} 的默认权重", $"Missing checkpoint for {character}"));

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
        info.ArgumentList.Add(env.CombatReplayScript);
        info.ArgumentList.Add(mcrPath);
        info.ArgumentList.Add("--model");
        info.ArgumentList.Add(modelFile);
        info.ArgumentList.Add("--game");
        info.ArgumentList.Add(env.GameDir);
        info.ArgumentList.Add("--output");
        info.ArgumentList.Add(cachePath);
        info.ArgumentList.Add("--parent-pid");
        info.ArgumentList.Add(System.Environment.ProcessId.ToString());
        info.ArgumentList.Add("--idle-timeout");
        info.ArgumentList.Add(IdleTimeoutSeconds());

        using var proc = Process.Start(info) ?? throw new IOException("Failed to launch combat_replay.py");
        string err = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        if (proc.ExitCode != 0 || !File.Exists(cachePath))
            throw new InvalidOperationException(err.Trim().Split('\n').TakeLast(4).Aggregate("", (s, l) => s + l + " "));

        using var doc = JsonDocument.Parse(File.ReadAllBytes(cachePath));
        return doc.RootElement.Clone();
    }

    private static void RenderComparison(VBoxContainer body, JsonElement[] playerSteps, JsonElement modelData)
    {
        // Aggregate player turns from recorded steps
        var playerTurns = new SortedDictionary<int, List<JsonElement>>();
        foreach (var s in playerSteps)
        {
            if (Get(s, "turn") is { ValueKind: JsonValueKind.Number } tn && tn.TryGetInt32(out int t) && t > 0)
            {
                if (!playerTurns.TryGetValue(t, out var list)) playerTurns[t] = list = new();
                list.Add(s);
            }
        }

        int mStartHp = Get(modelData, "startHp").ValueKind == JsonValueKind.Number ? Get(modelData, "startHp").GetInt32() : 0;
        int mFinalHp = Get(modelData, "finalHp").ValueKind == JsonValueKind.Number ? Get(modelData, "finalHp").GetInt32() : 0;
        int mLost = Get(modelData, "hpLost").ValueKind == JsonValueKind.Number ? Get(modelData, "hpLost").GetInt32() : 0;
        int mTurnsCount = Get(modelData, "turnsCount").ValueKind == JsonValueKind.Number ? Get(modelData, "turnsCount").GetInt32() : 0;
        bool mVictory = Get(modelData, "victory").ValueKind == JsonValueKind.True;
        var mPotions = Items(Get(modelData, "potionsUsed")).Select(p => Loc("potions", p + ".title", p.ToString())).ToArray();

        int pStartHp = playerSteps.Select(s => Get(s, "publicView", "hp"))
            .FirstOrDefault(v => v.ValueKind == JsonValueKind.Number) is { ValueKind: JsonValueKind.Number } ps ? ps.GetInt32() : mStartHp;
        int pEndHp = playerSteps.Reverse().Select(s => Get(s, "publicView", "hp"))
            .FirstOrDefault(v => v.ValueKind == JsonValueKind.Number) is { ValueKind: JsonValueKind.Number } pe ? pe.GetInt32() : pStartHp;
        int pLost = pStartHp - pEndHp;
        var pPotions = playerSteps
            .Where(s => Get(s, "actual", "potion").ValueKind == JsonValueKind.String)
            .Select(s => Get(s, "actual", "potion").ToString())
            .Select(p => Loc("potions", p + ".title", p)).ToArray();

        // Top summary comparison banner
        var banner = new HBoxContainer();
        banner.AddThemeConstantOverride("separation", 12);
        body.AddChild(banner);

        var pCard = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, new Color(ReviewTheme.PlayerBlue.R, ReviewTheme.PlayerBlue.G, ReviewTheme.PlayerBlue.B, 0.55f), 14, 10);
        pCard.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var pBox = new VBoxContainer();
        pBox.AddThemeConstantOverride("separation", 6);
        pCard.AddChild(pBox);
        pBox.AddChild(ReviewTheme.MakeLabel(T("玩家实战", "Player Actual"), 15, ReviewTheme.PlayerBlue));
        var pFlow = new HFlowContainer();
        pFlow.AddThemeConstantOverride("h_separation", 8);
        pFlow.AddThemeConstantOverride("v_separation", 4);
        pFlow.AddChild(ReviewTheme.MakePill(T($"回合 {playerTurns.Count}", $"{playerTurns.Count} Turns"), ReviewTheme.Cream, 12, ReviewTheme.PanelBg));
        pFlow.AddChild(ReviewTheme.MakePill(T($"血量 {pStartHp} → {pEndHp}（净变化 {pEndHp - pStartHp:+#;-#;0}）", $"HP {pStartHp} → {pEndHp} ({pEndHp - pStartHp:+#;-#;0})"), ReviewTheme.HpRed, 12));
        pFlow.AddChild(ReviewTheme.MakePill(T($"用药：{(pPotions.Length > 0 ? string.Join("、", pPotions) : "无")}", $"Potions: {(pPotions.Length > 0 ? string.Join(", ", pPotions) : "None")}"), ReviewTheme.Aqua, 12));
        pBox.AddChild(pFlow);
        banner.AddChild(pCard);

        var mCard = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, new Color(ReviewTheme.ModelPurple.R, ReviewTheme.ModelPurple.G, ReviewTheme.ModelPurple.B, 0.55f), 14, 10);
        mCard.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var mBox = new VBoxContainer();
        mBox.AddThemeConstantOverride("separation", 6);
        mCard.AddChild(mBox);
        var mHead = new HBoxContainer();
        mHead.AddThemeConstantOverride("separation", 8);
        mHead.AddChild(ReviewTheme.MakeLabel(T("模型整场重打", "Model Full Takeover"), 15, ReviewTheme.ModelPurple));
        mHead.AddChild(ReviewTheme.MakePill(mVictory ? T("胜利", "Victory") : T("战败", "Defeat"), mVictory ? ReviewTheme.AgreeGreen : ReviewTheme.DisagreeRed, 12));
        mBox.AddChild(mHead);
        var mFlow = new HFlowContainer();
        mFlow.AddThemeConstantOverride("h_separation", 8);
        mFlow.AddThemeConstantOverride("v_separation", 4);
        mFlow.AddChild(ReviewTheme.MakePill(T($"回合 {mTurnsCount}", $"{mTurnsCount} Turns"), ReviewTheme.Cream, 12, ReviewTheme.PanelBg));
        Color hpColor = mLost < pLost ? ReviewTheme.AgreeGreen : mLost > pLost ? ReviewTheme.DisagreeRed : ReviewTheme.HpRed;
        mFlow.AddChild(ReviewTheme.MakePill(T($"血量 {mStartHp} → {mFinalHp}（净变化 {mFinalHp - mStartHp:+#;-#;0}）", $"HP {mStartHp} → {mFinalHp} ({mFinalHp - mStartHp:+#;-#;0})"), hpColor, 12));
        mFlow.AddChild(ReviewTheme.MakePill(T($"用药：{(mPotions.Length > 0 ? string.Join("、", mPotions) : "无")}", $"Potions: {(mPotions.Length > 0 ? string.Join(", ", mPotions) : "None")}"), ReviewTheme.Aqua, 12));
        mBox.AddChild(mFlow);
        banner.AddChild(mCard);

        // Turn-by-turn scrollable comparison list
        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        body.AddChild(scroll);
        var turnsList = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        turnsList.AddThemeConstantOverride("separation", 10);
        scroll.AddChild(turnsList);

        var modelTurns = Items(Get(modelData, "turns")).ToDictionary(t => Get(t, "turn").GetInt32());
        int maxTurn = Math.Max(playerTurns.Keys.DefaultIfEmpty(0).Max(), modelTurns.Keys.DefaultIfEmpty(0).Max());

        for (int t = 1; t <= maxTurn; t++)
        {
            var turnCard = ReviewTheme.MakeCard(ReviewTheme.CardBg, ReviewTheme.CardBorder, 12, 10);
            var turnBox = new VBoxContainer();
            turnBox.AddThemeConstantOverride("separation", 8);
            turnCard.AddChild(turnBox);
            turnBox.AddChild(ReviewTheme.MakeLabel(T($"第 {t} 回合", $"Turn {t}"), 14, ReviewTheme.Gold));

            var cols = new HBoxContainer();
            cols.AddThemeConstantOverride("separation", 12);
            turnBox.AddChild(cols);

            // Player turn column
            var pCol = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            pCol.AddThemeConstantOverride("separation", 4);
            cols.AddChild(pCol);
            if (playerTurns.TryGetValue(t, out var pSteps))
            {
                var pChips = new HFlowContainer();
                pChips.AddThemeConstantOverride("h_separation", 5);
                pChips.AddThemeConstantOverride("v_separation", 4);
                foreach (var st in pSteps)
                {
                    var aRows = Items(Get(st, "actual", "rows"));
                    if (aRows.Length == 0) continue;
                    string txt = string.Join("、", aRows.Select(r => ActionText(st, r)));
                    pChips.AddChild(ReviewTheme.MakePill(txt, ReviewTheme.Cream, 12, ReviewTheme.CardInnerBg));
                }
                pCol.AddChild(pChips);
                var lastView = Get(pSteps[^1], "publicView");
                if (Get(lastView, "hp").ValueKind == JsonValueKind.Number)
                    pCol.AddChild(ReviewTheme.MakeLabel(
                        T($"回合末：生命 {Get(lastView, "hp")} · 格挡 {Get(lastView, "block")}",
                          $"End: HP {Get(lastView, "hp")} · Block {Get(lastView, "block")}"),
                        12, ReviewTheme.Subtle));
            }
            else
            {
                pCol.AddChild(ReviewTheme.MakeLabel(T("（玩家本场战斗已结束）", "(Player combat ended)"), 12, ReviewTheme.Subtle));
            }

            // Model turn column
            var mCol = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            mCol.AddThemeConstantOverride("separation", 4);
            cols.AddChild(mCol);
            if (modelTurns.TryGetValue(t, out var mTurn))
            {
                var mChips = new HFlowContainer();
                mChips.AddThemeConstantOverride("h_separation", 5);
                mChips.AddThemeConstantOverride("v_separation", 4);
                foreach (var act in Items(Get(mTurn, "actions")))
                {
                    string desc = FormatModelAction(act);
                    mChips.AddChild(ReviewTheme.MakePill(desc, ReviewTheme.Cream, 12, ReviewTheme.CardInnerBg));
                }
                mCol.AddChild(mChips);
                var endState = Get(mTurn, "endState");
                if (endState.ValueKind == JsonValueKind.Object)
                {
                    var aliveEnemies = Items(Get(endState, "enemies"))
                        .Where(e => Get(e, "alive").ValueKind != JsonValueKind.False && Get(e, "hp").GetInt32() > 0)
                        .Select(e => $"{MonsterName(Get(e, "model").ToString())} {Get(e, "hp")}HP")
                        .ToArray();
                    string eText = aliveEnemies.Length > 0 ? " · " + string.Join(", ", aliveEnemies) : "";
                    mCol.AddChild(ReviewTheme.MakeLabel(
                        T($"回合末：生命 {Get(endState, "hp")} · 格挡 {Get(endState, "block")}{eText}",
                          $"End: HP {Get(endState, "hp")} · Block {Get(endState, "block")}{eText}"),
                        12, ReviewTheme.Subtle, wrap: true));
                }
            }
            else
            {
                mCol.AddChild(ReviewTheme.MakeLabel(T("（模型本场战斗已结束）", "(Model combat ended)"), 12, ReviewTheme.Subtle));
            }

            turnsList.AddChild(turnCard);
        }
    }

    private static string FormatModelAction(JsonElement act)
    {
        int verb = Get(act, "verb").ValueKind == JsonValueKind.Number ? Get(act, "verb").GetInt32() : 0;
        if (verb == 1) return T("结束回合", "End Turn");
        if (verb == 3)
        {
            string card = Loc("cards", Get(act, "card") + ".title", Get(act, "card").ToString());
            string lvl = Get(act, "level").ToString();
            if (lvl.Length > 0 && lvl != "0") card += "+" + lvl;
            string tm = Get(act, "targetModel").ToString();
            string target = tm.Length > 0 ? " → " + MonsterName(tm) : "";
            return card + target;
        }
        if (verb == 4)
        {
            string pot = Loc("potions", Get(act, "potion") + ".title", Get(act, "potion").ToString());
            string tm = Get(act, "targetModel").ToString();
            string target = tm.Length > 0 ? " → " + MonsterName(tm) : "";
            return T("用药 ", "Use ") + pot + target;
        }
        if (verb == 5)
            return T("丢药 ", "Discard ") + Loc("potions", Get(act, "potion") + ".title", Get(act, "potion").ToString());
        if (verb == 7)
        {
            var cards = Items(Get(act, "cards")).Select(Card).ToArray();
            return T("选牌 ", "Select ") + (cards.Length > 0 ? string.Join("、", cards) : T("空", "None"));
        }
        return T("操作", "Action");
    }
}
