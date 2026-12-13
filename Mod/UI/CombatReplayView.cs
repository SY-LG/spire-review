using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Godot;
using static SpireReview.ReviewI18n;
using static SpireReview.StepFormatter;

namespace SpireReview;

internal static class CombatReplayView
{
    private static readonly ConcurrentDictionary<string, (long Size, long Ticks, string Sha)> ModelShaCache = new(StringComparer.OrdinalIgnoreCase);

    internal static string? TryGetCurrentModelSha(string character)
    {
        if (string.IsNullOrWhiteSpace(character)) return null;
        try
        {
            var env = EnvironmentResolver.Resolve();
            if (string.IsNullOrEmpty(env.ModelsDir) || !Directory.Exists(env.ModelsDir)) return null;
            string? modelFile = Directory.EnumerateFiles(env.ModelsDir, $"{character}-*.pt").FirstOrDefault();
            if (modelFile == null || !File.Exists(modelFile)) return null;
            var fi = new FileInfo(modelFile);
            if (ModelShaCache.TryGetValue(modelFile, out var cached) && cached.Size == fi.Length && cached.Ticks == fi.LastWriteTimeUtc.Ticks)
                return cached.Sha;
            using var stream = File.OpenRead(modelFile);
            string sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            ModelShaCache[modelFile] = (fi.Length, fi.LastWriteTimeUtc.Ticks, sha);
            return sha;
        }
        catch
        {
            return null;
        }
    }

    internal static bool MatchesCurrentModel(JsonElement root, string? character)
    {
        if (string.IsNullOrWhiteSpace(character)) return true;
        string? expected = TryGetCurrentModelSha(character);
        if (string.IsNullOrEmpty(expected)) return true;
        string actual = Get(root, "model", "sha256").ToString();
        return !string.IsNullOrEmpty(actual) && string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }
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
                info.Environment["SPIRE_REVIEW_TIME_SCALE"] = Math.Clamp(ReviewConfig.Current.WorkerTimeScale, 4, 64).ToString();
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
        info.Environment["SPIRE_REVIEW_TIME_SCALE"] = Math.Clamp(ReviewConfig.Current.WorkerTimeScale, 4, 64).ToString();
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
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        string err = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        stdoutTask.Wait();
        if (proc.ExitCode != 0 || !File.Exists(cachePath))
            throw new InvalidOperationException(err.Trim().Split('\n').TakeLast(4).Aggregate("", (s, l) => s + l + " "));

        using var doc = JsonDocument.Parse(File.ReadAllBytes(cachePath));
        return doc.RootElement.Clone();
    }

    internal static JsonElement ExecuteRestReplay(string savePath, string character, string cachePath)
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
        info.Environment["SPIRE_REVIEW_TIME_SCALE"] = Math.Clamp(ReviewConfig.Current.WorkerTimeScale, 4, 64).ToString();
        info.ArgumentList.Add(env.CombatReplayScript);
        info.ArgumentList.Add("--rest-save");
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

        using var proc = Process.Start(info) ?? throw new IOException("Failed to launch combat_replay.py --rest-save");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        string err = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        stdoutTask.Wait();
        if (proc.ExitCode != 0 || !File.Exists(cachePath))
            throw new InvalidOperationException(err.Trim().Split('\n').TakeLast(4).Aggregate("", (s, l) => s + l + " "));

        using var doc = JsonDocument.Parse(File.ReadAllBytes(cachePath));
        return doc.RootElement.Clone();
    }

    internal static JsonElement ExecuteRewardReplay(string savePath, string character, string cachePath)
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
        info.Environment["SPIRE_REVIEW_TIME_SCALE"] = Math.Clamp(ReviewConfig.Current.WorkerTimeScale, 4, 64).ToString();
        info.ArgumentList.Add(env.CombatReplayScript);
        info.ArgumentList.Add("--reward-save");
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

        using var proc = Process.Start(info) ?? throw new IOException("Failed to launch combat_replay.py --reward-save");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        string err = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        stdoutTask.Wait();
        if (proc.ExitCode != 0 || !File.Exists(cachePath))
            throw new InvalidOperationException(err.Trim().Split('\n').TakeLast(4).Aggregate("", (s, l) => s + l + " "));

        using var doc = JsonDocument.Parse(File.ReadAllBytes(cachePath));
        return doc.RootElement.Clone();
    }

    internal static void Open(Node host, Theme theme, string journalPath, string runId, string character,
        int floor, int combatIndex, string mcrPath, JsonElement[] playerCombatSteps, int focusTurn = 1, int initialFromTurn = 1,
        (string[] Added, string[] Removed)? playerDeckDiff = null, int? playerPostCombatHp = null)
    {
        var (_, body, _) = ReviewTheme.CreateOverlay(
            host,
            T($"第 {floor} 层 · 战斗回合复盘", $"Floor {floor} · Turn-by-Turn Combat Replay"),
            T("真实引擎同种子模型接管重打 vs 玩家实战", "Headless native-engine model takeover vs actual play"),
            new Vector2(1140, 740),
            theme,
            layerOrder: 105);

        string reviewDir = Path.GetDirectoryName(journalPath)!;
        int currentFromTurn = 1;
        int loadToken = 0;

        Button? fullBtn = null;
        Button? midBtn = null;

        if (focusTurn > 1)
        {
            var modeBar = new HBoxContainer();
            modeBar.AddThemeConstantOverride("separation", 8);
            body.AddChild(modeBar);
            modeBar.AddChild(ReviewTheme.MakeLabel(T("推演范围：", "Takeover Scope:"), 13, ReviewTheme.Muted));
            midBtn = new Button { Text = T($"自当前第 {focusTurn} 回合接管", $"From Current Turn {focusTurn}") };
            fullBtn = new Button { Text = T("改从第 1 回合整场重打", "Restart Full Fight (Turn 1)") };
            modeBar.AddChild(midBtn);
            modeBar.AddChild(fullBtn);
        }

        var contentHost = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        contentHost.AddThemeConstantOverride("separation", 10);
        body.AddChild(contentHost);

        void RefreshButtons()
        {
            if (fullBtn != null) fullBtn.Disabled = currentFromTurn == 1;
            if (midBtn != null) midBtn.Disabled = currentFromTurn == focusTurn;
        }

        void LoadMode(int fromTurn)
        {
            currentFromTurn = fromTurn;
            int myToken = ++loadToken;
            RefreshButtons();
            foreach (var child in contentHost.GetChildren())
            {
                contentHost.RemoveChild(child);
                child.QueueFree();
            }

            string suffix = fromTurn > 1 ? $"-t{fromTurn}" : "";
            string cachePath = Path.Combine(reviewDir, "reports", $"combat-{runId}-f{floor}-c{combatIndex}{suffix}.json");

            if (File.Exists(cachePath))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(cachePath));
                    if (MatchesCurrentModel(doc.RootElement, character) &&
                        Get(doc.RootElement, "status").ToString() == "completed")
                    {
                        RenderComparison(contentHost, playerCombatSteps, doc.RootElement.Clone(), focusTurn, fromTurn, () => LoadMode(fromTurn), playerDeckDiff, playerPostCombatHp);
                        return;
                    }
                }
                catch { }
            }

            var statusCard = ReviewTheme.MakeCard(padH: 20, padV: 24);
            var statusLbl = ReviewTheme.MakeLabel(
                fromTurn > 1
                    ? T($"正在后台静音引擎中先复现第 1~{fromTurn - 1} 回合实战，再由模型自第 {fromTurn} 回合接管...",
                        $"Replaying turns 1-{fromTurn - 1} then handing off to model at turn {fromTurn}...")
                    : T("正在后台静音引擎中由模型接管推演本场战斗...",
                        "Running model takeover in headless engine..."),
                15, ReviewTheme.Gold, wrap: true);
            statusCard.AddChild(statusLbl);
            contentHost.AddChild(statusCard);

            RunAsync(contentHost, statusCard, statusLbl, mcrPath, character, cachePath, playerCombatSteps, focusTurn, fromTurn,
                () => loadToken == myToken, () => LoadMode(fromTurn), playerDeckDiff, playerPostCombatHp);
        }

        if (fullBtn != null) fullBtn.Pressed += () => LoadMode(1);
        if (midBtn != null) midBtn.Pressed += () => LoadMode(focusTurn);

        LoadMode(initialFromTurn > 1 && initialFromTurn == focusTurn ? focusTurn : 1);
    }

    private static async void RunAsync(VBoxContainer body, PanelContainer statusCard, Label statusLbl, string mcrPath, string character,
        string cachePath, JsonElement[] playerCombatSteps, int focusTurn, int fromTurn, Func<bool> isCurrent, Action onRetry,
        (string[] Added, string[] Removed)? playerDeckDiff, int? playerPostCombatHp)
    {
        if (!activeRuns.TryGetValue(cachePath, out var job))
            activeRuns[cachePath] = job = Task.Run(() => ExecuteReplay(mcrPath, character, cachePath, fromTurn));

        try
        {
            var modelData = await job;
            if (!GodotObject.IsInstanceValid(body) || !isCurrent()) return;
            foreach (var child in body.GetChildren())
            {
                body.RemoveChild(child);
                child.QueueFree();
            }
            RenderComparison(body, playerCombatSteps, modelData, focusTurn, fromTurn, onRetry, playerDeckDiff, playerPostCombatHp);
        }
        catch (Exception ex)
        {
            if (GodotObject.IsInstanceValid(statusLbl) && isCurrent())
            {
                int idx = ex.Message.IndexOf("COMBAT_TIMEOUT_LIMIT:", StringComparison.Ordinal);
                if (idx >= 0)
                {
                    string tail = ex.Message[(idx + "COMBAT_TIMEOUT_LIMIT:".Length)..].Trim();
                    string sec = new string(tail.TakeWhile(char.IsDigit).ToArray());
                    if (string.IsNullOrEmpty(sec)) sec = ReviewConfig.Current.EffectiveCombatReplayMaxSeconds.ToString();
                    statusLbl.Text = T(
                        $"模型重打耗时超过当前整场总时长上限（{sec} 秒）。\n本场战斗回合或操作较多，可在 Mod 设置 →「单场重打总时长上限」中调大后点击下方重试。",
                        $"Combat replay exceeded the configured time limit ({sec}s).\nFor long fights, increase 'Single Combat Replay Time Limit' in Mod Settings and retry.");
                }
                else
                {
                    statusLbl.Text = T("模型重打失败 · ", "Model takeover failed · ") + ex.Message;
                }
                statusLbl.AddThemeColorOverride("font_color", ReviewTheme.DisagreeRed);

                if (GodotObject.IsInstanceValid(body))
                {
                    var retryBtn = ReviewTheme.MakeAccentButton(T("重新推演本场战斗", "Retry Combat Replay"), ReviewTheme.ModelPurple);
                    retryBtn.Pressed += onRetry;
                    body.AddChild(retryBtn);
                }
            }
        }
        finally
        {
            if (activeRuns.TryGetValue(cachePath, out var pending) && ReferenceEquals(pending, job))
                activeRuns.Remove(cachePath);
        }
    }

    private static JsonElement ExecuteReplay(string mcrPath, string character, string cachePath, int fromTurn)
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
        info.Environment["SPIRE_REVIEW_TIME_SCALE"] = Math.Clamp(ReviewConfig.Current.WorkerTimeScale, 4, 64).ToString();
        info.ArgumentList.Add(env.CombatReplayScript);
        info.ArgumentList.Add(mcrPath);
        info.ArgumentList.Add("--model");
        info.ArgumentList.Add(modelFile);
        info.ArgumentList.Add("--game");
        info.ArgumentList.Add(env.GameDir);
        info.ArgumentList.Add("--output");
        info.ArgumentList.Add(cachePath);
        if (fromTurn > 1)
        {
            info.ArgumentList.Add("--from-turn");
            info.ArgumentList.Add(fromTurn.ToString());
        }
        info.ArgumentList.Add("--max-seconds");
        info.ArgumentList.Add(ReviewConfig.Current.EffectiveCombatReplayMaxSeconds.ToString());
        info.ArgumentList.Add("--parent-pid");
        info.ArgumentList.Add(System.Environment.ProcessId.ToString());
        info.ArgumentList.Add("--idle-timeout");
        info.ArgumentList.Add(IdleTimeoutSeconds());

        using var proc = Process.Start(info) ?? throw new IOException("Failed to launch combat_replay.py");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        string err = proc.StandardError.ReadToEnd();
        proc.WaitForExit();
        stdoutTask.Wait();
        if (proc.ExitCode != 0 || !File.Exists(cachePath))
            throw new InvalidOperationException(err.Trim().Split('\n').TakeLast(4).Aggregate("", (s, l) => s + l + " "));

        using var doc = JsonDocument.Parse(File.ReadAllBytes(cachePath));
        return doc.RootElement.Clone();
    }

    private static void RenderComparison(VBoxContainer body, JsonElement[] playerSteps, JsonElement modelData, int focusTurn, int fromTurn,
        Action? onRetry = null, (string[] Added, string[] Removed)? playerDeckDiff = null, int? playerPostCombatHp = null)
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

        int effectiveFromTurn = Get(modelData, "fromTurn").ValueKind == JsonValueKind.Number
            ? Math.Max(1, Get(modelData, "fromTurn").GetInt32())
            : fromTurn;
        int mStartHp = Get(modelData, "startHp").ValueKind == JsonValueKind.Number ? Get(modelData, "startHp").GetInt32() : 0;
        int mTakeoverHp = Get(modelData, "takeoverStartHp").ValueKind == JsonValueKind.Number ? Get(modelData, "takeoverStartHp").GetInt32() : mStartHp;
        int mFinalHp = Get(modelData, "finalHp").ValueKind == JsonValueKind.Number ? Get(modelData, "finalHp").GetInt32() : 0;
        int mLost = Get(modelData, "hpLost").ValueKind == JsonValueKind.Number ? Get(modelData, "hpLost").GetInt32() : 0;
        int mTurnsCount = Get(modelData, "turnsCount").ValueKind == JsonValueKind.Number ? Get(modelData, "turnsCount").GetInt32() : 0;
        bool mVictory = Get(modelData, "victory").ValueKind == JsonValueKind.True;
        var mPotions = Items(Get(modelData, "potionsUsed")).Select(p => Loc("potions", p + ".title", p.ToString())).ToArray();

        int pStartHp = playerSteps.Select(s => Get(s, "publicView", "hp"))
            .FirstOrDefault(v => v.ValueKind == JsonValueKind.Number) is { ValueKind: JsonValueKind.Number } ps ? ps.GetInt32() : mStartHp;
        int pLastRecordedHp = playerSteps.Reverse().Select(s => Get(s, "publicView", "hp"))
            .FirstOrDefault(v => v.ValueKind == JsonValueKind.Number) is { ValueKind: JsonValueKind.Number } pe ? pe.GetInt32() : pStartHp;
        int pEndHp = playerPostCombatHp ?? pLastRecordedHp;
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
        if (playerDeckDiff is { } pdd && (pdd.Added.Length > 0 || pdd.Removed.Length > 0))
            pFlow.AddChild(ReviewTheme.MakePill(FormatDeckDiffText(pdd.Added, pdd.Removed), ReviewTheme.EnergyOrange, 12));
        pBox.AddChild(pFlow);
        banner.AddChild(pCard);

        var mCard = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, new Color(ReviewTheme.ModelPurple.R, ReviewTheme.ModelPurple.G, ReviewTheme.ModelPurple.B, 0.55f), 14, 10);
        mCard.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var mBox = new VBoxContainer();
        mBox.AddThemeConstantOverride("separation", 6);
        mCard.AddChild(mBox);
        var mHead = new HBoxContainer();
        mHead.AddThemeConstantOverride("separation", 8);
        mHead.AddChild(ReviewTheme.MakeLabel(
            effectiveFromTurn > 1 ? T($"模型自第 {effectiveFromTurn} 回合接管", $"Model Takeover (T{effectiveFromTurn}+)") : T("模型整场重打", "Model Full Takeover"),
            15, ReviewTheme.ModelPurple));
        string mStatus = Get(modelData, "status").ToString();
        bool isAborted = mStatus != "completed";
        string abortReason = Get(modelData, "abortReason").ToString();
        string abortLabel = abortReason switch
        {
            "max_steps_reached" => T("达到动作上限中止", "Stopped at Step Cap"),
            "turn_advance_timeout" => T("换回合超时中止", "Turn Advance Timeout"),
            "settle_timeout" => T("回合结算超时中止", "Settle Timeout"),
            _ => T("推演中途终止", "Takeover Aborted")
        };
        if (isAborted)
        {
            mHead.AddChild(ReviewTheme.MakePill(abortLabel, ReviewTheme.EnergyOrange, 12));
            if (onRetry != null)
            {
                var retryBtn = ReviewTheme.MakeAccentButton(T("重新推演", "Retry"), ReviewTheme.ModelPurple);
                retryBtn.Pressed += onRetry;
                mHead.AddChild(retryBtn);
            }
        }
        else
        {
            mHead.AddChild(ReviewTheme.MakePill(mVictory ? T("胜利", "Victory") : T("战败", "Defeat"), mVictory ? ReviewTheme.AgreeGreen : ReviewTheme.DisagreeRed, 12));
        }
        mBox.AddChild(mHead);
        var mFlow = new HFlowContainer();
        mFlow.AddThemeConstantOverride("h_separation", 8);
        mFlow.AddThemeConstantOverride("v_separation", 4);
        mFlow.AddChild(ReviewTheme.MakePill(T($"回合 {mTurnsCount}", $"{mTurnsCount} Turns"), ReviewTheme.Cream, 12, ReviewTheme.PanelBg));
        Color hpColor = mLost < pLost ? ReviewTheme.AgreeGreen : mLost > pLost ? ReviewTheme.DisagreeRed : ReviewTheme.HpRed;
        string hpSummary = effectiveFromTurn > 1
            ? T($"接管 {mTakeoverHp} → {mFinalHp}（全程 {mStartHp} → {mFinalHp}）", $"Takeover {mTakeoverHp} → {mFinalHp} (Total {mStartHp} → {mFinalHp})")
            : T($"血量 {mStartHp} → {mFinalHp}（净变化 {mFinalHp - mStartHp:+#;-#;0}）", $"HP {mStartHp} → {mFinalHp} ({mFinalHp - mStartHp:+#;-#;0})");
        mFlow.AddChild(ReviewTheme.MakePill(hpSummary, hpColor, 12));
        mFlow.AddChild(ReviewTheme.MakePill(T($"用药：{(mPotions.Length > 0 ? string.Join("、", mPotions) : "无")}", $"Potions: {(mPotions.Length > 0 ? string.Join(", ", mPotions) : "None")}"), ReviewTheme.Aqua, 12));
        var mDeckAdded = Items(Get(modelData, "deckAdded")).Select(Card).ToArray();
        var mDeckRemoved = Items(Get(modelData, "deckRemoved")).Select(Card).ToArray();
        if (mDeckAdded.Length > 0 || mDeckRemoved.Length > 0)
            mFlow.AddChild(ReviewTheme.MakePill(FormatDeckDiffText(mDeckAdded, mDeckRemoved), ReviewTheme.EnergyOrange, 12));
        mBox.AddChild(mFlow);
        banner.AddChild(mCard);

        // Turn-by-turn scrollable comparison list
        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        body.AddChild(scroll);
        var turnsList = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        turnsList.AddThemeConstantOverride("separation", 10);
        scroll.AddChild(turnsList);

        var modelTurns = Items(Get(modelData, "turns")).ToDictionary(t => Get(t, "turn").GetInt32());
        int playerLastTurn = playerTurns.Keys.DefaultIfEmpty(0).Max();
        int modelLastTurn = modelTurns.Keys.DefaultIfEmpty(0).Max();
        int maxTurn = Math.Max(playerLastTurn, modelLastTurn);

        // Build combat-wide enemy roster (targetId -> model & first seen turn) and duplicate-model set
        var enemyRoster = new SortedDictionary<int, (string Model, int FirstTurn)>();
        void CollectRoster(JsonElement enemiesArr, int turnNum)
        {
            foreach (var e in Items(enemiesArr))
            {
                if (Get(e, "target").ValueKind != JsonValueKind.Number || !Get(e, "target").TryGetInt32(out int tid)) continue;
                string mdl = Get(e, "model").ToString();
                if (string.IsNullOrEmpty(mdl)) continue;
                if (!enemyRoster.TryGetValue(tid, out var cur) || turnNum < cur.FirstTurn)
                    enemyRoster[tid] = (mdl, turnNum);
            }
        }
        foreach (var kv in playerTurns)
            foreach (var st in kv.Value)
                CollectRoster(Get(st, "publicView", "enemies"), kv.Key);
        foreach (var kv in modelTurns)
            CollectRoster(Get(kv.Value, "endState", "enemies"), kv.Key);
        var duplicateModels = enemyRoster.Values
            .GroupBy(x => x.Model, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);
        Control? focusCard = null;

        for (int t = 1; t <= maxTurn; t++)
        {
            bool isFocused = t == focusTurn;
            bool isTakeoverStart = effectiveFromTurn > 1 && t == effectiveFromTurn;
            Color cardBorder = isFocused ? ReviewTheme.Gold : isTakeoverStart ? ReviewTheme.ModelPurple : ReviewTheme.CardBorder;
            var turnCard = ReviewTheme.MakeCard(ReviewTheme.CardBg, cardBorder, 12, 10);
            if (isFocused) focusCard = turnCard;

            var turnBox = new VBoxContainer();
            turnBox.AddThemeConstantOverride("separation", 8);
            turnCard.AddChild(turnBox);

            var turnHead = new HBoxContainer();
            turnHead.AddThemeConstantOverride("separation", 8);
            turnBox.AddChild(turnHead);
            turnHead.AddChild(ReviewTheme.MakeLabel(T($"第 {t} 回合", $"Turn {t}"), 14, ReviewTheme.Gold));
            if (isFocused)
                turnHead.AddChild(ReviewTheme.MakePill(T("当前查看回合", "Focused Turn"), ReviewTheme.Gold, 11));
            if (isTakeoverStart)
                turnHead.AddChild(ReviewTheme.MakePill(T("★ 模型自本回合接管", "★ Model Takeover Starts"), ReviewTheme.ModelPurple, 11));

            // Per-turn HP delta pill when both sides have end-of-turn HP
            int? pTurnHp = playerTurns.TryGetValue(t, out var psForHp) && Get(psForHp[^1], "publicView", "hp").ValueKind == JsonValueKind.Number
                ? Get(psForHp[^1], "publicView", "hp").GetInt32() : null;
            int? mTurnHp = modelTurns.TryGetValue(t, out var mtForHp) && Get(mtForHp, "endState", "hp").ValueKind == JsonValueKind.Number
                ? Get(mtForHp, "endState", "hp").GetInt32() : null;
            if (pTurnHp.HasValue && mTurnHp.HasValue)
            {
                int diff = mTurnHp.Value - pTurnHp.Value;
                if (diff != 0)
                    turnHead.AddChild(ReviewTheme.MakePill(
                        diff > 0 ? T($"回合末模型多 {diff} HP", $"Model +{diff} HP") : T($"回合末玩家多 {-diff} HP", $"Player +{-diff} HP"),
                        diff > 0 ? ReviewTheme.AgreeGreen : ReviewTheme.EnergyOrange, 11));
            }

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
                    string txt = string.Join("、", aRows.Select(r => ActionText(st, r, duplicateModels)));
                    pChips.AddChild(ReviewTheme.MakePill(txt, ReviewTheme.Cream, 12, ReviewTheme.CardInnerBg));
                }
                pCol.AddChild(pChips);
                var lastView = Get(pSteps[^1], "publicView");
                if (Get(lastView, "hp").ValueKind == JsonValueKind.Number)
                {
                    string peText = FormatEnemyStatus(Get(lastView, "enemies"), enemyRoster, duplicateModels, t);
                    pCol.AddChild(ReviewTheme.MakeLabel(
                        T($"回合末：生命 {Get(lastView, "hp")} · 格挡 {Get(lastView, "block")}{peText}",
                          $"End: HP {Get(lastView, "hp")} · Block {Get(lastView, "block")}{peText}"),
                        12, ReviewTheme.Subtle, wrap: true));
                    if (t == playerLastTurn && playerPostCombatHp.HasValue && playerPostCombatHp.Value != Get(lastView, "hp").GetInt32())
                    {
                        pCol.AddChild(ReviewTheme.MakeLabel(
                            T($"敌方回合结算后：生命 {playerPostCombatHp.Value}",
                              $"After enemy turn: HP {playerPostCombatHp.Value}"),
                            12, ReviewTheme.AgreeGreen, wrap: true));
                    }
                }
            }
            else
            {
                pCol.AddChild(ReviewTheme.MakeLabel(T("（玩家本场战斗已结束）", "(Player combat ended)"), 12, ReviewTheme.Subtle));
            }

            // Model turn column
            var mCol = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            mCol.AddThemeConstantOverride("separation", 4);
            cols.AddChild(mCol);
            if (t < effectiveFromTurn)
            {
                mCol.AddChild(ReviewTheme.MakeLabel(T("（本回合沿用玩家实战录像）", "(Replayed from actual player log)"), 12, ReviewTheme.Subtle));
            }
            else if (modelTurns.TryGetValue(t, out var mTurn))
            {
                var mChips = new HFlowContainer();
                mChips.AddThemeConstantOverride("h_separation", 5);
                mChips.AddThemeConstantOverride("v_separation", 4);
                foreach (var act in Items(Get(mTurn, "actions")))
                {
                    string desc = FormatModelAction(act, duplicateModels);
                    mChips.AddChild(ReviewTheme.MakePill(desc, ReviewTheme.Cream, 12, ReviewTheme.CardInnerBg));
                }
                mCol.AddChild(mChips);
                var endState = Get(mTurn, "endState");
                if (endState.ValueKind == JsonValueKind.Object)
                {
                    string eText = FormatEnemyStatus(Get(endState, "enemies"), enemyRoster, duplicateModels, t);
                    mCol.AddChild(ReviewTheme.MakeLabel(
                        T($"回合末：生命 {Get(endState, "hp")} · 格挡 {Get(endState, "block")}{eText}",
                          $"End: HP {Get(endState, "hp")} · Block {Get(endState, "block")}{eText}"),
                        12, ReviewTheme.Subtle, wrap: true));
                    if (t == modelLastTurn && !isAborted)
                    {
                        int endHpVal = Get(endState, "hp").ValueKind == JsonValueKind.Number ? Get(endState, "hp").GetInt32() : mFinalHp;
                        bool anyAlive = Items(Get(endState, "enemies")).Any(e => Get(e, "alive").ValueKind != JsonValueKind.False && Get(e, "hp").ValueKind == JsonValueKind.Number && Get(e, "hp").GetInt32() > 0);
                        if (endHpVal != mFinalHp || (mVictory && anyAlive) || (!mVictory && endHpVal > 0))
                        {
                            string outcomeTxt = mVictory
                                ? T($"敌方回合结算后：胜利 · 生命 {mFinalHp}", $"After enemy turn: Victory · HP {mFinalHp}")
                                : T($"敌方回合结算后：战败 · 生命 {mFinalHp}", $"After enemy turn: Defeat · HP {mFinalHp}");
                            mCol.AddChild(ReviewTheme.MakeLabel(outcomeTxt, 12, mVictory ? ReviewTheme.AgreeGreen : ReviewTheme.DisagreeRed, wrap: true));
                        }
                    }
                }
            }
            else
            {
                mCol.AddChild(ReviewTheme.MakeLabel(T("（模型本场战斗已结束）", "(Model combat ended)"), 12, ReviewTheme.Subtle));
            }

            turnsList.AddChild(turnCard);
        }

        if (focusCard != null && focusTurn > 1)
            scroll.CallDeferred("ensure_control_visible", focusCard);
    }

    private static string FormatEnemyStatus(
        JsonElement enemiesArray,
        SortedDictionary<int, (string Model, int FirstTurn)> enemyRoster,
        HashSet<string> duplicateModels,
        int turn)
    {
        var liveById = new Dictionary<int, JsonElement>();
        foreach (var e in Items(enemiesArray))
        {
            if (Get(e, "target").ValueKind == JsonValueKind.Number && Get(e, "target").TryGetInt32(out int tid))
                liveById[tid] = e;
        }
        var parts = new List<string>();
        foreach (var kv in enemyRoster)
        {
            int tid = kv.Key;
            var (model, firstTurn) = kv.Value;
            if (firstTurn > turn) continue;
            string label = FormatMonsterWithOptionalNum(model, tid.ToString(), duplicateModels);
            if (liveById.TryGetValue(tid, out var e) &&
                Get(e, "alive").ValueKind != JsonValueKind.False &&
                Get(e, "hp").ValueKind == JsonValueKind.Number &&
                Get(e, "hp").GetInt32() > 0)
            {
                int hp = Get(e, "hp").GetInt32();
                var tags = new List<string>();
                foreach (var p in Items(Get(e, "powers")))
                {
                    string pid = Get(p, "id").ToString();
                    int amt = Get(p, "amount").ValueKind == JsonValueKind.Number ? Get(p, "amount").GetInt32() : 0;
                    if (amt <= 0) continue;
                    if (pid == "DOOM_POWER") tags.Add(T($"灾厄 {amt}", $"Doom {amt}"));
                    else if (pid == "POISON_POWER") tags.Add(T($"中毒 {amt}", $"Poison {amt}"));
                }
                string tagStr = tags.Count > 0 ? T($"（{string.Join("、", tags)}）", $" ({string.Join(", ", tags)})") : "";
                parts.Add($"{label} {hp}HP{tagStr}");
            }
            else
            {
                parts.Add(T($"{label} 已死亡", $"{label} Dead"));
            }
        }
        return parts.Count > 0 ? " · " + string.Join(", ", parts) : "";
    }

    private static string FormatDeckDiffText(string[] added, string[] removed)
    {
        var parts = new List<string>();
        foreach (var g in removed.GroupBy(x => x))
            parts.Add(g.Count() > 1 ? $"-{g.Key}×{g.Count()}" : $"-{g.Key}");
        foreach (var g in added.GroupBy(x => x))
            parts.Add(g.Count() > 1 ? $"+{g.Key}×{g.Count()}" : $"+{g.Key}");
        return T("牌组变动：", "Deck: ") + string.Join("、", parts);
    }

    private static string FormatModelAction(JsonElement act, HashSet<string>? duplicateModels = null)
    {
        int verb = Get(act, "verb").ValueKind == JsonValueKind.Number ? Get(act, "verb").GetInt32() : 0;
        if (verb == 1) return T("结束回合", "End Turn");
        string tm = Get(act, "targetModel").ToString();
        string tid = Get(act, "target").ValueKind == JsonValueKind.Number ? Get(act, "target").ToString() : "";
        string target = tm.Length > 0 ? " → " + FormatMonsterWithOptionalNum(tm, tid, duplicateModels) : "";
        if (verb == 3)
        {
            string card = Loc("cards", Get(act, "card") + ".title", Get(act, "card").ToString());
            string lvl = Get(act, "level").ToString();
            if (lvl.Length > 0 && lvl != "0") card += "+" + lvl;
            return card + target;
        }
        if (verb == 4)
        {
            string pot = Loc("potions", Get(act, "potion") + ".title", Get(act, "potion").ToString());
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
