using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.addons.mega_text;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.RunHistoryScreen;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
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
                history.Acts.ToArray(), actAncients, actBosses, history.GameMode.ToString(), history.Modifiers.Count > 0);
            button.Connect(NClickableControl.SignalName.Released, Callable.From<NButton>(_ => reader.Open()));
        }
    }
}

internal sealed class HistoryReader(Node screen, NButton button, string journal, string id, string character, int finalFloor, string outcome, MegaCrit.Sts2.Core.Models.ModelId[] acts, string?[] actAncients, string?[] actBosses, string gameMode = "Standard", bool hasModifiers = false)
{
    private CanvasLayer? overlay;
    private VBoxContainer? body;
    private Label? statusLabel;
    private ProgressBar? statusBar;
    private Theme? theme;
    private JsonElement? cachedReport;
    private string? cachedReportPath;
    private bool loading;
    private bool showTrivialSteps;
    private int diffScope; // 0 = all, 1 = combat, 2 = macro
    private int activeRawIndex = -1;
    private int bgRefreshQueued;

    private sealed class ActiveLoadJob
    {
        public Task<(string Path, JsonElement Report)> Task { get; set; } = null!;
        public double Percent { get; set; }
        public string Message { get; set; } = "";
        public List<Action<double, string>> Listeners { get; } = new();
    }

    // Accessed on the Godot main thread. Reopening the history screen reuses an active job AND its live progress.
    private static readonly Dictionary<string, ActiveLoadJob> active = new();

    private static string GameModeLabel(string mode) => mode switch
    {
        "Blitz" => ReviewI18n.T("极速模式", "Blitz"),
        "Daily" => ReviewI18n.T("每日挑战", "Daily"),
        "Dread" => ReviewI18n.T("恐惧模式", "Dread"),
        "Custom" => ReviewI18n.T("自定义模式", "Custom"),
        _ => mode
    };

    private string? GetUnsupportedRunReason()
    {
        if (!string.IsNullOrEmpty(gameMode) && gameMode != "Standard")
            return ReviewI18n.T(
                $"暂不支持「{GameModeLabel(gameMode)}」对局的模型复盘（当前仅支持单人标准模式）。",
                $"Model review is not supported for {GameModeLabel(gameMode)} runs (Standard single-player only).");
        if (hasModifiers)
            return ReviewI18n.T(
                "暂不支持包含自定义词条的对局复盘（当前仅支持无词条的单人标准模式）。",
                "Model review is not supported for runs with custom modifiers (unmodified Standard single-player only).");
        if (File.Exists(journal))
        {
            try
            {
                using var sr = new StreamReader(journal);
                string? firstLine = sr.ReadLine();
                if (!string.IsNullOrWhiteSpace(firstLine))
                {
                    using var doc = JsonDocument.Parse(firstLine);
                    var h = doc.RootElement;
                    string mode = Get(h, "mode").ToString();
                    if (!string.IsNullOrEmpty(mode) && mode != "Standard")
                        return ReviewI18n.T(
                            $"暂不支持「{GameModeLabel(mode)}」对局的模型复盘（当前仅支持单人标准模式）。",
                            $"Model review is not supported for {GameModeLabel(mode)} runs (Standard single-player only).");
                    if (Items(Get(h, "modifiers")).Length > 0)
                        return ReviewI18n.T(
                            "暂不支持包含自定义词条的对局复盘（当前仅支持无词条的单人标准模式）。",
                            "Model review is not supported for runs with custom modifiers (unmodified Standard single-player only).");
                    if (Get(h, "custom").ValueKind == JsonValueKind.True &&
                        (!Get(h, "ascension").TryGetInt32(out int asc) || asc != 10))
                        return ReviewI18n.T(
                            "暂不支持该自定义种子对局的模型复盘（仅支持常规标准模式或进阶 10 自定义种子）。",
                            "Model review is not supported for this custom-seed run (Standard or Ascension 10 custom seed only).");
                }
            }
            catch { }
        }
        return null;
    }

    internal async void Open()
    {
        if (overlay != null && GodotObject.IsInstanceValid(overlay))
            return;

        theme ??= ReviewTheme.Create(ReviewTheme.FindGameFont(screen));
        string? unsupportedReason = GetUnsupportedRunReason();
        if (unsupportedReason == null && ReviewConfig.Current.WarmupMode == WorkerWarmupMode.OnReviewOpen)
            CombatReplayView.Warmup(character);
        var (layer, container, _) = ReviewTheme.CreateOverlay(
            screen,
            ReviewI18n.T($"赛后复盘 · {CharacterName(character)}", $"Post-Game Review · {CharacterName(character)}"),
            ReviewI18n.T($"末层 {finalFloor} · {outcome}", $"Floor {finalFloor} · {outcome}"),
            new Vector2(1580, 940),
            theme,
            layerOrder: 100,
            onClose: () => { overlay = null; body = null; statusLabel = null; statusBar = null; });
        overlay = layer;
        body = container;

        if (unsupportedReason != null)
        {
            ShowStatus(unsupportedReason, ReviewTheme.EnergyOrange);
            return;
        }

        if (cachedReport is { } ready)
        {
            RenderReport(ready);
            return;
        }

        if (!File.Exists(journal))
        {
            ShowStatus(ReviewI18n.T("本局没有找到逐步记录。", "No step journal found for this run."), ReviewTheme.Muted);
            return;
        }

        ShowStatus(ReviewI18n.T("正在查找或生成本局的模型复盘报告...", "Finding or generating post-game review report..."), ReviewTheme.Gold, withProgress: true);
        if (loading)
        {
            if (active.TryGetValue(journal, out var curJob) && !string.IsNullOrEmpty(curJob.Message))
                UpdateProgressUI(curJob.Percent, curJob.Message);
            return;
        }
        loading = true;

        if (!active.TryGetValue(journal, out var job))
        {
            job = new ActiveLoadJob
            {
                Percent = 0,
                Message = ReviewI18n.T("正在查找或生成本局的模型复盘报告...", "Finding or generating post-game review report...")
            };
            job.Task = Task.Run(() => ResolveReport(job));
            active[journal] = job;
        }

        Action<double, string> onProgress = (pct, msg) => UpdateProgressUI(pct, msg);
        job.Listeners.Add(onProgress);
        if (!string.IsNullOrEmpty(job.Message))
            UpdateProgressUI(job.Percent, job.Message);

        try
        {
            var (repPath, report) = await job.Task;
            cachedReportPath = repPath;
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
            job.Listeners.Remove(onProgress);
            loading = false;
            if (active.TryGetValue(journal, out var pending) && ReferenceEquals(pending, job))
                active.Remove(journal);
        }
    }

    private void ShowStatus(string text, Color color, bool withProgress = false)
    {
        if (body == null) return;
        ClearChildren(body);
        var card = ReviewTheme.MakeCard(padH: 20, padV: 24);
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 12);
        card.AddChild(box);
        statusLabel = ReviewTheme.MakeLabel(text, 16, color, wrap: true);
        box.AddChild(statusLabel);
        if (withProgress)
        {
            statusBar = new ProgressBar
            {
                MinValue = 0,
                MaxValue = 100,
                Value = 0,
                ShowPercentage = true,
                CustomMinimumSize = new Vector2(0, 24)
            };
            box.AddChild(statusBar);
        }
        else
        {
            statusBar = null;
        }
        body.AddChild(card);
    }

    private void UpdateProgressUI(double percent, string text)
    {
        if (statusLabel != null && GodotObject.IsInstanceValid(statusLabel))
            statusLabel.Text = text;
        if (statusBar != null && GodotObject.IsInstanceValid(statusBar))
            statusBar.Value = Math.Clamp(percent, 0, 100);
    }

    private async Task<(string Path, JsonElement Report)> ResolveReport(ActiveLoadJob job)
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
        info.Environment["PYTHONUNBUFFERED"] = "1";
        info.ArgumentList.Add(env.ResolverScript);
        info.ArgumentList.Add(journal);
        info.ArgumentList.Add(env.ModelsDir);
        using var process = Process.Start(info) ?? throw new IOException("无法启动本地分析器");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errLines = new List<string>();
        while (await process.StandardError.ReadLineAsync() is { } line)
        {
            if (line.StartsWith("PROGRESS ", StringComparison.Ordinal))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 4)
                {
                    var frac = parts[1].Split('/');
                    int done = frac.Length == 2 && int.TryParse(frac[0], out int d) ? d : 0;
                    int total = frac.Length == 2 && int.TryParse(frac[1], out int t) && t > 0 ? t : 1;
                    string fl = parts[2];
                    string stage = parts[3];
                    double pct = stage == "loading_model" ? 5.0 : 5.0 + 95.0 * done / total;
                    string msg = stage == "loading_model"
                        ? ReviewI18n.T("正在加载角色模型权重...", "Loading character model checkpoint...")
                        : ReviewI18n.T($"正在离线分析本局决策 · {pct:F0}%（{done}/{total} 步 · 第 {fl} 层）",
                                       $"Analyzing run decisions · {pct:F0}% ({done}/{total} steps · Floor {fl})");
                    job.Percent = pct;
                    job.Message = msg;
                    Callable.From(() =>
                    {
                        foreach (var cb in job.Listeners.ToArray())
                        {
                            try { cb(pct, msg); } catch { }
                        }
                    }).CallDeferred();
                }
            }
            else if (!string.IsNullOrWhiteSpace(line))
            {
                errLines.Add(line);
            }
        }
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidDataException(errLines.TakeLast(3).Aggregate("", (s, l) => s + l + " "));
        string repPath = (await outputTask).Trim();
        return (repPath, ReadReport(repPath, id, character));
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

    private void RenderReport(JsonElement report, int restoreRawIndex = -1)
    {
        if (body == null) return;
        ClearChildren(body);
        var rawSteps = report.GetProperty("steps").EnumerateArray()
            .Where(s => Get(s, "actual", "status").ToString() != "room_declined")
            .ToArray();
        if (rawSteps.Length == 0)
        {
            ShowStatus(ReviewI18n.T("没有可浏览的步骤。", "No steps available."), ReviewTheme.Muted);
            return;
        }

        var rawPhases = Phases(rawSteps);
        StepFormatter.SetEquivalentShopFloors(ShopReviewView.ComputeEquivalentShopFloors(journal, id, character, rawSteps));
        var (eqRewFloors, diffRewFloors) = RewardReviewHelper.ComputeRewardOutcomes(journal, id, character, rawSteps);
        StepFormatter.SetRewardOutcomeFloors(eqRewFloors, diffRewFloors);
        var keptIndices = new List<int>(rawSteps.Length);
        int hiddenTrivial = 0;
        for (int idx = 0; idx < rawSteps.Length; idx++)
        {
            if (!showTrivialSteps && IsTrivialOutOfCombatStep(rawSteps, idx, rawPhases[idx]))
                hiddenTrivial++;
            else
                keptIndices.Add(idx);
        }
        if (keptIndices.Count == 0)
            keptIndices.AddRange(Enumerable.Range(0, rawSteps.Length));

        var rawIdxOf = keptIndices.ToArray();
        var steps = rawIdxOf.Select(idx => rawSteps[idx]).ToArray();
        var phases = rawIdxOf.Select(idx => rawPhases[idx]).ToArray();

        // Top summary strip: split combat vs macro stats (each shop counts at most 1 macro diff)
        int combatAgrees = 0, combatDiffs = 0, macroAgrees = 0, macroDiffs = 0;
        var countedShopDiffs = new HashSet<(string Seg, string Floor)>();
        var shopPhaseLabel = ReviewI18n.T("商店", "Shop");
        for (int idx = 0; idx < steps.Length; idx++)
        {
            bool isCombat = IsCombatStep(steps[idx], phases[idx]);
            if (IsAgreement(rawSteps, rawIdxOf[idx]))
            {
                if (isCombat) combatAgrees++; else macroAgrees++;
            }
            else if (IsDisagreement(rawSteps, rawIdxOf[idx]))
            {
                if (isCombat)
                {
                    combatDiffs++;
                }
                else
                {
                    if (phases[idx] == shopPhaseLabel)
                    {
                        var skey = (Get(steps[idx], "segment").ToString(), Get(steps[idx], "floor").ToString());
                        if (!countedShopDiffs.Add(skey)) continue;
                    }
                    macroDiffs++;
                }
            }
        }
        int agrees = combatAgrees + macroAgrees;
        int diffs = combatDiffs + macroDiffs;
        int compared = agrees + diffs;
        int combatCompared = combatAgrees + combatDiffs;
        int macroCompared = macroAgrees + macroDiffs;
        string modelFile = Get(report, "model", "file").ToString();
        void OnBackgroundSimCompleted()
        {
            if (System.Threading.Interlocked.Exchange(ref bgRefreshQueued, 1) != 0) return;
            Callable.From(() =>
            {
                System.Threading.Interlocked.Exchange(ref bgRefreshQueued, 0);
                if (body == null || !GodotObject.IsInstanceValid(body)) return;
                RenderReport(report, activeRawIndex);
            }).CallDeferred();
        }
        ShopReviewView.EnsureBackgroundShopReplays(journal, id, character, rawSteps, OnBackgroundSimCompleted);
        RestReviewHelper.EnsureBackgroundRestReplays(journal, id, character, rawSteps, OnBackgroundSimCompleted);
        RewardReviewHelper.EnsureBackgroundRewardReplays(journal, id, character, rawSteps, OnBackgroundSimCompleted);

        var summaryRow = new HBoxContainer();
        summaryRow.AddThemeConstantOverride("separation", 8);
        body.AddChild(summaryRow);
        summaryRow.AddChild(ReviewTheme.MakePill(ReviewI18n.T($"共 {steps.Length} 步", $"{steps.Length} Steps"), ReviewTheme.Cream, 12, ReviewTheme.CardInnerBg));
        if (compared > 0)
            summaryRow.AddChild(ReviewTheme.MakePill(ReviewI18n.T($"总一致 {(double)agrees / compared:P1}", $"Total {(double)agrees / compared:P1}"), ReviewTheme.AgreeGreen, 12));
        if (combatCompared > 0)
            summaryRow.AddChild(ReviewTheme.MakePill(
                ReviewI18n.T($"局内分歧 {combatDiffs}/{combatCompared}（一致 {(double)combatAgrees / combatCompared:P0}）", $"Combat Diff {combatDiffs}/{combatCompared} ({(double)combatAgrees / combatCompared:P0} Agree)"),
                combatDiffs > 0 ? ReviewTheme.DisagreeRed : ReviewTheme.PlayerBlue, 12));
        if (macroCompared > 0)
            summaryRow.AddChild(ReviewTheme.MakePill(
                ReviewI18n.T($"局外分歧 {macroDiffs}/{macroCompared}（一致 {(double)macroAgrees / macroCompared:P0}）", $"Macro Diff {macroDiffs}/{macroCompared} ({(double)macroAgrees / macroCompared:P0} Agree)"),
                macroDiffs > 0 ? ReviewTheme.EnergyOrange : ReviewTheme.Gold, 12));
        var turnDiffBadgeHost = new HBoxContainer();
        turnDiffBadgeHost.AddThemeConstantOverride("separation", 6);
        summaryRow.AddChild(turnDiffBadgeHost);

        int gapsCount = steps.Count(s => Get(s, "kind").ToString() == "gap");
        if (gapsCount > 0)
        {
            string warnText = ReviewI18n.T($"含记录缺口/倒带（{gapsCount} 处）", $"Gaps/Rewind ({gapsCount})");
            var warnPill = ReviewTheme.MakePill(warnText, ReviewTheme.EnergyOrange, 12);
            warnPill.TooltipText = ReviewI18n.T(
                "检测到时间线缺口或 Mod 倒带/重载，对应节点的记录或复盘结果可能不准确（正常从主菜单退出重进不会触发此警告）。",
                "Timeline gap or mod-based rewind/reload detected; records or review results at affected nodes may be inaccurate.");
            summaryRow.AddChild(warnPill);
        }

        if (hiddenTrivial > 0 || showTrivialSteps)
        {
            var trivialBtn = new Button
            {
                Text = showTrivialSteps
                    ? ReviewI18n.T("隐藏常规步骤", "Hide Trivial")
                    : ReviewI18n.T($"已隐藏 {hiddenTrivial} 步常规", $"Hidden {hiddenTrivial} Trivial")
            };
            trivialBtn.AddThemeFontSizeOverride("font_size", 12);
            trivialBtn.Pressed += () =>
            {
                showTrivialSteps = !showTrivialSteps;
                RenderReport(report);
            };
            summaryRow.AddChild(trivialBtn);
        }

        Action<int, int, int>? jumpToTurnHandler = null;
        Action? refreshTurnBtnCallback = null;
        Action? onTurnAnalysisUpdated = null;
        Button? practiceBtn = null;
        if (overlay != null && GodotObject.IsInstanceValid(overlay) &&
            overlay.FindChild("HeaderActions", true, false) is HBoxContainer headerActions)
        {
            ClearChildren(headerActions);
            practiceBtn = ReviewTheme.MakeAccentButton(ReviewI18n.T("▶ 从此步重玩", "▶ Play From Here"), ReviewTheme.AgreeGreen);
            practiceBtn.CustomMinimumSize = new Vector2(138, 32);
            headerActions.AddChild(practiceBtn);
            if (!string.IsNullOrEmpty(cachedReportPath) && File.Exists(cachedReportPath))
            {
                var turnDiffBtn = ReviewTheme.MakeAccentButton(ReviewI18n.T("★ 深度回合分析", "★ Turn Diffs"), ReviewTheme.ModelPurple);
                turnDiffBtn.CustomMinimumSize = new Vector2(156, 32);

                void RefreshTurnDiffBtn()
                {
                    if (!GodotObject.IsInstanceValid(turnDiffBtn)) return;
                    var summary = TurnDiffView.TryReadSummary(journal, id, character);
                    var live = TurnDiffView.GetLiveState(journal, id);
                    if (live.Running)
                        turnDiffBtn.Text = ReviewI18n.T($"深度分析中 {live.Percent:F0}%", $"Analyzing {live.Percent:F0}%");
                    else if (summary is { Completed: true } ts)
                        turnDiffBtn.Text = ReviewI18n.T($"★ 回合分歧 {ts.Diffs}/{ts.Total}", $"★ Turn Diff {ts.Diffs}/{ts.Total}");
                    else if (summary is { FinishedWithGaps: true } tg)
                        turnDiffBtn.Text = ReviewI18n.T($"★ 回合分歧 {tg.Diffs}/{tg.Total}（缺录像）", $"★ Turn Diff {tg.Diffs}/{tg.Total} (Partial)");
                    else if (summary is { FailedTurns: > 0 } tf)
                        turnDiffBtn.Text = ReviewI18n.T($"★ 回合分歧 {tf.Diffs}/{tf.Total}（{tf.FailedTurns} 失败）", $"★ Turn Diff {tf.Diffs}/{tf.Total} ({tf.FailedTurns} err)");
                    else if (live.Error != null)
                        turnDiffBtn.Text = ReviewI18n.T("深度分析失败（重试）", "Analysis Failed");
                    else if (summary is { } partial)
                        turnDiffBtn.Text = ReviewI18n.T($"继续回合分析 ({partial.Diffs})", $"Resume ({partial.Diffs})");
                    else
                        turnDiffBtn.Text = ReviewI18n.T("★ 深度回合分析", "★ Turn Diffs");
                    onTurnAnalysisUpdated?.Invoke();
                }

                refreshTurnBtnCallback = RefreshTurnDiffBtn;
                TurnDiffView.Subscribe(journal, id, RefreshTurnDiffBtn);
                RefreshTurnDiffBtn();

                turnDiffBtn.Pressed += () =>
                {
                    var summary = TurnDiffView.TryReadSummary(journal, id, character);
                    var live = TurnDiffView.GetLiveState(journal, id);
                    bool readyToView = summary != null;
                    if (!readyToView && !live.Running && live.Error == null)
                    {
                        TurnDiffView.StartBackground(journal, cachedReportPath!, id, character, RefreshTurnDiffBtn);
                        return;
                    }
                    TurnDiffView.Open(
                        screen, theme!, journal, cachedReportPath!, id, character,
                        (fl, cb, tn) => jumpToTurnHandler?.Invoke(fl, cb, tn),
                        RefreshTurnDiffBtn);
                };
                headerActions.AddChild(turnDiffBtn);
            }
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
        nav.AddThemeConstantOverride("separation", 6);
        navCard.AddChild(nav);

        var floors = new OptionButton { CustomMinimumSize = new Vector2(112, 0), ClipText = true };
        var phase = new OptionButton { CustomMinimumSize = new Vector2(150, 0), ClipText = true };
        var pickerSlot = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        var picker = new OptionButton { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill, ClipText = true };
        pickerSlot.AddChild(picker);
        var previous = new Button { Text = ReviewI18n.T("◀ 上一步", "◀ Prev"), CustomMinimumSize = new Vector2(82, 0) };
        var next = new Button { Text = ReviewI18n.T("下一步 ▶", "Next ▶"), CustomMinimumSize = new Vector2(82, 0) };
        var diffFilter = new OptionButton { CustomMinimumSize = new Vector2(156, 0), ClipText = true };
        diffFilter.AddItem(ReviewI18n.T($"全部分歧 ({diffs})", $"All Diff ({diffs})"), 0);
        diffFilter.AddItem(ReviewI18n.T($"局内分歧 ({combatDiffs})", $"Combat ({combatDiffs})"), 1);
        diffFilter.AddItem(ReviewI18n.T($"局外分歧 ({macroDiffs})", $"Macro ({macroDiffs})"), 2);
        diffFilter.Select(Math.Clamp(diffScope, 0, 2));
        var prevDiff = ReviewTheme.MakeAccentButton(ReviewI18n.T("◀ 上一处", "◀ Diff"), ReviewTheme.DisagreeRed);
        prevDiff.CustomMinimumSize = new Vector2(92, 0);
        var nextDiff = ReviewTheme.MakeAccentButton(ReviewI18n.T("下一处 ▶", "Diff ▶"), ReviewTheme.DisagreeRed);
        nextDiff.CustomMinimumSize = new Vector2(92, 0);
        var contextActionSlot = new HBoxContainer { CustomMinimumSize = new Vector2(132, 0) };
        var mapButton = ReviewTheme.MakeAccentButton(ReviewI18n.T("查看当时地图", "View Map"), ReviewTheme.Gold);
        mapButton.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var shopButton = ReviewTheme.MakeAccentButton(ReviewI18n.T("商店复盘", "Shop Review"), ReviewTheme.Aqua);
        shopButton.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var replayButton = ReviewTheme.MakeAccentButton(ReviewI18n.T("模型接管推演", "Model Takeover"), ReviewTheme.ModelPurple);
        replayButton.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        contextActionSlot.AddChild(mapButton);
        contextActionSlot.AddChild(shopButton);
        contextActionSlot.AddChild(replayButton);

        foreach (var ctrl in new Control[] { floors, phase, pickerSlot, previous, next, diffFilter, prevDiff, nextDiff, contextActionSlot })
            nav.AddChild(ctrl);

        // Main two-column detail area + embedded shop overview container
        var split = new HBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        split.AddThemeConstantOverride("separation", 14);
        body.AddChild(split);

        var shopOverviewHost = new VBoxContainer
        {
            Visible = false,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        shopOverviewHost.AddThemeConstantOverride("separation", 10);
        body.AddChild(shopOverviewHost);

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

        var floorKeys = steps.Select(s => Get(s, "floor").ToString()).Distinct().ToList();
        foreach (var key in floorKeys)
            floors.AddItem(key.Length == 0 ? ReviewI18n.T("楼层未知", "Unknown") : ReviewI18n.T($"第 {key} 层", $"Floor {key}"));

        var seenShopMacroDiff = new HashSet<(string Seg, string Floor)>();
        var allDiffList = new List<int>();
        var combatDiffList = new List<int>();
        var macroDiffList = new List<int>();
        for (int i = 0; i < steps.Length; i++)
        {
            if (!IsDisagreement(rawSteps, rawIdxOf[i])) continue;
            if (IsCombatStep(steps[i], phases[i]))
            {
                allDiffList.Add(i);
                combatDiffList.Add(i);
            }
            else
            {
                if (phases[i] == shopPhaseLabel)
                {
                    var skey = (Get(steps[i], "segment").ToString(), Get(steps[i], "floor").ToString());
                    if (!seenShopMacroDiff.Add(skey)) continue;
                }
                allDiffList.Add(i);
                macroDiffList.Add(i);
            }
        }
        int[] allDiffIndexes = allDiffList.ToArray();
        int[] combatDiffIndexes = combatDiffList.ToArray();
        int[] macroDiffIndexes = macroDiffList.ToArray();
        int[] turnDiffIndexes = Array.Empty<int>();
        int[] CurrentDiffIndexes() => diffScope switch { 1 => combatDiffIndexes, 2 => macroDiffIndexes, 3 => turnDiffIndexes, _ => allDiffIndexes };

        const int ByTurnPhaseId = -2;
        const int ShopOverviewPhaseId = -3;
        int current = -1;
        bool byTurnMode = false;
        bool shopOverviewMode = false;
        var currentFloorTurns = new List<(int Floor, int Combat, int Turn, int FirstRawIdx, bool HasStepDiff)>();
        int currentTurnIdx = -1;
        Action<int>? focusFloor = null;

        void RefreshPracticeButton()
        {
            if (practiceBtn == null || !GodotObject.IsInstanceValid(practiceBtn)) return;
            if (current < 0 || current >= steps.Length)
            {
                practiceBtn.Disabled = true;
                return;
            }
            var cur = byTurnMode && (uint)currentTurnIdx < currentFloorTurns.Count
                ? rawSteps[currentFloorTurns[currentTurnIdx].FirstRawIdx]
                : steps[current];
            int fl = Get(cur, "floor").ValueKind == JsonValueKind.Number && Get(cur, "floor").TryGetInt32(out int fv) ? fv : 0;
            bool inCombat = byTurnMode || IsCombatStep(cur, phases[current]);
            if (inCombat)
            {
                int cb = Get(cur, "combat").ValueKind == JsonValueKind.Number && Get(cur, "combat").TryGetInt32(out int cv) ? cv : 0;
                bool hasMcr = Recorder.FindArchivedReplay(journal, id, fl, cb) != null;
                practiceBtn.Disabled = !hasMcr;
                practiceBtn.Text = hasMcr
                    ? (byTurnMode ? ReviewI18n.T("▶ 从本回合重玩", "▶ Play Turn") : ReviewI18n.T("▶ 从此步重玩", "▶ Play Step"))
                    : ReviewI18n.T("无本场录像", "No Replay");
            }
            else
            {
                string kindStr = Get(cur, "kind").ToString();
                bool wantPost = kindStr is "Reward" or "CardReward" or "Map";
                bool hasSave = Recorder.FindArchivedFloorSave(journal, id, fl, postRoom: wantPost) != null;
                practiceBtn.Disabled = !hasSave;
                practiceBtn.Text = hasSave
                    ? (shopOverviewMode || kindStr == "Map"
                        ? ReviewI18n.T("▶ 从本层重玩", "▶ Play Floor")
                        : ReviewI18n.T("▶ 从此步重玩", "▶ Play Step"))
                    : ReviewI18n.T("无本层快照", "No Floor Save");
            }
            ReviewTheme.FitButtonText(practiceBtn, 13, 10, 20);
        }

        if (practiceBtn != null)
        {
            practiceBtn.Pressed += () =>
            {
                if (current < 0 || current >= steps.Length) return;
                var cur = byTurnMode && (uint)currentTurnIdx < currentFloorTurns.Count
                    ? rawSteps[currentFloorTurns[currentTurnIdx].FirstRawIdx]
                    : steps[current];
                int fl = Get(cur, "floor").ValueKind == JsonValueKind.Number && Get(cur, "floor").TryGetInt32(out int fv) ? fv : 0;
                bool inCombat = byTurnMode || IsCombatStep(cur, phases[current]);
                Action closeReview = () =>
                {
                    if (overlay != null && GodotObject.IsInstanceValid(overlay))
                        overlay.QueueFree();
                    overlay = null;
                    body = null;
                };
                if (inCombat)
                {
                    int cb = Get(cur, "combat").ValueKind == JsonValueKind.Number && Get(cur, "combat").TryGetInt32(out int cv) ? cv : 0;
                    int tn = byTurnMode && (uint)currentTurnIdx < currentFloorTurns.Count
                        ? currentFloorTurns[currentTurnIdx].Turn
                        : (Get(cur, "turn").ValueKind == JsonValueKind.Number && Get(cur, "turn").TryGetInt32(out int tv) ? tv : 1);
                    int stepInTurn = 0;
                    if (!byTurnMode)
                    {
                        int curRawIdx = rawIdxOf[current];
                        string seg = Get(cur, "segment").ToString();
                        for (int k = 0; k < curRawIdx; k++)
                        {
                            var rk = rawSteps[k];
                            if (Get(rk, "segment").ToString() != seg ||
                                Get(rk, "floor").ToString() != fl.ToString() ||
                                Get(rk, "combat").ToString() != cb.ToString() ||
                                Get(rk, "turn").ToString() != tn.ToString())
                                continue;
                            if (Get(rk, "kind").ToString() == "Combat" &&
                                Get(rk, "actual", "status").ToString() == "confirmed")
                                stepInTurn++;
                        }
                    }
                    string? mcr = Recorder.FindArchivedReplay(journal, id, fl, cb);
                    if (mcr == null) return;
                    string lbl = stepInTurn > 0
                        ? ReviewI18n.T($"第 {tn} 回合第 {stepInTurn + 1} 步", $"T{tn} Step {stepInTurn + 1}")
                        : ReviewI18n.T($"第 {tn} 回合", $"Turn {tn}");
                    PracticeBranch.StartFromCombatReplay(mcr, fl, tn, stepInTurn, lbl, closeReview);
                }
                else
                {
                    string kindStr = Get(cur, "kind").ToString();
                    bool wantPost = kindStr is "Reward" or "CardReward" or "Map";
                    string? savePath = Recorder.FindArchivedFloorSave(journal, id, fl, postRoom: wantPost);
                    if (savePath == null) return;

                    var prefixSteps = new List<PracticeBranch.RoomPrefixStep>();
                    bool openShopInv = false;
                    int curRawIdx = rawIdxOf[current];
                    string seg = Get(cur, "segment").ToString();

                    if (!shopOverviewMode && kindStr != "Map")
                    {
                        for (int k = 0; k < curRawIdx; k++)
                        {
                            var rk = rawSteps[k];
                            if (Get(rk, "segment").ToString() != seg || Get(rk, "floor").ToString() != fl.ToString())
                                continue;
                            string rkKind = Get(rk, "kind").ToString();
                            var actObj = Get(rk, "actual");
                            string actSt = Get(actObj, "status").ToString();
                            var actRows = Items(Get(actObj, "rows"));
                            if (actSt != "confirmed" || actRows.Length != 1 || !actRows[0].TryGetInt32(out int rowIdx))
                                continue;
                            var rows = Items(Get(rk, "rows"));
                            if ((uint)rowIdx >= rows.Length) continue;
                            var chosenRow = rows[rowIdx];
                            string verb = Get(chosenRow, "verb").ToString();
                            string label = Get(chosenRow, "label").ToString();
                            int srcIdx = Get(chosenRow, "source").ValueKind == JsonValueKind.Number && Get(chosenRow, "source").TryGetInt32(out int si) ? si : -1;

                            if (phases[current] == shopPhaseLabel && rkKind == "Shop")
                            {
                                openShopInv = true;
                                if (verb == "5")
                                    prefixSteps.Add(new PracticeBranch.RoomPrefixStep("DiscardPotion", label, srcIdx));
                                else if (label == "MerchantCardRemovalEntry")
                                {
                                    string remCard = "";
                                    int remUpg = 0;
                                    if (k + 1 < curRawIdx && Get(rawSteps[k + 1], "kind").ToString() == "CardSelect")
                                    {
                                        var csStep = rawSteps[k + 1];
                                        var csRows = Items(Get(csStep, "actual", "rows"));
                                        if (csRows.Length == 1 && csRows[0].TryGetInt32(out int csRowIdx))
                                        {
                                            var cand = Items(Get(csStep, "candidates")).FirstOrDefault(c => Get(c, "row").TryGetInt32(out int cr) && cr == csRowIdx);
                                            if (cand.ValueKind == JsonValueKind.Object)
                                            {
                                                remCard = Get(cand, "card").ToString();
                                                remUpg = Get(cand, "level").ValueKind == JsonValueKind.Number && Get(cand, "level").TryGetInt32(out int lv) ? lv : 0;
                                            }
                                        }
                                    }
                                    prefixSteps.Add(new PracticeBranch.RoomPrefixStep("ShopRemoval", label, srcIdx, remCard, remUpg));
                                }
                                else if (verb is "11" or "12")
                                    prefixSteps.Add(new PracticeBranch.RoomPrefixStep("ShopBuy", label, srcIdx));
                            }
                            else if (kindStr == "Event" && rkKind == "Event" && verb is "11" or "12")
                            {
                                prefixSteps.Add(new PracticeBranch.RoomPrefixStep("EventChoose", label, rowIdx));
                            }
                            else if (kindStr is "Reward" or "CardReward" && rkKind == "Reward")
                            {
                                if (verb == "5")
                                    prefixSteps.Add(new PracticeBranch.RoomPrefixStep("DiscardPotion", label, srcIdx));
                                else if (verb is "11" or "12")
                                {
                                    string pickedCard = "";
                                    if (label is "CardReward" or "SpecialCardReward" && k + 1 < curRawIdx && Get(rawSteps[k + 1], "kind").ToString() == "CardReward")
                                    {
                                        var crAct = Get(rawSteps[k + 1], "actual");
                                        string crLbl = Get(crAct, "label").ToString();
                                        if (crLbl != "Skip" && crLbl != "SKIP") pickedCard = crLbl;
                                    }
                                    prefixSteps.Add(new PracticeBranch.RoomPrefixStep("RewardClaim", label, srcIdx, pickedCard));
                                }
                            }
                        }
                        if (kindStr == "CardReward")
                            prefixSteps.Add(new PracticeBranch.RoomPrefixStep("OpenCardReward", "CardReward"));
                        if (phases[current] == shopPhaseLabel && !shopOverviewMode)
                            openShopInv = true;
                    }

                    string lbl = prefixSteps.Count > 0
                        ? $"{phases[current]} · 第 {prefixSteps.Count + 1} 步"
                        : phases[current];
                    PracticeBranch.StartFromFloorSave(savePath, fl, lbl, closeReview, prefixSteps, openShopInv);
                }
            };
        }

        void RefreshDiffButtons()
        {
            var pool = CurrentDiffIndexes();
            prevDiff.Disabled = current < 0 || !pool.Any(d => d < current);
            nextDiff.Disabled = current < 0 || !pool.Any(d => d > current);
            RefreshPracticeButton();
            ReviewTheme.FitButtonText(floors);
            ReviewTheme.FitButtonText(phase);
            ReviewTheme.FitButtonText(diffFilter);
            ReviewTheme.FitButtonText(replayButton);
            ReviewTheme.FitButtonText(mapButton);
        }

        void RefreshTurnDiffBadgeAndFilter()
        {
            if (!GodotObject.IsInstanceValid(turnDiffBadgeHost) || !GodotObject.IsInstanceValid(diffFilter)) return;
            ClearChildren(turnDiffBadgeHost);
            var sum = TurnDiffView.TryReadSummary(journal, id, character);
            var live = TurnDiffView.GetLiveState(journal, id);
            if (sum is not { } s || (!s.Completed && !s.FinishedWithGaps) || live.Running)
            {
                turnDiffIndexes = Array.Empty<int>();
                int idx3 = diffFilter.GetItemIndex(3);
                if (idx3 >= 0) diffFilter.RemoveItem(idx3);
                if (diffScope == 3) { diffScope = 0; diffFilter.Select(0); }
                RefreshDiffButtons();
                return;
            }
            int validTurns = Math.Max(0, s.Total - s.FailedTurns - s.MissingReplays);
            string turnPillText = validTurns > 0
                ? ReviewI18n.T(
                    $"回合分歧 {s.Diffs}/{validTurns}（一致 {(double)Math.Max(0, validTurns - s.Diffs) / validTurns:P0}）",
                    $"Turn Diff {s.Diffs}/{validTurns} ({(double)Math.Max(0, validTurns - s.Diffs) / validTurns:P0} Agree)")
                : ReviewI18n.T($"回合分歧 {s.Diffs}/{s.Total}", $"Turn Diff {s.Diffs}/{s.Total}");
            turnDiffBadgeHost.AddChild(ReviewTheme.MakePill(
                turnPillText,
                s.Diffs > 0 ? ReviewTheme.ModelPurple : ReviewTheme.AgreeGreen, 12));

            var tMap = TurnDiffView.ReadTurnMap(journal, id, character);
            var seenTurns = new HashSet<(int, int, int)>();
            var tIdxList = new List<int>();
            for (int i = 0; i < steps.Length; i++)
            {
                var flEl = Get(steps[i], "floor");
                var cbEl = Get(steps[i], "combat");
                var tnEl = Get(steps[i], "turn");
                if (flEl.ValueKind != JsonValueKind.Number || !flEl.TryGetInt32(out int fl) ||
                    cbEl.ValueKind != JsonValueKind.Number || !cbEl.TryGetInt32(out int cb) ||
                    tnEl.ValueKind != JsonValueKind.Number || !tnEl.TryGetInt32(out int tn)) continue;
                var key = (fl, cb, tn);
                if (!seenTurns.Add(key)) continue;
                if (tMap.TryGetValue(key, out var tr) &&
                    Get(tr, "status").ToString() is "" or "ok" &&
                    Get(tr, "isDiff").ValueKind == JsonValueKind.True)
                    tIdxList.Add(i);
            }
            turnDiffIndexes = tIdxList.ToArray();
            string label3 = ReviewI18n.T($"回合分歧 ({turnDiffIndexes.Length})", $"Turn Diff ({turnDiffIndexes.Length})");
            int existingIdx3 = diffFilter.GetItemIndex(3);
            if (existingIdx3 >= 0) diffFilter.SetItemText(existingIdx3, label3);
            else diffFilter.AddItem(label3, 3);
            if (diffScope == 3) diffFilter.Select(diffFilter.GetItemIndex(3));
            RefreshDiffButtons();
        }

        static (string PillText, Color PillColor, string TagText) ClassifyTurnDiff(bool hasStepDiff, bool hasRes, JsonElement res)
        {
            if (!hasStepDiff)
                return (ReviewI18n.T("全程与模型一致", "Fully Agreed"), ReviewTheme.AgreeGreen, ReviewI18n.T(" [一致]", " [OK]"));
            if (!hasRes)
                return (ReviewI18n.T("待深度分析", "Pending Analysis"), ReviewTheme.Muted, ReviewI18n.T(" [待分析]", " [Pending]"));
            string st = Get(res, "status").ToString();
            if (st is "" or "ok")
            {
                bool isDiff = Get(res, "isDiff").ValueKind == JsonValueKind.True;
                return isDiff
                    ? (ReviewI18n.T("存在回合分歧", "Turn Diff"), ReviewTheme.DisagreeRed, ReviewI18n.T(" [回合分歧]", " [Turn Diff]"))
                    : (ReviewI18n.T("★ 全状态等价", "★ State Equivalent"), ReviewTheme.AgreeGreen, ReviewI18n.T(" [全状态等价]", " [Equiv]"));
            }
            return st switch
            {
                "baseline_failed" => (ReviewI18n.T("基线录像异常", "Baseline Skipped"), ReviewTheme.EnergyOrange, ReviewI18n.T(" [基线异常]", " [Err]")),
                "missing_replay" => (ReviewI18n.T("缺少战斗录像", "Missing Replay"), ReviewTheme.Muted, ReviewI18n.T(" [缺录像]", " [No Replay]")),
                "aborted" => (ReviewI18n.T("重放中途终止", "Replay Aborted"), ReviewTheme.EnergyOrange, ReviewI18n.T(" [中止]", " [Aborted]")),
                _ => (ReviewI18n.T("分析失败", "Analysis Failed"), ReviewTheme.EnergyOrange, ReviewI18n.T(" [失败]", " [Failed]")),
            };
        }

        void RenderByTurn(int turnListIdx)
        {
            if ((uint)turnListIdx >= currentFloorTurns.Count) return;
            byTurnMode = true;
            currentTurnIdx = turnListIdx;
            var info = currentFloorTurns[turnListIdx];
            int visIdx = Array.FindIndex(rawIdxOf, r => r == info.FirstRawIdx);
            if (visIdx >= 0) current = visIdx;
            picker.Select(turnListIdx);
            previous.Disabled = turnListIdx == 0;
            next.Disabled = turnListIdx + 1 == currentFloorTurns.Count;
            RefreshDiffButtons();

            // Left column: show opening public state of this turn (without single-step hand highlight)
            RenderStepDetail(rawSteps, info.FirstRawIdx, leftCol, rightCol, highlightHandChoices: false);
            // Replace right column with Turn-level comparison & priority controls
            ClearChildren(rightCol);

            var turnMap = TurnDiffView.ReadTurnMap(journal, id, character);
            bool hasResult = turnMap.TryGetValue((info.Floor, info.Combat, info.Turn), out var turnRes);
            string resStatus = hasResult ? Get(turnRes, "status").ToString() : "";

            var rightHead = new HBoxContainer();
            rightHead.AddThemeConstantOverride("separation", 8);
            rightCol.AddChild(rightHead);
            rightHead.AddChild(ReviewTheme.MakeLabel(
                ReviewI18n.T($"按回合复盘 · 第 {info.Turn} 回合", $"By-Turn Review · Turn {info.Turn}"),
                16, ReviewTheme.Gold));

            var (pillText, pillColor, _) = ClassifyTurnDiff(info.HasStepDiff, hasResult, turnRes);
            rightHead.AddChild(ReviewTheme.MakePill(pillText, pillColor, 12, pillColor == ReviewTheme.Muted ? ReviewTheme.CardInnerBg : null));

            // Player actions in this turn
            var playerTurnSteps = rawSteps.Where(st =>
                Get(st, "floor").ToString() == info.Floor.ToString() &&
                Get(st, "combat").ToString() == info.Combat.ToString() &&
                Get(st, "turn").ToString() == info.Turn.ToString() &&
                Get(st, "kind").ToString() is "Combat" or "CardSelect").ToArray();

            var combatStepsForTurn = rawSteps.Where(st =>
                Get(st, "segment").ToString() == Get(rawSteps[info.FirstRawIdx], "segment").ToString() &&
                Get(st, "floor").ToString() == info.Floor.ToString() &&
                Get(st, "combat").ToString() == info.Combat.ToString());
            var turnDupModels = DuplicateEnemyModelsFromSteps(combatStepsForTurn);

            var pCard = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, new Color(ReviewTheme.PlayerBlue.R, ReviewTheme.PlayerBlue.G, ReviewTheme.PlayerBlue.B, 0.5f), 12, 10);
            var pBox = new VBoxContainer();
            pBox.AddThemeConstantOverride("separation", 6);
            pCard.AddChild(pBox);
            pBox.AddChild(ReviewTheme.MakeLabel(ReviewI18n.T("玩家本回合操作", "Player Turn Actions"), 14, ReviewTheme.PlayerBlue));
            var pFlow = new HFlowContainer();
            pFlow.AddThemeConstantOverride("h_separation", 6);
            pFlow.AddThemeConstantOverride("v_separation", 4);
            foreach (var st in playerTurnSteps)
            {
                var aRows = Items(Get(st, "actual", "rows"));
                if (aRows.Length == 0) continue;
                string txt = string.Join("、", aRows.Select(r => ActionText(st, r, turnDupModels)));
                pFlow.AddChild(ReviewTheme.MakePill(txt, ReviewTheme.Cream, 12, ReviewTheme.PanelBg));
            }
            pBox.AddChild(pFlow);
            rightCol.AddChild(pCard);

            if (!info.HasStepDiff)
            {
                rightCol.AddChild(ReviewTheme.MakeLabel(
                    ReviewI18n.T("本回合每一步操作均与模型首选一致，无需额外推演。", "Every step in this turn matched the model's top choice."),
                    13, ReviewTheme.AgreeGreen, wrap: true));
                return;
            }

            if (hasResult)
            {
                var mCard = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, new Color(ReviewTheme.ModelPurple.R, ReviewTheme.ModelPurple.G, ReviewTheme.ModelPurple.B, 0.5f), 12, 10);
                var mBox = new VBoxContainer();
                mBox.AddThemeConstantOverride("separation", 6);
                mCard.AddChild(mBox);
                mBox.AddChild(ReviewTheme.MakeLabel(ReviewI18n.T("模型单回合接管操作", "Model Single-Turn Takeover"), 14, ReviewTheme.ModelPurple));
                var mFlow = new HFlowContainer();
                mFlow.AddThemeConstantOverride("h_separation", 6);
                mFlow.AddThemeConstantOverride("v_separation", 4);
                foreach (var a in Items(Get(turnRes, "modelActions")))
                    mFlow.AddChild(ReviewTheme.MakePill(TurnDiffView.FormatModelActionShort(a, turnDupModels), ReviewTheme.Cream, 12, ReviewTheme.PanelBg));
                mBox.AddChild(mFlow);

                var pHp = Get(turnRes, "playerHpAfter");
                var mHp = Get(turnRes, "modelHpAfter");
                if (pHp.ValueKind == JsonValueKind.Number && mHp.ValueKind == JsonValueKind.Number)
                    mBox.AddChild(ReviewTheme.MakeLabel(
                        ReviewI18n.T($"敌方回合后血量：玩家 {pHp} HP vs 模型 {mHp} HP", $"HP After Enemy Turn: Player {pHp} vs Model {mHp}"),
                        12, ReviewTheme.Muted));

                var reasons = Items(Get(turnRes, "reasons"));
                bool statusOk = resStatus is "" or "ok";
                if (reasons.Length > 0)
                {
                    var rFlow = new HFlowContainer();
                    rFlow.AddThemeConstantOverride("h_separation", 6);
                    rFlow.AddThemeConstantOverride("v_separation", 4);
                    Color reasonColor = statusOk ? ReviewTheme.DisagreeRed : ReviewTheme.EnergyOrange;
                    foreach (var r in reasons)
                        rFlow.AddChild(ReviewTheme.MakePill(TurnDiffView.TranslateReason(r.ToString()), reasonColor, 11));
                    mBox.AddChild(rFlow);
                }
                else if (statusOk)
                {
                    mBox.AddChild(ReviewTheme.MakeLabel(
                        ReviewI18n.T("回合末血量、格挡、Buff、遗物计数、药水、敌人及有序抽牌堆与玩家实战完全一致。", "Full post-turn state (HP, powers, relics, potions, ordered draw pile) is identical to actual play."),
                        12, ReviewTheme.AgreeGreen, wrap: true));
                }
                rightCol.AddChild(mCard);
            }
            else if (!string.IsNullOrEmpty(cachedReportPath) && File.Exists(cachedReportPath))
            {
                var pendingCard = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, ReviewTheme.GoldBorder, 12, 12);
                var pendingBox = new VBoxContainer();
                pendingBox.AddThemeConstantOverride("separation", 8);
                pendingCard.AddChild(pendingBox);
                pendingBox.AddChild(ReviewTheme.MakeLabel(
                    ReviewI18n.T("本回合存在步骤级分歧，尚未完成全状态深度推演。你可以将其置顶到后台分析队列最前：",
                                 "This turn has step-level diffs and hasn't been deep-checked yet. Prioritize it in the background queue:"),
                    13, ReviewTheme.Muted, wrap: true));
                var btnRow = new HBoxContainer();
                btnRow.AddThemeConstantOverride("separation", 8);
                var priTurnBtn = ReviewTheme.MakeAccentButton(ReviewI18n.T("★ 优先分析本回合（置顶）", "★ Prioritize This Turn"), ReviewTheme.ModelPurple);
                priTurnBtn.Pressed += () =>
                {
                    TurnDiffView.PrioritizeTurn(journal, cachedReportPath!, id, character, info.Floor, info.Combat, info.Turn, () => refreshTurnBtnCallback?.Invoke());
                    priTurnBtn.Text = ReviewI18n.T("已置顶排队中...", "Queued First...");
                    priTurnBtn.Disabled = true;
                };
                var priCombatBtn = ReviewTheme.MakeAccentButton(ReviewI18n.T("优先分析本场战斗（置顶）", "Prioritize Whole Combat"), ReviewTheme.Aqua);
                priCombatBtn.Pressed += () =>
                {
                    TurnDiffView.PrioritizeCombat(journal, cachedReportPath!, id, character, info.Floor, info.Combat, () => refreshTurnBtnCallback?.Invoke());
                    priCombatBtn.Text = ReviewI18n.T("本场已置顶排队中...", "Combat Queued...");
                    priCombatBtn.Disabled = true;
                };
                btnRow.AddChild(priTurnBtn);
                btnRow.AddChild(priCombatBtn);
                pendingBox.AddChild(btnRow);
                rightCol.AddChild(pendingCard);
            }
        }

        void EnterByTurnPhase(string floorStr)
        {
            byTurnMode = true;
            currentFloorTurns.Clear();
            var seenTurns = new HashSet<(int, int, int)>();
            for (int r = 0; r < rawSteps.Length; r++)
            {
                var st = rawSteps[r];
                if (Get(st, "floor").ToString() != floorStr || Get(st, "kind").ToString() is not ("Combat" or "CardSelect")) continue;
                var tnEl = Get(st, "turn");
                var cbEl = Get(st, "combat");
                if (tnEl.ValueKind != JsonValueKind.Number || !tnEl.TryGetInt32(out int tn) || tn <= 0) continue;
                if (cbEl.ValueKind != JsonValueKind.Number || !cbEl.TryGetInt32(out int cb) || cb <= 0) continue;
                int fl = Get(st, "floor").ValueKind == JsonValueKind.Number && Get(st, "floor").TryGetInt32(out int fv) ? fv : 0;
                if (!seenTurns.Add((fl, cb, tn))) continue;
                bool hasDiff = false;
                for (int k = r; k < rawSteps.Length; k++)
                {
                    var sk = rawSteps[k];
                    if (Get(sk, "floor").ToString() != floorStr || Get(sk, "combat").ToString() != cb.ToString() || Get(sk, "turn").ToString() != tn.ToString())
                        break;
                    if (Get(sk, "kind").ToString() is not ("Combat" or "CardSelect"))
                        continue;
                    if (IsDisagreement(rawSteps, k)) { hasDiff = true; break; }
                }
                currentFloorTurns.Add((fl, cb, tn, r, hasDiff));
            }
            if (currentFloorTurns.Count == 0) return;

            var turnMap = TurnDiffView.ReadTurnMap(journal, id, character);
            picker.Clear();
            for (int idx = 0; idx < currentFloorTurns.Count; idx++)
            {
                var t = currentFloorTurns[idx];
                bool hasTr = turnMap.TryGetValue((t.Floor, t.Combat, t.Turn), out var tr);
                var (_, _, tag) = ClassifyTurnDiff(t.HasStepDiff, hasTr, tr);
                picker.AddItem(ReviewI18n.T($"第 {t.Turn} 回合{tag}", $"Turn {t.Turn}{tag}"), idx);
            }
            shopOverviewMode = false;
            shopOverviewHost.Visible = false;
            split.Visible = true;
            picker.Visible = true;
            shopButton.Visible = false;
            mapButton.Visible = false;
            replayButton.Visible = true;
            RenderByTurn(Math.Clamp(currentTurnIdx < 0 ? 0 : currentTurnIdx, 0, currentFloorTurns.Count - 1));
        }

        void EnterShopOverviewPhase(int stepIdx)
        {
            if (stepIdx < 0 || stepIdx >= steps.Length) return;
            byTurnMode = false;
            currentTurnIdx = -1;
            shopOverviewMode = true;
            current = stepIdx;
            var s = steps[stepIdx];
            string floor = Get(s, "floor").ToString();
            string seg = Get(s, "segment").ToString();

            focusFloor?.Invoke(int.TryParse(floor, out int n) ? n : -1);
            int ovItemIdx = phase.GetItemIndex(ShopOverviewPhaseId);
            if (ovItemIdx >= 0) phase.Select(ovItemIdx);

            split.Visible = false;
            shopOverviewHost.Visible = true;
            picker.Visible = false;
            shopButton.Visible = false;
            mapButton.Visible = false;
            replayButton.Visible = false;
            previous.Disabled = stepIdx == 0;
            next.Disabled = stepIdx + 1 == steps.Length;
            RefreshDiffButtons();

            ClearChildren(shopOverviewHost);
            var shopSteps = rawSteps.Where((rs, idx) =>
                rawPhases[idx] == shopPhaseLabel &&
                Get(rs, "floor").ToString() == floor &&
                Get(rs, "segment").ToString() == seg).ToArray();
            ShopReviewView.RenderEmbedded(shopOverviewHost, journal, id, character, shopSteps, rawSteps);
        }

        onTurnAnalysisUpdated = () =>
        {
            if (overlay == null || !GodotObject.IsInstanceValid(overlay)) return;
            RefreshTurnDiffBadgeAndFilter();
            if (byTurnMode && current >= 0)
                EnterByTurnPhase(Get(steps[current], "floor").ToString());
        };

        void Select(int i, bool allowShopOverview = true)
        {
            if (i < 0 || i >= steps.Length) return;
            bool wasByTurn = byTurnMode;
            bool wasShopOverview = shopOverviewMode;
            byTurnMode = false;
            shopOverviewMode = false;
            currentTurnIdx = -1;
            var s = steps[i];
            var floor = Get(s, "floor").ToString();

            if (current < 0 || Get(steps[current], "floor").ToString() != floor)
            {
                floors.Select(floorKeys.IndexOf(floor));
                phase.Clear();
                var seen = new HashSet<string>();
                string combatPhaseName = ReviewI18n.T("战斗过程", "Combat");
                for (int j = 0; j < steps.Length; j++)
                    if (Get(steps[j], "floor").ToString() == floor && seen.Add(phases[j]))
                    {
                        if (phases[j] == shopPhaseLabel)
                        {
                            phase.AddItem(ReviewI18n.T("商店（总览）", "Shop (Overview)"), ShopOverviewPhaseId);
                            phase.AddItem(ReviewI18n.T("商店（逐操作）", "Shop (Steps)"), j);
                        }
                        else
                        {
                            phase.AddItem(phases[j], j);
                            if (phases[j] == combatPhaseName)
                                phase.AddItem(ReviewI18n.T("战斗（按回合）", "Combat (By Turn)"), ByTurnPhaseId);
                        }
                    }
            }

            if (allowShopOverview && phases[i] == shopPhaseLabel)
            {
                EnterShopOverviewPhase(i);
                return;
            }

            shopOverviewHost.Visible = false;
            split.Visible = true;
            picker.Visible = true;

            if (wasByTurn || wasShopOverview || current < 0 || Get(steps[current], "floor").ToString() != floor || phases[current] != phases[i])
            {
                string targetPhaseText = phases[i] == shopPhaseLabel ? ReviewI18n.T("商店（逐操作）", "Shop (Steps)") : phases[i];
                int pIdx = Array.FindIndex(Enumerable.Range(0, phase.ItemCount).Select(k => phase.GetItemText(k)).ToArray(), x => x == targetPhaseText);
                if (pIdx >= 0) phase.Select(pIdx);
                picker.Clear();
                for (int j = 0; j < steps.Length; j++)
                {
                    var e = steps[j];
                    if (Get(e, "floor").ToString() != floor || phases[j] != phases[i]) continue;
                    var turn = Get(e, "turn").ToString();
                    var battle = Get(e, "combat").ToString();
                    string location = phases[j] == ReviewI18n.T("战斗过程", "Combat") && turn.Length > 0 ? $" · 回合 {turn}" : "";
                    string mark = !IsDisagreement(rawSteps, rawIdxOf[j]) ? ""
                        : IsCombatStep(e, phases[j]) ? ReviewI18n.T(" [局内分歧]", " [Combat Diff]")
                        : ReviewI18n.T(" [局外分歧]", " [Macro Diff]");
                    picker.AddItem($"#{j + 1} {Kind(e)}{location}{mark}", j);
                }
            }

            current = i;
            activeRawIndex = rawIdxOf[i];
            focusFloor?.Invoke(int.TryParse(floor, out int n) ? n : -1);
            picker.Select(picker.GetItemIndex(i));
            previous.Disabled = i == 0;
            next.Disabled = i + 1 == steps.Length;
            RefreshDiffButtons();

            shopButton.Visible = false;
            bool isCombatPhase = phases[i] == ReviewI18n.T("战斗过程", "Combat");
            replayButton.Visible = isCombatPhase;
            if (isCombatPhase)
            {
                int fl = int.TryParse(floor, out int fVal) ? fVal : 0;
                int cb = Get(s, "combat").ValueKind == JsonValueKind.Number ? Get(s, "combat").GetInt32() : 0;
                bool hasMcr = Recorder.FindArchivedReplay(journal, id, fl, cb) != null;
                replayButton.Disabled = !hasMcr;
                replayButton.Text = hasMcr
                    ? ReviewI18n.T("模型接管推演", "Model Takeover")
                    : ReviewI18n.T("无本场录像", "No Replay");
            }
            mapButton.Visible = Get(s, "kind").ToString() == "Map";
            var nodes = Get(s, "mapSnapshot", "nodes");
            mapButton.Disabled = nodes.ValueKind != JsonValueKind.Array || nodes.GetArrayLength() == 0;
            mapButton.Text = mapButton.Disabled ? "无地图快照" : "查看当时地图";

            RenderStepDetail(rawSteps, rawIdxOf[i], leftCol, rightCol);
        }

        diffFilter.ItemSelected += idx =>
        {
            diffScope = diffFilter.GetItemId((int)idx);
            RefreshDiffButtons();
        };

        shopButton.Pressed += () =>
        {
            if (current < 0) return;
            var shopSteps = rawSteps.Where((s, idx) =>
                rawPhases[idx] == ReviewI18n.T("商店", "Shop") &&
                Get(s, "floor").ToString() == Get(steps[current], "floor").ToString() &&
                Get(s, "segment").ToString() == Get(steps[current], "segment").ToString()).ToArray();
            ShopReviewView.Open(screen, theme!, journal, id, character, shopSteps, rawSteps);
        };

        replayButton.Pressed += () =>
        {
            if (current < 0) return;
            var cur = byTurnMode && (uint)currentTurnIdx < currentFloorTurns.Count
                ? rawSteps[currentFloorTurns[currentTurnIdx].FirstRawIdx]
                : steps[current];
            int fl = Get(cur, "floor").ValueKind == JsonValueKind.Number ? Get(cur, "floor").GetInt32() : 0;
            int cb = Get(cur, "combat").ValueKind == JsonValueKind.Number ? Get(cur, "combat").GetInt32() : 0;
            int focusTurn = byTurnMode && (uint)currentTurnIdx < currentFloorTurns.Count
                ? currentFloorTurns[currentTurnIdx].Turn
                : (Get(cur, "turn").ValueKind == JsonValueKind.Number ? Get(cur, "turn").GetInt32() : 1);
            string? mcr = Recorder.FindArchivedReplay(journal, id, fl, cb);
            if (mcr == null) return;
            string segStr = Get(cur, "segment").ToString();
            string flStr = Get(cur, "floor").ToString();
            string cbStr = Get(cur, "combat").ToString();
            int firstCombatIdx = -1, lastCombatIdx = -1;
            var combatStepList = new List<JsonElement>();
            for (int ri = 0; ri < rawSteps.Length; ri++)
            {
                var st = rawSteps[ri];
                if (Get(st, "segment").ToString() == segStr &&
                    Get(st, "floor").ToString() == flStr &&
                    Get(st, "combat").ToString() == cbStr &&
                    Get(st, "kind").ToString() is "Combat" or "CardSelect")
                {
                    if (firstCombatIdx < 0) firstCombatIdx = ri;
                    lastCombatIdx = ri;
                    combatStepList.Add(st);
                }
            }
            var combatSteps = combatStepList.ToArray();
            (string[] Added, string[] Removed)? playerDeckDiff = null;
            int? playerPostCombatHp = null;
            if (firstCombatIdx >= 0 && lastCombatIdx >= 0)
            {
                JsonElement? preDeckStep = null;
                for (int ri = firstCombatIdx - 1; ri >= 0; ri--)
                {
                    if (Get(rawSteps[ri], "segment").ToString() != segStr) break;
                    if (Items(Get(rawSteps[ri], "publicView", "deck")).Length > 0) { preDeckStep = rawSteps[ri]; break; }
                }
                JsonElement? postDeckStep = null;
                for (int ri = lastCombatIdx + 1; ri < rawSteps.Length; ri++)
                {
                    if (Get(rawSteps[ri], "segment").ToString() != segStr) break;
                    int rFl = Get(rawSteps[ri], "floor").ValueKind == JsonValueKind.Number ? Get(rawSteps[ri], "floor").GetInt32() : -1;
                    if (rFl != fl) break;
                    if (Items(Get(rawSteps[ri], "publicView", "deck")).Length > 0) { postDeckStep = rawSteps[ri]; break; }
                }
                if (postDeckStep is { } postSt && Get(postSt, "publicView", "hp") is { ValueKind: JsonValueKind.Number } php && php.TryGetInt32(out int phpVal))
                    playerPostCombatHp = phpVal;
                if (preDeckStep is { } preSt && postDeckStep is { } pst)
                {
                    static Dictionary<(string Card, int Level), int> CountViewDeck(JsonElement deckEl)
                    {
                        var map = new Dictionary<(string Card, int Level), int>();
                        foreach (var item in Items(deckEl))
                        {
                            string cid = Get(item, "card").ToString();
                            int lvl = Get(item, "level").ValueKind == JsonValueKind.Number ? Get(item, "level").GetInt32() : 0;
                            int cnt = Get(item, "count").ValueKind == JsonValueKind.Number ? Get(item, "count").GetInt32() : 1;
                            if (string.IsNullOrEmpty(cid) || cnt <= 0) continue;
                            var k = (cid, lvl);
                            map[k] = map.TryGetValue(k, out int curCnt) ? curCnt + cnt : cnt;
                        }
                        return map;
                    }
                    static string FormatDeckName(string cid, int lvl)
                    {
                        string title = Loc("cards", cid + ".title", cid);
                        return lvl > 0 ? $"{title}+{lvl}" : title;
                    }
                    var beforeMap = CountViewDeck(Get(preSt, "publicView", "deck"));
                    var afterMap = CountViewDeck(Get(pst, "publicView", "deck"));
                    var added = new List<string>();
                    var removed = new List<string>();
                    foreach (var kv in afterMap)
                    {
                        int prev = beforeMap.TryGetValue(kv.Key, out int n) ? n : 0;
                        for (int i = 0; i < kv.Value - prev; i++) added.Add(FormatDeckName(kv.Key.Card, kv.Key.Level));
                    }
                    foreach (var kv in beforeMap)
                    {
                        int next = afterMap.TryGetValue(kv.Key, out int n) ? n : 0;
                        for (int i = 0; i < kv.Value - next; i++) removed.Add(FormatDeckName(kv.Key.Card, kv.Key.Level));
                    }
                    if (added.Count > 0 || removed.Count > 0)
                        playerDeckDiff = (added.ToArray(), removed.ToArray());
                }
            }
            CombatReplayView.Open(screen, theme!, journal, id, character, fl, cb, mcr, combatSteps, focusTurn, initialFromTurn: focusTurn,
                playerDeckDiff: playerDeckDiff, playerPostCombatHp: playerPostCombatHp);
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

        focusFloor = FloorTrend.Add(trendHolder, FloorTrend.Read(rawSteps, finalFloor), outcome, rawIdx =>
        {
            if ((uint)rawIdx >= rawSteps.Length) return;
            string targetFloor = Get(rawSteps[rawIdx], "floor").ToString();
            int visibleIdx = Array.FindIndex(steps, s => Get(s, "floor").ToString() == targetFloor);
            if (visibleIdx >= 0) Select(visibleIdx);
        });
        floors.ItemSelected += f => Select(Array.FindIndex(steps, s => Get(s, "floor").ToString() == floorKeys[(int)f]));
        phase.ItemSelected += idx =>
        {
            int itemId = phase.GetItemId((int)idx);
            if (itemId == ByTurnPhaseId && current >= 0)
            {
                currentTurnIdx = 0;
                EnterByTurnPhase(Get(steps[current], "floor").ToString());
            }
            else if (itemId == ShopOverviewPhaseId && current >= 0)
            {
                EnterShopOverviewPhase(current);
            }
            else
            {
                Select(itemId, allowShopOverview: false);
            }
        };
        picker.ItemSelected += idx =>
        {
            int itemId = picker.GetItemId((int)idx);
            if (byTurnMode) RenderByTurn(itemId);
            else Select(itemId, allowShopOverview: false);
        };
        previous.Pressed += () =>
        {
            if (byTurnMode) RenderByTurn(currentTurnIdx - 1);
            else if (shopOverviewMode)
            {
                string fl = Get(steps[current], "floor").ToString();
                int prevIdx = current - 1;
                while (prevIdx >= 0 && Get(steps[prevIdx], "floor").ToString() == fl && phases[prevIdx] == shopPhaseLabel)
                    prevIdx--;
                if (prevIdx >= 0) Select(prevIdx);
            }
            else Select(current - 1, allowShopOverview: false);
        };
        next.Pressed += () =>
        {
            if (byTurnMode) RenderByTurn(currentTurnIdx + 1);
            else if (shopOverviewMode)
            {
                string fl = Get(steps[current], "floor").ToString();
                int nextIdx = current + 1;
                while (nextIdx < steps.Length && Get(steps[nextIdx], "floor").ToString() == fl && phases[nextIdx] == shopPhaseLabel)
                    nextIdx++;
                if (nextIdx < steps.Length) Select(nextIdx);
            }
            else Select(current + 1, allowShopOverview: false);
        };
        void JumpToDiffTarget(int target)
        {
            if (target < 0) return;
            var flEl = Get(steps[target], "floor");
            var cbEl = Get(steps[target], "combat");
            var tnEl = Get(steps[target], "turn");
            if (diffScope == 3 && jumpToTurnHandler != null &&
                flEl.ValueKind == JsonValueKind.Number && flEl.TryGetInt32(out int fl) &&
                cbEl.ValueKind == JsonValueKind.Number && cbEl.TryGetInt32(out int cb) &&
                tnEl.ValueKind == JsonValueKind.Number && tnEl.TryGetInt32(out int tn))
            {
                jumpToTurnHandler(fl, cb, tn);
                return;
            }
            Select(target);
        }
        prevDiff.Pressed += () =>
        {
            var pool = CurrentDiffIndexes();
            int target = pool.LastOrDefault(d => d < current, -1);
            JumpToDiffTarget(target);
        };
        nextDiff.Pressed += () =>
        {
            var pool = CurrentDiffIndexes();
            int target = pool.FirstOrDefault(d => d > current, -1);
            JumpToDiffTarget(target);
        };

        jumpToTurnHandler = (fl, cb, tn) =>
        {
            int targetIdx = Array.FindIndex(steps, st =>
                Get(st, "floor").ToString() == fl.ToString() &&
                Get(st, "combat").ToString() == cb.ToString() &&
                Get(st, "turn").ToString() == tn.ToString());
            if (targetIdx < 0)
                targetIdx = Array.FindIndex(steps, st => Get(st, "floor").ToString() == fl.ToString());
            if (targetIdx < 0) return;
            Select(targetIdx);
            int byTurnItemIdx = phase.GetItemIndex(ByTurnPhaseId);
            if (byTurnItemIdx >= 0)
            {
                phase.Select(byTurnItemIdx);
                EnterByTurnPhase(fl.ToString());
                int matchIdx = currentFloorTurns.FindIndex(t => t.Floor == fl && t.Combat == cb && t.Turn == tn);
                if (matchIdx >= 0) RenderByTurn(matchIdx);
            }
        };

        RefreshTurnDiffBadgeAndFilter();
        int initIdx = restoreRawIndex >= 0 ? Array.IndexOf(rawIdxOf, restoreRawIndex) : 0;
        Select(initIdx >= 0 ? initIdx : 0, allowShopOverview: restoreRawIndex < 0);
    }

    private void RenderStepDetail(JsonElement[] allSteps, int stepIndex, VBoxContainer leftCol, VBoxContainer rightCol, bool highlightHandChoices = true)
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

        // Player buffs / debuffs (rendered compactly only when non-empty)
        AddPowerBadges(leftCol, Items(Get(view, "powers")));

        // Compact inspect bar: relics (with active/counter badges), potions, and deck/combat piles
        var relics = Items(Get(view, "relics"));
        var potions = Items(Get(view, "potions"));
        var drawPile = Items(Get(view, "drawPile"));
        var discardPile = Items(Get(view, "discardPile"));
        var exhaustPile = Items(Get(view, "exhaustPile"));
        var deck = Items(Get(view, "deck"));

        if (relics.Length > 0 || potions.Length > 0 || drawPile.Length > 0 || discardPile.Length > 0 || exhaustPile.Length > 0 || deck.Length > 0)
        {
            var inspectFlow = new HFlowContainer();
            inspectFlow.AddThemeConstantOverride("h_separation", 6);
            inspectFlow.AddThemeConstantOverride("v_separation", 6);
            leftCol.AddChild(inspectFlow);

            if (relics.Length > 0)
            {
                var relicBtn = new Button { Text = ReviewI18n.T($"遗物 ({relics.Length})", $"Relics ({relics.Length})") };
                relicBtn.AddThemeFontSizeOverride("font_size", 12);
                relicBtn.Pressed += () => OpenRelicsOverlay(relics);
                inspectFlow.AddChild(relicBtn);
            }

            static int PileCount(JsonElement[] items) => items.Sum(x => Get(x, "count").ValueKind == JsonValueKind.Number ? Get(x, "count").GetInt32() : 1);

            if (drawPile.Length > 0)
            {
                int n = PileCount(drawPile);
                var btn = new Button { Text = ReviewI18n.T($"抽牌堆 ({n})", $"Draw ({n})") };
                btn.AddThemeFontSizeOverride("font_size", 12);
                btn.Pressed += () => OpenPileOverlay(ReviewI18n.T($"抽牌堆（{n} 张）", $"Draw Pile ({n})"), drawPile);
                inspectFlow.AddChild(btn);
            }
            if (discardPile.Length > 0)
            {
                int n = PileCount(discardPile);
                var btn = new Button { Text = ReviewI18n.T($"弃牌堆 ({n})", $"Discard ({n})") };
                btn.AddThemeFontSizeOverride("font_size", 12);
                btn.Pressed += () => OpenPileOverlay(ReviewI18n.T($"弃牌堆（{n} 张）", $"Discard Pile ({n})"), discardPile);
                inspectFlow.AddChild(btn);
            }
            if (exhaustPile.Length > 0)
            {
                int n = PileCount(exhaustPile);
                var btn = new Button { Text = ReviewI18n.T($"消耗堆 ({n})", $"Exhaust ({n})") };
                btn.AddThemeFontSizeOverride("font_size", 12);
                btn.Pressed += () => OpenPileOverlay(ReviewI18n.T($"消耗堆（{n} 张）", $"Exhaust Pile ({n})"), exhaustPile);
                inspectFlow.AddChild(btn);
            }
            if (deck.Length > 0)
            {
                int n = PileCount(deck);
                var btn = new Button { Text = ReviewI18n.T($"牌组 ({n})", $"Deck ({n})") };
                btn.AddThemeFontSizeOverride("font_size", 12);
                btn.Pressed += () => OpenPileOverlay(ReviewI18n.T($"当前牌组（{n} 张）", $"Deck ({n})"), deck);
                inspectFlow.AddChild(btn);
            }

            foreach (var p in potions)
            {
                string pid = p.ToString();
                if (pid.Length > 0)
                    inspectFlow.AddChild(ReviewTheme.MakePill(Loc("potions", pid + ".title", pid), ReviewTheme.Aqua, 12));
            }

            // Surface up to 4 active / counter-bearing relics directly so key timers (e.g. Pen Nib, Incense Burner) are visible at a glance
            var notableRelics = relics.Where(r =>
                Get(r, "counter").ValueKind == JsonValueKind.Number ||
                Get(r, "armed").ValueKind == JsonValueKind.True ||
                Get(r, "status").ToString() == "Active").Take(4).ToArray();
            if (notableRelics.Length > 0)
            {
                var relFlow = new HFlowContainer();
                relFlow.AddThemeConstantOverride("h_separation", 6);
                relFlow.AddThemeConstantOverride("v_separation", 4);
                leftCol.AddChild(relFlow);
                foreach (var r in notableRelics)
                {
                    string rid = Get(r, "id").ToString();
                    string title = RelicTitle(rid);
                    bool armed = Get(r, "armed").ValueKind == JsonValueKind.True || Get(r, "status").ToString() == "Active";
                    string suffix = Get(r, "counter").ValueKind == JsonValueKind.Number ? $" {Get(r, "counter")}" : "";
                    if (armed) suffix += " ★";
                    relFlow.AddChild(ReviewTheme.MakePill(title + suffix, armed ? ReviewTheme.Gold : ReviewTheme.Muted, 11, ReviewTheme.CardInnerBg));
                }
            }
        }

        // Reward items snapshot (when viewing Reward screen)
        var rewardItems = Items(Get(view, "rewards"));
        if (rewardItems.Length > 0)
        {
            var rewCard = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, ReviewTheme.CardBorder, padH: 10, padV: 8);
            leftCol.AddChild(rewCard);
            var rewBox = new VBoxContainer();
            rewBox.AddThemeConstantOverride("separation", 5);
            rewCard.AddChild(rewBox);
            rewBox.AddChild(ReviewTheme.MakeLabel(ReviewI18n.T("当前待领奖励", "Available Rewards"), 13, ReviewTheme.Gold));
            var rewFlow = new HFlowContainer();
            rewFlow.AddThemeConstantOverride("h_separation", 6);
            rewFlow.AddThemeConstantOverride("v_separation", 5);
            rewBox.AddChild(rewFlow);
            foreach (var ri in rewardItems)
            {
                bool blocked = Get(ri, "blocked").ValueKind == JsonValueKind.True;
                string label = RewardItemDetail(ri) + (blocked ? ReviewI18n.T("（药水栏已满）", " (Belt Full)") : "");
                Color col = Get(ri, "type").ToString() switch
                {
                    "Gold" => ReviewTheme.Gold,
                    "Relic" => ReviewTheme.ModelPurple,
                    "Potion" => blocked ? ReviewTheme.Muted : ReviewTheme.Aqua,
                    _ => ReviewTheme.Cream
                };
                rewFlow.AddChild(ReviewTheme.MakePill(label, col, 12));
            }
        }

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
                var aCol = new VBoxContainer();
                aCol.AddThemeConstantOverride("separation", 4);
                aCard.AddChild(aCol);
                var aRow = new HBoxContainer();
                aRow.AddThemeConstantOverride("separation", 8);
                aCol.AddChild(aRow);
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
                AddPowerBadges(aCol, Items(Get(ally, "powers")));
                leftCol.AddChild(aCard);
            }
        }

        // Enemies
        var enemies = Items(Get(view, "enemies"));
        HashSet<string>? stepDupModels = null;
        if (enemies.Length > 0)
        {
            string sSeg = Get(s, "segment").ToString();
            string sFl = Get(s, "floor").ToString();
            string sCb = Get(s, "combat").ToString();
            stepDupModels = DuplicateEnemyModelsFromSteps(allSteps.Where(st =>
                Get(st, "segment").ToString() == sSeg &&
                Get(st, "floor").ToString() == sFl &&
                Get(st, "combat").ToString() == sCb));

            leftCol.AddChild(ReviewTheme.MakeLabel("场上敌人", 13, ReviewTheme.Muted));
            foreach (var enemy in enemies)
            {
                string model = Get(enemy, "model").ToString();
                string eLabel = FormatMonsterWithOptionalNum(model, Get(enemy, "target").ToString(), stepDupModels, enemies);
                var eCard = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, ReviewTheme.CardBorder, padH: 10, padV: 6);
                var eCol = new VBoxContainer();
                eCol.AddThemeConstantOverride("separation", 4);
                eCard.AddChild(eCol);
                var eRow = new HBoxContainer();
                eRow.AddThemeConstantOverride("separation", 8);
                eCol.AddChild(eRow);

                var eName = ReviewTheme.MakeLabel(eLabel, 14, ReviewTheme.Cream);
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
                AddPowerBadges(eCol, Items(Get(enemy, "powers")));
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
                bool isMine = highlightHandChoices && inst.Length > 0 && playedInsts.Contains(inst);
                bool isRec = highlightHandChoices && inst.Length > 0 && inst == recInst;
                Color accent = isMine && isRec ? ReviewTheme.AgreeGreen
                    : isMine ? ReviewTheme.PlayerBlue
                    : isRec ? ReviewTheme.ModelPurple
                    : ReviewTheme.Cream;
                Color? bg = isMine || isRec ? null : ReviewTheme.CardInnerBg;
                handFlow.AddChild(ReviewTheme.MakePill(HandCardLabel(hand[idx]), accent, 13, bg));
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
            rightHead.AddChild(ReviewTheme.MakePill(ReviewI18n.T("记录缺口", "Gap"), ReviewTheme.DisagreeRed, 12));
            string rawReason = Get(s, "data", "reason").ToString() + Get(s, "reason").ToString();
            string reason = rawReason == "busy"
                ? ReviewI18n.T("界面动画过渡期间触发操作（busy），通常不影响后续决策分析。", "Input occurred during UI transition animation (busy); subsequent decisions are unaffected.")
                : rawReason.Length > 0 ? rawReason : ReviewI18n.T("该处存在采集或存档断层。", "A capture or save discontinuity occurred here.");
            rightCol.AddChild(ReviewTheme.MakeLabel(reason, 14, ReviewTheme.Muted, wrap: true));
            return;
        }

        if (IsIdenticalCardChoice(s))
            rightHead.AddChild(ReviewTheme.MakePill(ReviewI18n.T("等价牌一致", "Equivalent Card"), ReviewTheme.AgreeGreen, 12));
        else if (IsRewardOrderEquivalent(allSteps, stepIndex))
            rightHead.AddChild(ReviewTheme.MakePill(ReviewI18n.T("奖励顺序等价", "Reward Order Equivalent"), ReviewTheme.AgreeGreen, 12));
        else if (IsShopOutcomeEquivalent(s))
            rightHead.AddChild(ReviewTheme.MakePill(ReviewI18n.T("商店终态一致", "Shop Outcome Equivalent"), ReviewTheme.AgreeGreen, 12));
        else if (IsAgreement(allSteps, stepIndex))
            rightHead.AddChild(ReviewTheme.MakePill(ReviewI18n.T("与模型一致", "Agreed"), ReviewTheme.AgreeGreen, 12));
        else if (IsDisagreement(allSteps, stepIndex))
        {
            rightHead.AddChild(ReviewTheme.MakePill(ReviewI18n.T("存在分歧", "Diff"), ReviewTheme.DisagreeRed, 12));
            int later = FindPlayedLaterInTurn(allSteps, stepIndex);
            if (later > 0)
                rightHead.AddChild(ReviewTheme.MakePill(ReviewI18n.T($"同回合第 #{later} 步已打出", $"Played at #{later}"), ReviewTheme.EnergyOrange, 12));
        }
        else if (Get(s, "status").ToString() == "unavailable")
            rightHead.AddChild(ReviewTheme.MakePill(ReviewI18n.T("分析不可用", "Unavailable"), ReviewTheme.EnergyOrange, 12));

        var chosen = actualRows.Select(row => ActionText(s, row, stepDupModels)).ToArray();
        string actualStatus = Get(actual, "status").ToString();
        string mineText = chosen.Length > 0
            ? string.Join("、", chosen)
            : actualStatus switch
            {
                "confirmed_selection" => ReviewI18n.T("空选", "None"),
                "room_declined" or "rejected_cancelled_or_faulted" => ReviewI18n.T("已取消", "Canceled"),
                _ => ReviewI18n.T("未确认", "Unconfirmed")
            };
        string recText = ActionText(s, best, stepDupModels);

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

        if (Get(s, "kind").ToString() == "Rest" && Get(s, "floor").TryGetInt32(out int restFl))
            RestReviewHelper.AppendRestSimulationCard(rightCol, journal, id, character, restFl);
        else if (Get(s, "kind").ToString() is "Reward" or "CardReward" && Get(s, "floor").TryGetInt32(out int rewFl))
            RewardReviewHelper.AppendRewardSimulationCard(rightCol, journal, id, character, Get(s, "segment").ToString(), rewFl, allSteps);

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
                    ActionText(s, rowEl, stepDupModels), prob, playerRowSet.Contains(rowIdx), rowIdx == bestRow));
            }

            // If player's choice was outside Top-5, show it too so the gap is visible
            foreach (int pr in playerRowSet.Where(r => !shownRows.Contains(r)))
            {
                var match = ranking.FirstOrDefault(x => Get(x, "row").TryGetInt32(out int ri) && ri == pr);
                if (match.ValueKind == JsonValueKind.Object)
                {
                    double prob = Get(match, "probability").ValueKind == JsonValueKind.Number ? Get(match, "probability").GetDouble() : 0;
                    rightCol.AddChild(ReviewTheme.MakeProbabilityRow(
                        ActionText(s, Get(match, "row"), stepDupModels), prob, isPlayer: true, isRecommended: pr == bestRow));
                }
            }
        }
    }

    private static void AddPowerBadges(VBoxContainer parent, JsonElement[] powers)
    {
        if (powers.Length == 0) return;
        var flow = new HFlowContainer();
        flow.AddThemeConstantOverride("h_separation", 5);
        flow.AddThemeConstantOverride("v_separation", 4);
        parent.AddChild(flow);
        foreach (var p in powers)
        {
            string pid = Get(p, "id").ToString();
            if (pid.Length == 0) continue;
            string name = PowerName(pid);
            int amt = Get(p, "amount").ValueKind == JsonValueKind.Number ? Get(p, "amount").GetInt32() : 0;
            string ptype = Get(p, "type").ToString();
            Color color = ptype == "Debuff" ? ReviewTheme.DisagreeRed
                : ptype == "Buff" ? ReviewTheme.AgreeGreen
                : ReviewTheme.Aqua;
            string text = amt != 0 ? $"{name} {amt}" : name;
            flow.AddChild(ReviewTheme.MakePill(text, color, 11, ReviewTheme.PanelBg));
        }
    }

    private void ShowNativeInspect(CanvasLayer popupLayer, Control inspectScreen, Action openAction)
    {
        if (overlay != null && GodotObject.IsInstanceValid(overlay)) overlay.Visible = false;
        if (GodotObject.IsInstanceValid(popupLayer)) popupLayer.Visible = false;

        Callable? restoreCallable = null;
        restoreCallable = Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(inspectScreen) && inspectScreen.Visible) return;
            if (GodotObject.IsInstanceValid(inspectScreen) && restoreCallable is { } cb &&
                inspectScreen.IsConnected(CanvasItem.SignalName.VisibilityChanged, cb))
                inspectScreen.Disconnect(CanvasItem.SignalName.VisibilityChanged, cb);
            if (overlay != null && GodotObject.IsInstanceValid(overlay)) overlay.Visible = true;
            if (GodotObject.IsInstanceValid(popupLayer)) popupLayer.Visible = true;
        });
        inspectScreen.Connect(CanvasItem.SignalName.VisibilityChanged, restoreCallable.Value);
        openAction();
    }

    private static CardModel? BuildCardModel(JsonElement c)
    {
        try
        {
            string cardId = Get(c, "card").ToString();
            var baseCard = ModelDb.AllCards.FirstOrDefault(x => x.Id.Entry == cardId);
            if (baseCard == null) return null;
            int level = Get(c, "level").ValueKind == JsonValueKind.Number ? Get(c, "level").GetInt32() : 0;
            string enchId = Get(c, "enchant").ToString();
            int enchAmt = Get(c, "enchantAmount").ValueKind == JsonValueKind.Number ? Get(c, "enchantAmount").GetInt32() : 0;
            SerializableEnchantment? ench = null;
            if (enchId.Length > 0)
            {
                var baseEnch = ModelDb.DebugEnchantments.FirstOrDefault(e => e.Id.Entry == enchId);
                if (baseEnch != null)
                    ench = new SerializableEnchantment { Id = baseEnch.Id, Amount = enchAmt };
            }
            return CardModel.FromSerializable(new SerializableCard
            {
                Id = baseCard.Id,
                CurrentUpgradeLevel = level,
                Enchantment = ench
            });
        }
        catch
        {
            return null;
        }
    }

    private static RelicModel? BuildRelicModel(string relicId)
    {
        try
        {
            var baseRelic = ModelDb.AllRelics.FirstOrDefault(x => x.Id.Entry == relicId);
            if (baseRelic == null) return null;
            return RelicModel.FromSerializable(new SerializableRelic { Id = baseRelic.Id });
        }
        catch
        {
            return null;
        }
    }

    private void OpenRelicsOverlay(JsonElement[] relics)
    {
        var (popupLayer, popupBody, _) = ReviewTheme.CreateOverlay(
            screen,
            ReviewI18n.T($"当前持有遗物（{relics.Length} 件）", $"Owned Relics ({relics.Length})"),
            ReviewI18n.T("点击任意遗物可打开原版详情页 · 徽章展示本步决策时的实时计数与状态", "Click any relic to open native inspect screen · badges show live counter/status"),
            new Vector2(820, 580),
            theme!,
            layerOrder: 108);

        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        popupBody.AddChild(scroll);
        var flow = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        flow.AddThemeConstantOverride("h_separation", 10);
        flow.AddThemeConstantOverride("v_separation", 10);
        scroll.AddChild(flow);

        var allRelicModels = new List<RelicModel>();
        var entries = new List<(JsonElement Json, RelicModel? Model)>(relics.Length);
        foreach (var r in relics)
        {
            var model = BuildRelicModel(Get(r, "id").ToString());
            if (model != null) allRelicModels.Add(model);
            entries.Add((r, model));
        }

        foreach (var (r, model) in entries)
        {
            string rid = Get(r, "id").ToString();
            string title = RelicTitle(rid);
            bool armed = Get(r, "armed").ValueKind == JsonValueKind.True || Get(r, "status").ToString() == "Active";
            bool usedUp = Get(r, "usedUp").ValueKind == JsonValueKind.True || Get(r, "status").ToString() == "Disabled";

            Color border = armed ? ReviewTheme.Gold : usedUp ? ReviewTheme.CardBorder : ReviewTheme.GoldBorder;
            var card = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, border, padH: 10, padV: 8);
            var row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 8);
            card.AddChild(row);

            if (model != null)
            {
                try
                {
                    if (NRelicBasicHolder.Create(model) is { } holder)
                    {
                        holder.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
                        holder.Connect(NClickableControl.SignalName.Released, Callable.From<NRelicBasicHolder>(h =>
                        {
                            var inspect = NGame.Instance?.GetInspectRelicScreen();
                            if (inspect != null && h.Relic?.Model is { } relicModel)
                                ShowNativeInspect(popupLayer, inspect, () => inspect.Open(allRelicModels, relicModel));
                        }));
                        row.AddChild(holder);
                    }
                }
                catch { }
            }

            var info = new VBoxContainer { Alignment = BoxContainer.AlignmentMode.Center };
            info.AddThemeConstantOverride("separation", 4);
            info.AddChild(ReviewTheme.MakeLabel(title, 14, usedUp ? ReviewTheme.Subtle : ReviewTheme.Cream));

            var badges = new HBoxContainer();
            badges.AddThemeConstantOverride("separation", 6);
            if (Get(r, "counter").ValueKind == JsonValueKind.Number)
                badges.AddChild(ReviewTheme.MakePill(ReviewI18n.T($"计数 {Get(r, "counter")}", $"Count {Get(r, "counter")}"), ReviewTheme.Aqua, 11));
            if (armed)
                badges.AddChild(ReviewTheme.MakePill(ReviewI18n.T("已就绪 ★", "Armed ★"), ReviewTheme.Gold, 11));
            if (usedUp)
                badges.AddChild(ReviewTheme.MakePill(ReviewI18n.T("已耗尽", "Used Up"), ReviewTheme.Subtle, 11, ReviewTheme.PanelBg));
            if (badges.GetChildCount() > 0)
                info.AddChild(badges);

            row.AddChild(info);
            flow.AddChild(card);
        }
    }

    private void OpenPileOverlay(string title, JsonElement[] cards)
    {
        var (popupLayer, popupBody, _) = ReviewTheme.CreateOverlay(
            screen,
            title,
            ReviewI18n.T("原版战绩同款展示（含升级与附魔图标）· 点击任意卡牌查看原版详情", "Native history-style cards (upgrades & enchantments) · click any card to inspect"),
            new Vector2(820, 560),
            theme!,
            layerOrder: 108);

        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        popupBody.AddChild(scroll);
        var flow = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        flow.AddThemeConstantOverride("h_separation", 14);
        flow.AddThemeConstantOverride("v_separation", 10);
        scroll.AddChild(flow);

        var allCardModels = new List<CardModel>();
        var built = new List<(JsonElement Json, CardModel? Model, int Count)>(cards.Length);
        foreach (var c in cards)
        {
            int cnt = Get(c, "count").ValueKind == JsonValueKind.Number ? Get(c, "count").GetInt32() : 1;
            var model = BuildCardModel(c);
            if (model != null) allCardModels.Add(model);
            built.Add((c, model, cnt));
        }

        foreach (var (c, model, cnt) in built)
        {
            if (model != null)
            {
                try
                {
                    var entry = NDeckHistoryEntry.Create(model, cnt);
                    entry.Connect(NDeckHistoryEntry.SignalName.Clicked, Callable.From<NDeckHistoryEntry>(clicked =>
                    {
                        var inspect = NGame.Instance?.GetInspectCardScreen();
                        int idx = allCardModels.IndexOf(clicked.Card);
                        if (inspect != null && idx >= 0)
                            ShowNativeInspect(popupLayer, inspect, () => inspect.Open(allCardModels, idx));
                    }));
                    flow.AddChild(entry);
                    continue;
                }
                catch { }
            }

            // Fallback pill if card model cannot be instantiated
            string name = Card(c);
            string ench = Get(c, "enchant").ToString();
            if (ench.Length > 0) name += $" [{Loc("enchantments", ench + ".title", ench)}]";
            bool upgraded = Get(c, "level").ValueKind == JsonValueKind.Number && Get(c, "level").GetInt32() > 0;
            string label = cnt > 1 ? $"{name} ×{cnt}" : name;
            flow.AddChild(ReviewTheme.MakePill(label, ench.Length > 0 ? ReviewTheme.ModelPurple : upgraded ? ReviewTheme.AgreeGreen : ReviewTheme.Cream, 13, ReviewTheme.CardInnerBg));
        }
    }
}
