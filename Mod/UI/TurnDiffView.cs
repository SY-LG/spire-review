using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Godot;
using static SpireReview.ReviewI18n;
using static SpireReview.StepFormatter;

namespace SpireReview;

internal static class TurnDiffView
{
    private sealed class JobState
    {
        public Task<JsonElement> Task { get; set; } = null!;
        public double Percent { get; set; }
        public string Message { get; set; } = "";
        public string WorkersText { get; set; } = "";
        public string? Error { get; set; }
        public bool Done { get; set; }
        public JsonElement? Result { get; set; }
        public List<Action> Listeners { get; } = new();
    }

    private static readonly Dictionary<string, JobState> jobs = new();

    internal static string CachePath(string journalPath, string runId) =>
        Path.Combine(Path.GetDirectoryName(journalPath)!, "reports", $"turns-{runId}.json");

    private static byte[] ReadAllBytesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, System.IO.FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var ms = new MemoryStream();
        fs.CopyTo(ms);
        return ms.ToArray();
    }

    internal static (int Diffs, int Total, bool Completed, bool FinishedWithGaps, int MissingReplays, int FailedTurns)? TryReadSummary(string journalPath, string runId, string? character = null)
    {
        string path = CachePath(journalPath, runId);
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(ReadAllBytesShared(path));
            var r = doc.RootElement;
            if (!CombatReplayView.MatchesCurrentModel(r, character)) return null;
            if (!ReviewConfig.IsVersionCompatible(Get(r, "modVersion").ToString(), ReviewConfig.MinTurnDiffVersion)) return null;
            string st = Get(r, "status").ToString();
            if (st is not ("completed" or "running" or "partial")) return null;
            int diffs = Get(r, "turnDiffCount").ValueKind == JsonValueKind.Number ? Get(r, "turnDiffCount").GetInt32() : 0;
            int total = Get(r, "totalCombatTurns").ValueKind == JsonValueKind.Number ? Get(r, "totalCombatTurns").GetInt32() : 0;
            int missing = Get(r, "missingReplays").ValueKind == JsonValueKind.Number ? Get(r, "missingReplays").GetInt32() : 0;
            int failed = Get(r, "failedTurns").ValueKind == JsonValueKind.Number ? Get(r, "failedTurns").GetInt32() : 0;
            bool finishedWithGaps = st == "partial" && failed == 0;
            return (diffs, total, st == "completed", finishedWithGaps, missing, failed);
        }
        catch
        {
            return null;
        }
    }

    internal static JsonElement? TryReadSnapshot(string journalPath, string runId, string? character = null)
    {
        string path = CachePath(journalPath, runId);
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(ReadAllBytesShared(path));
            if (!CombatReplayView.MatchesCurrentModel(doc.RootElement, character)) return null;
            if (!ReviewConfig.IsVersionCompatible(Get(doc.RootElement, "modVersion").ToString(), ReviewConfig.MinTurnDiffVersion)) return null;
            return doc.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    internal static Dictionary<(int Floor, int Combat, int Turn), JsonElement> ReadTurnMap(string journalPath, string runId, string? character = null)
    {
        var map = new Dictionary<(int, int, int), JsonElement>();
        if (TryReadSnapshot(journalPath, runId, character) is not { } snap) return map;
        foreach (var t in Items(Get(snap, "turns")))
        {
            if (Get(t, "floor").TryGetInt32(out int fl) &&
                Get(t, "combat").TryGetInt32(out int cb) &&
                Get(t, "turn").TryGetInt32(out int tn))
                map[(fl, cb, tn)] = t;
        }
        return map;
    }

    internal static (bool Running, double Percent, string Message, string? Error) GetLiveState(string journalPath, string runId)
    {
        string cachePath = CachePath(journalPath, runId);
        if (jobs.TryGetValue(cachePath, out var st))
            return (!st.Done, st.Percent, st.Message, st.Error);
        return (false, 0, "", null);
    }

    internal static void Subscribe(string journalPath, string runId, Action onChanged)
    {
        string cachePath = CachePath(journalPath, runId);
        if (jobs.TryGetValue(cachePath, out var st) && !st.Listeners.Contains(onChanged))
            st.Listeners.Add(onChanged);
    }

    private static void SendPriorityCommand(string journalPath, string reportPath, string runId, string character, string targetSpec, Action onStateChanged)
    {
        string cachePath = CachePath(journalPath, runId);
        if (!jobs.TryGetValue(cachePath, out var st) || st.Done)
            StartBackground(journalPath, reportPath, runId, character, onStateChanged);
        _ = Task.Run(() =>
        {
            try
            {
                var env = EnvironmentResolver.Resolve();
                if (string.IsNullOrEmpty(env.PythonPath) || string.IsNullOrEmpty(env.CombatReplayScript)) return;
                // Brief wait if daemon is just starting up
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    var info = new ProcessStartInfo(env.PythonPath)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    info.Environment["PYTHONUTF8"] = "1";
                    info.ArgumentList.Add(env.CombatReplayScript);
                    info.ArgumentList.Add("--batch-prioritize");
                    info.ArgumentList.Add(targetSpec);
                    info.ArgumentList.Add("--output");
                    info.ArgumentList.Add(cachePath);
                    info.ArgumentList.Add("--game");
                    info.ArgumentList.Add(env.GameDir);
                    info.ArgumentList.Add("--parent-pid");
                    info.ArgumentList.Add(System.Environment.ProcessId.ToString());
                    using var proc = Process.Start(info);
                    if (proc == null) return;
                    string outTxt = proc.StandardOutput.ReadToEnd();
                    proc.WaitForExit(10000);
                    if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(outTxt))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(outTxt);
                            if (Get(doc.RootElement, "prioritized").ValueKind == JsonValueKind.True)
                                return;
                        }
                        catch { }
                    }
                    Thread.Sleep(400);
                }
            }
            catch { }
        });
    }

    internal static void PrioritizeTurn(string journalPath, string reportPath, string runId, string character, int floor, int combat, int turn, Action onStateChanged) =>
        SendPriorityCommand(journalPath, reportPath, runId, character, $"{floor}:{combat}:{turn}", onStateChanged);

    internal static void PrioritizeCombat(string journalPath, string reportPath, string runId, string character, int floor, int combat, Action onStateChanged) =>
        SendPriorityCommand(journalPath, reportPath, runId, character, $"{floor}:{combat}", onStateChanged);

    internal static void StartBackground(string journalPath, string reportPath, string runId, string character, Action onStateChanged)
    {
        string cachePath = CachePath(journalPath, runId);
        int workers = Math.Clamp(ReviewConfig.Current.DeepReplayWorkers, 1, 6);
        int timeScale = Math.Clamp(ReviewConfig.Current.WorkerTimeScale, 4, 64);

        if (jobs.TryGetValue(cachePath, out var existing) && !existing.Done)
        {
            if (!existing.Listeners.Contains(onStateChanged))
                existing.Listeners.Add(onStateChanged);
            onStateChanged();
            return;
        }

        var state = new JobState
        {
            Percent = 1,
            Message = T($"正在后台启动 {workers} 个无头引擎（{timeScale}x）...", $"Starting {workers} headless workers ({timeScale}x)...")
        };
        state.Listeners.Add(onStateChanged);

        void NotifyAll()
        {
            Callable.From(() =>
            {
                foreach (var cb in state.Listeners.ToArray())
                {
                    try { cb(); } catch { }
                }
            }).CallDeferred();
        }

        state.Task = Task.Run(() =>
        {
            try
            {
                var res = ExecuteBatch(reportPath, character, cachePath, workers, timeScale,
                    (pct, msg) =>
                    {
                        state.Percent = pct;
                        state.Message = msg;
                        NotifyAll();
                    },
                    wText =>
                    {
                        state.WorkersText = wText;
                        NotifyAll();
                    });
                state.Percent = 100;
                state.Result = res;
                state.Done = true;
                NotifyAll();
                return res;
            }
            catch (Exception ex)
            {
                state.Error = ex.Message;
                state.Done = true;
                NotifyAll();
                throw;
            }
        });
        jobs[cachePath] = state;
        onStateChanged();
    }

    private static Dictionary<(int Floor, int Combat), string> LoadCombatEnemyTitles(string reportPath)
    {
        var map = new Dictionary<(int, int), string>();
        if (string.IsNullOrEmpty(reportPath) || !File.Exists(reportPath)) return map;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(reportPath));
            foreach (var s in Items(Get(doc.RootElement, "steps")))
            {
                if (Get(s, "kind").ToString() != "Combat") continue;
                if (!Get(s, "floor").TryGetInt32(out int fl) || !Get(s, "combat").TryGetInt32(out int cb)) continue;
                var key = (fl, cb);
                if (map.ContainsKey(key)) continue;
                var enemies = Items(Get(s, "publicView", "enemies"));
                if (enemies.Length == 0) continue;
                var order = new List<string>();
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var e in enemies)
                {
                    string name = MonsterName(Get(e, "model").ToString());
                    if (string.IsNullOrEmpty(name)) continue;
                    if (!counts.ContainsKey(name)) order.Add(name);
                    counts[name] = counts.TryGetValue(name, out int c) ? c + 1 : 1;
                }
                if (order.Count > 0)
                    map[key] = string.Join("、", order.Select(n => counts[n] > 1 ? $"{n}×{counts[n]}" : n));
            }
        }
        catch { }
        return map;
    }

    internal static void Open(Node host, Theme theme, string journalPath, string reportPath, string runId, string character,
        Action<int, int, int> jumpToTurn, Action onStateChanged)
    {
        int workers = Math.Clamp(ReviewConfig.Current.DeepReplayWorkers, 1, 6);
        int timeScale = Math.Clamp(ReviewConfig.Current.WorkerTimeScale, 4, 64);
        string cachePath = CachePath(journalPath, runId);
        var enemyTitles = LoadCombatEnemyTitles(reportPath);

        var (_, body, close) = ReviewTheme.CreateOverlay(
            host,
            T("整局深度回合分歧分析", "Full-Run Turn-Level Diff Analysis"),
            T($"多 Worker（{workers} 并发 · {timeScale}x）单回合实机接管 · 流式增量展示已分析结果",
              $"Multi-worker ({workers} parallel · {timeScale}x) single-turn takeover · streaming results"),
            new Vector2(1060, 700),
            theme,
            layerOrder: 106);

        void RetryFailed()
        {
            StartBackground(journalPath, reportPath, runId, character, onStateChanged);
            close();
            Open(host, theme, journalPath, reportPath, runId, character, jumpToTurn, onStateChanged);
        }

        var existingSnap = TryReadSnapshot(journalPath, runId, character);
        bool isActivelyRunning = jobs.TryGetValue(cachePath, out var activeJob) && !activeJob.Done;
        bool hasFinishedSnap = existingSnap is { } es &&
            Get(es, "status").ToString() is "completed" or "partial" && !isActivelyRunning;
        if (hasFinishedSnap && existingSnap is { } doneData)
        {
            RenderResults(body, doneData, enemyTitles, (fl, cb, tn) => { close(); jumpToTurn(fl, cb, tn); }, isRunning: false, onRetryFailed: RetryFailed);
            return;
        }

        if (!jobs.TryGetValue(cachePath, out var st) || (st.Done && st.Error != null))
            StartBackground(journalPath, reportPath, runId, character, onStateChanged);

        st = jobs[cachePath];

        var statusCard = ReviewTheme.MakeCard(padH: 16, padV: 14);
        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 8);
        statusCard.AddChild(box);
        var statusLbl = ReviewTheme.MakeLabel(st.Message, 14, ReviewTheme.Gold, wrap: true);
        var bar = new ProgressBar
        {
            MinValue = 0,
            MaxValue = 100,
            Value = st.Percent,
            ShowPercentage = true,
            CustomMinimumSize = new Vector2(0, 22)
        };
        var actionsRow = new HBoxContainer();
        actionsRow.AddThemeConstantOverride("separation", 10);
        var hideBtn = ReviewTheme.MakeAccentButton(T("后台运行（收起继续复盘）", "Run in Background (Hide)"), ReviewTheme.Aqua);
        hideBtn.Pressed += close;
        actionsRow.AddChild(hideBtn);

        bool workersExpanded = false;
        var workersPanel = ReviewTheme.MakeCard(ReviewTheme.CardInnerBg, ReviewTheme.CardBorder, padH: 12, padV: 8);
        workersPanel.Visible = false;
        var workersLbl = ReviewTheme.MakeLabel(
            string.IsNullOrEmpty(st.WorkersText) ? T("正在等待 Worker 启动...", "Waiting for workers...") : st.WorkersText,
            12, ReviewTheme.Muted, wrap: true);
        workersPanel.AddChild(workersLbl);

        var toggleWorkersBtn = ReviewTheme.MakeAccentButton(T("展开 Worker 状态 ▼", "Show Workers ▼"), ReviewTheme.Subtle);
        toggleWorkersBtn.Pressed += () =>
        {
            workersExpanded = !workersExpanded;
            workersPanel.Visible = workersExpanded;
            toggleWorkersBtn.Text = workersExpanded
                ? T("收起 Worker 状态 ▲", "Hide Workers ▲")
                : T("展开 Worker 状态 ▼", "Show Workers ▼");
        };
        actionsRow.AddChild(toggleWorkersBtn);

        var retryBtn = ReviewTheme.MakeAccentButton(T("重新尝试", "Retry"), ReviewTheme.Gold);
        retryBtn.Visible = false;
        retryBtn.Pressed += () =>
        {
            close();
            StartBackground(journalPath, reportPath, runId, character, onStateChanged);
            Open(host, theme, journalPath, reportPath, runId, character, jumpToTurn, onStateChanged);
        };
        actionsRow.AddChild(retryBtn);

        box.AddChild(statusLbl);
        box.AddChild(bar);
        box.AddChild(actionsRow);
        box.AddChild(workersPanel);
        body.AddChild(statusCard);

        var liveResultsHost = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        liveResultsHost.AddThemeConstantOverride("separation", 8);
        body.AddChild(liveResultsHost);

        int lastRenderedCount = -1;

        void SyncView()
        {
            if (!GodotObject.IsInstanceValid(body)) return;
            if (st.Done && st.Result is { } ready)
            {
                foreach (var child in body.GetChildren())
                {
                    body.RemoveChild(child);
                    child.QueueFree();
                }
                RenderResults(body, ready, enemyTitles, (fl, cb, tn) => { close(); jumpToTurn(fl, cb, tn); }, isRunning: false, onRetryFailed: RetryFailed);
                return;
            }
            if (st.Error != null)
            {
                if (GodotObject.IsInstanceValid(statusLbl))
                {
                    statusLbl.Text = T("深度回合分析失败 · ", "Turn diff analysis failed · ") + st.Error;
                    statusLbl.AddThemeColorOverride("font_color", ReviewTheme.DisagreeRed);
                }
                if (GodotObject.IsInstanceValid(retryBtn)) retryBtn.Visible = true;
                return;
            }
            if (GodotObject.IsInstanceValid(statusLbl)) statusLbl.Text = st.Message;
            if (GodotObject.IsInstanceValid(bar)) bar.Value = Math.Clamp(st.Percent, 0, 100);
            if (GodotObject.IsInstanceValid(workersLbl) && !string.IsNullOrEmpty(st.WorkersText))
                workersLbl.Text = st.WorkersText;

            // Stream already-analyzed turns live without waiting for 100% completion
            if (TryReadSnapshot(journalPath, runId) is { } partial)
            {
                int cnt = Get(partial, "checkedTurns").ValueKind == JsonValueKind.Number ? Get(partial, "checkedTurns").GetInt32() : 0;
                if (cnt > 0 && cnt != lastRenderedCount && GodotObject.IsInstanceValid(liveResultsHost))
                {
                    lastRenderedCount = cnt;
                    foreach (var child in liveResultsHost.GetChildren())
                    {
                        liveResultsHost.RemoveChild(child);
                        child.QueueFree();
                    }
                    RenderResults(liveResultsHost, partial, enemyTitles, (fl, cb, tn) => { close(); jumpToTurn(fl, cb, tn); }, isRunning: true);
                }
            }
        }

        st.Listeners.Add(SyncView);
        SyncView();
    }

    private static JsonElement ExecuteBatch(string reportPath, string character, string cachePath,
        int workers, int timeScale, Action<double, string> onProgress, Action<string>? onWorkers = null)
    {
        var env = EnvironmentResolver.Resolve();
        if (string.IsNullOrEmpty(env.PythonPath) || string.IsNullOrEmpty(env.ModelsDir) || string.IsNullOrEmpty(env.CombatReplayScript))
            throw new InvalidDataException(T("未找到推理环境或模型权重，请在 Mod 设置中检查。", "Inference environment or models not found."));
        string? modelFile = Directory.EnumerateFiles(env.ModelsDir, $"{character}-*.pt").FirstOrDefault();
        if (modelFile == null)
            throw new FileNotFoundException(T($"未找到 {character} 的默认权重", $"Missing checkpoint for {character}"));

        int idleMins = ReviewConfig.Current.WorkerIdleMinutes;
        string idleSec = (idleMins <= 0 ? 86400 : idleMins * 60).ToString();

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
        info.Environment["SPIRE_REVIEW_TIME_SCALE"] = timeScale.ToString();
        info.ArgumentList.Add(env.CombatReplayScript);
        info.ArgumentList.Add("--batch-report");
        info.ArgumentList.Add(reportPath);
        info.ArgumentList.Add("--model");
        info.ArgumentList.Add(modelFile);
        info.ArgumentList.Add("--game");
        info.ArgumentList.Add(env.GameDir);
        info.ArgumentList.Add("--workers");
        info.ArgumentList.Add(workers.ToString());
        info.ArgumentList.Add("--time-scale");
        info.ArgumentList.Add(timeScale.ToString());
        info.ArgumentList.Add("--output");
        info.ArgumentList.Add(cachePath);
        info.ArgumentList.Add("--parent-pid");
        info.ArgumentList.Add(System.Environment.ProcessId.ToString());
        info.ArgumentList.Add("--idle-timeout");
        info.ArgumentList.Add(idleSec);

        using var proc = Process.Start(info) ?? throw new IOException("Failed to launch combat_replay.py --batch-report");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var errLines = new List<string>();
        while (proc.StandardError.ReadLine() is { } line)
        {
            if (line.StartsWith("PROGRESS ", StringComparison.Ordinal))
            {
                var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (p.Length >= 6)
                {
                    var frac = p[1].Split('/');
                    int done = frac.Length == 2 && int.TryParse(frac[0], out int d) ? d : 0;
                    int total = frac.Length == 2 && int.TryParse(frac[1], out int t) && t > 0 ? t : 1;
                    string fl = p[2];
                    string tn = p[3];
                    string diffs = p[4];
                    string etaOrStage = p[5];
                    string stage = p.Length >= 7 ? p[6] : etaOrStage;
                    double pct = stage == "loading_model" ? 3.0
                        : stage == "starting_workers" ? 8.0
                        : 8.0 + 92.0 * done / total;
                    string msg = stage switch
                    {
                        "loading_model" => T("正在加载角色模型权重...", "Loading character model..."),
                        "starting_workers" => T($"正在启动 {workers} 个无头游戏引擎（{timeScale}x）...", $"Booting {workers} headless workers ({timeScale}x)..."),
                        "baseline" => T($"正在采集玩家战斗基线 · {pct:F0}%（{done}/{total} · 第 {fl} 层）",
                                        $"Recording player baselines · {pct:F0}% ({done}/{total} · Floor {fl})"),
                        _ => T($"正在对比第 {fl} 层 回合 {tn} · {pct:F0}%（{done}/{total} · 已检出 {diffs} 处回合分歧 · 预计剩余 {etaOrStage}s）",
                               $"Checking Floor {fl} Turn {tn} · {pct:F0}% ({done}/{total} · {diffs} turn diffs · ETA {etaOrStage}s)")
                    };
                    onProgress(pct, msg);
                }
            }
            else if (line.StartsWith("WORKERS ", StringComparison.Ordinal))
            {
                if (onWorkers != null)
                {
                    try
                    {
                        using var wdoc = JsonDocument.Parse(line["WORKERS ".Length..]);
                        var sb = new StringBuilder();
                        foreach (var w in wdoc.RootElement.EnumerateArray())
                        {
                            int wid = Get(w, "worker").ValueKind == JsonValueKind.Number ? Get(w, "worker").GetInt32() : 0;
                            string stg = Get(w, "stage").ToString();
                            if (sb.Length > 0) sb.Append('\n');
                            if (stg == "idle")
                            {
                                sb.Append(T($"Worker #{wid} · 空闲", $"Worker #{wid} · Idle"));
                            }
                            else
                            {
                                int wfl = Get(w, "floor").ValueKind == JsonValueKind.Number ? Get(w, "floor").GetInt32() : 0;
                                int wtn = Get(w, "turn").ValueKind == JsonValueKind.Number ? Get(w, "turn").GetInt32() : 0;
                                string wkind = Get(w, "kind").ToString();
                                double wel = Get(w, "elapsed").ValueKind == JsonValueKind.Number ? Get(w, "elapsed").GetDouble() : 0;
                                string stageLabel = stg switch
                                {
                                    "starting" => T("启动中", "Starting"),
                                    "init" => T("初始化", "Init"),
                                    "event_setup" or "event_combat_wait" => T("事件进战", "Event Setup"),
                                    "baseline" or "baseline_end" => T("基线回放", "Baseline"),
                                    "prefix" or "prefix_handoff" => T("前缀复现", "Prefix"),
                                    "model" => T("模型出牌", "Model"),
                                    "enemy_turn" => T("敌方回合", "Enemy Turn"),
                                    "settle" => T("回合结算", "Settling"),
                                    _ => stg
                                };
                                string taskDesc = wkind == "baseline"
                                    ? T($"第 {wfl} 层 基线", $"Floor {wfl} Baseline")
                                    : T($"第 {wfl} 层 第 {wtn} 回合", $"Floor {wfl} Turn {wtn}");
                                sb.Append(T($"Worker #{wid} · {taskDesc}（{stageLabel}）· 已运行 {wel:F0}s",
                                            $"Worker #{wid} · {taskDesc} ({stageLabel}) · {wel:F0}s"));
                            }
                        }
                        onWorkers(sb.ToString());
                    }
                    catch { }
                }
            }
            else if (!string.IsNullOrWhiteSpace(line) && !line.StartsWith("WARN ", StringComparison.Ordinal))
            {
                errLines.Add(line);
            }
        }
        stdoutTask.Wait();
        proc.WaitForExit();
        if (proc.ExitCode != 0 || !File.Exists(cachePath))
            throw new InvalidOperationException(errLines.TakeLast(4).Aggregate("", (s, l) => s + l + " "));

        using var doc = JsonDocument.Parse(ReadAllBytesShared(cachePath));
        return doc.RootElement.Clone();
    }

    internal static string TranslateReason(string r)
    {
        if (r.StartsWith("hp(", StringComparison.Ordinal)) return T("血量 ", "HP ") + r[3..^1];
        if (r.StartsWith("maxHp(", StringComparison.Ordinal)) return T("血上限 ", "MaxHP ") + r[6..^1];
        if (r.StartsWith("gold(", StringComparison.Ordinal)) return T("金币 ", "Gold ") + r[5..^1];
        if (r.StartsWith("block(", StringComparison.Ordinal)) return T("格挡 ", "Block ") + r[6..^1];
        if (r.StartsWith("energy(", StringComparison.Ordinal)) return T("能量 ", "Energy ") + r[7..^1];
        if (r == "error:TimeoutError") return T("重放超时（45s 无响应）", "Replay Timeout (45s)");
        if (r.StartsWith("error:", StringComparison.Ordinal)) return T("执行异常：", "Error: ") + r[6..];
        if (r == "missing_replay") return T("缺少该战斗录像", "Missing Combat Replay");
        if (r.StartsWith("replay_", StringComparison.Ordinal)) return T("重放中途终止", "Replay Aborted");
        return r switch
        {
            "combat_ended_diff" => T("是否本回合斩杀不同", "Kill Timing Diff"),
            "victory_diff" => T("胜负不同", "Victory Diff"),
            "stars" => T("星辰数不同", "Stars Diff"),
            "orbs" => T("充能球不同", "Orbs Diff"),
            "player_powers" => T("玩家状态(Buff)不同", "Player Powers Diff"),
            "allies" => T("召唤物状态不同", "Allies Diff"),
            "enemies" => T("敌人血量/状态不同", "Enemies Diff"),
            "potions" => T("药水不同", "Potions Diff"),
            "relics" => T("遗物计数/状态不同", "Relics Diff"),
            "deck" => T("永久牌组变化不同", "Deck Diff"),
            "drawPile_order" => T("抽牌堆顺序不同", "Draw Pile Order Diff"),
            "drawPile" => T("抽牌堆内容不同", "Draw Pile Diff"),
            "hand" => T("保留手牌不同", "Hand Diff"),
            "discardPile_order" => T("弃牌堆顺序不同", "Discard Order Diff"),
            "discardPile" => T("弃牌堆内容不同", "Discard Pile Diff"),
            "exhaustPile" => T("消耗堆不同", "Exhaust Pile Diff"),
            "baseline_failed" or "baseline_missing_turn" => T("基线录像异常跳过", "Baseline Skipped"),
            _ => r
        };
    }

    internal static string FormatModelActionShort(JsonElement a, HashSet<string>? duplicateModels = null)
    {
        int verb = Get(a, "verb").ValueKind == JsonValueKind.Number ? Get(a, "verb").GetInt32() : 0;
        if (verb == 1) return T("结束回合", "End Turn");
        string tm = Get(a, "targetModel").ToString();
        string tid = Get(a, "target").ValueKind == JsonValueKind.Number ? Get(a, "target").ToString() : "";
        string targetSuffix = tm.Length > 0
            ? " → " + FormatMonsterWithOptionalNum(tm, tid, duplicateModels)
            : "";
        if (verb == 3)
        {
            string card = Loc("cards", Get(a, "card") + ".title", Get(a, "card").ToString());
            string lvl = Get(a, "level").ToString();
            if (lvl.Length > 0 && lvl != "0") card += "+" + lvl;
            return card + targetSuffix;
        }
        if (verb == 4)
            return T("用药 ", "Potion ") + Loc("potions", Get(a, "potion") + ".title", Get(a, "potion").ToString()) + targetSuffix;
        if (verb == 5)
            return T("丢药 ", "Discard ") + Loc("potions", Get(a, "potion") + ".title", Get(a, "potion").ToString());
        if (verb == 7)
        {
            var cards = Items(Get(a, "cards")).Select(Card).ToArray();
            return T("选牌 ", "Select ") + (cards.Length > 0 ? string.Join("、", cards) : T("空", "None"));
        }
        return T("操作", "Action");
    }

    private static void RenderResults(VBoxContainer body, JsonElement data, Dictionary<(int Floor, int Combat), string> enemyTitles,
        Action<int, int, int> onJump, bool isRunning, Action? onRetryFailed = null)
    {
        int totalTurns = Get(data, "totalCombatTurns").ValueKind == JsonValueKind.Number ? Get(data, "totalCombatTurns").GetInt32() : 0;
        int checkedTurns = Get(data, "checkedTurns").ValueKind == JsonValueKind.Number ? Get(data, "checkedTurns").GetInt32() : 0;
        int diffCount = Get(data, "turnDiffCount").ValueKind == JsonValueKind.Number ? Get(data, "turnDiffCount").GetInt32() : 0;
        int eqSaved = Get(data, "equivalentTurnsSaved").ValueKind == JsonValueKind.Number ? Get(data, "equivalentTurnsSaved").GetInt32() : 0;
        int failedCount = Get(data, "failedTurns").ValueKind == JsonValueKind.Number ? Get(data, "failedTurns").GetInt32() : 0;
        int missingReplays = Get(data, "missingReplays").ValueKind == JsonValueKind.Number ? Get(data, "missingReplays").GetInt32() : 0;
        double elapsed = Get(data, "elapsedSeconds").ValueKind == JsonValueKind.Number ? Get(data, "elapsedSeconds").GetDouble() : 0;

        if (!isRunning && failedCount > 0 && onRetryFailed != null)
        {
            var retryRow = new HBoxContainer();
            retryRow.AddThemeConstantOverride("separation", 10);
            retryRow.AddChild(ReviewTheme.MakeLabel(
                T($"有 {failedCount} 个回合分析失败（可点右侧重试，失败详情见列表顶部）：",
                  $"{failedCount} turn(s) failed (retry on the right; details at top of list):"),
                13, ReviewTheme.EnergyOrange));
            var retryFailedBtn = ReviewTheme.MakeAccentButton(T($"重试 {failedCount} 个失败回合", $"Retry {failedCount} Failed"), ReviewTheme.ModelPurple);
            retryFailedBtn.Pressed += () => onRetryFailed();
            retryRow.AddChild(retryFailedBtn);
            body.AddChild(retryRow);
        }

        int candidateTurns = checkedTurns + failedCount + missingReplays;
        int alreadyAgreed = !isRunning && totalTurns >= candidateTurns ? totalTurns - candidateTurns : 0;

        var summary = new HFlowContainer();
        summary.AddThemeConstantOverride("h_separation", 8);
        summary.AddThemeConstantOverride("v_separation", 6);
        body.AddChild(summary);
        if (!isRunning)
        {
            summary.AddChild(ReviewTheme.MakePill(T($"共 {totalTurns} 回合", $"{totalTurns} Total Turns"), ReviewTheme.Cream, 12, ReviewTheme.CardInnerBg));
            if (alreadyAgreed > 0)
                summary.AddChild(ReviewTheme.MakePill(T($"原步一致 {alreadyAgreed}", $"Step-Agreed {alreadyAgreed}"), ReviewTheme.AgreeGreen, 12, ReviewTheme.CardInnerBg));
            summary.AddChild(ReviewTheme.MakePill(T($"已检核 {checkedTurns}/{candidateTurns}", $"Checked {checkedTurns}/{candidateTurns}"), ReviewTheme.Cream, 12, ReviewTheme.CardInnerBg));
        }
        else
        {
            summary.AddChild(ReviewTheme.MakePill(T($"已检核 {checkedTurns} 回合", $"Checked {checkedTurns}"), ReviewTheme.Cream, 12, ReviewTheme.CardInnerBg));
        }
        summary.AddChild(ReviewTheme.MakePill(T($"确认回合分歧 {diffCount} 处", $"True Turn Diffs {diffCount}"), diffCount > 0 ? ReviewTheme.DisagreeRed : ReviewTheme.AgreeGreen, 12));
        summary.AddChild(ReviewTheme.MakePill(T($"全状态等价消除 {eqSaved} 回合", $"Equivalent Saved {eqSaved}"), ReviewTheme.AgreeGreen, 12));
        if (failedCount > 0)
            summary.AddChild(ReviewTheme.MakePill(T($"分析失败 {failedCount} 回合", $"Failed {failedCount}"), ReviewTheme.EnergyOrange, 12));
        if (missingReplays > 0)
            summary.AddChild(ReviewTheme.MakePill(T($"缺录像 {missingReplays} 回合", $"Missing Replay {missingReplays}"), ReviewTheme.Subtle, 12, ReviewTheme.PanelBg));
        if (!isRunning && elapsed > 0)
            summary.AddChild(ReviewTheme.MakePill(T($"总耗时 {elapsed:F1}s", $"{elapsed:F1}s"), ReviewTheme.Subtle, 12, ReviewTheme.PanelBg));

        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        body.AddChild(scroll);
        var list = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        list.AddThemeConstantOverride("separation", 8);
        scroll.AddChild(list);

        var allTurns = Items(Get(data, "turns"));
        var failedTurns = allTurns
            .Where(t => Get(t, "status").ToString() is "error" or "aborted" or "baseline_failed" or "missing_replay")
            .ToArray();
        var diffTurns = allTurns
            .Where(t => Get(t, "isDiff").ValueKind == JsonValueKind.True && Get(t, "status").ToString() is "" or "ok")
            .ToArray();

        if (failedTurns.Length > 0)
        {
            list.AddChild(ReviewTheme.MakeLabel(
                T($"以下 {failedTurns.Length} 个回合未能完成检核：", $"{failedTurns.Length} turn(s) could not be verified:"),
                13, ReviewTheme.EnergyOrange));
            foreach (var t in failedTurns)
            {
                int fl = Get(t, "floor").GetInt32();
                int cb = Get(t, "combat").GetInt32();
                int tn = Get(t, "turn").GetInt32();
                var card = ReviewTheme.MakeCard(ReviewTheme.CardBg, ReviewTheme.EnergyOrange, 12, 10);
                var box = new VBoxContainer();
                box.AddThemeConstantOverride("separation", 6);
                card.AddChild(box);

                var head = new HBoxContainer();
                head.AddThemeConstantOverride("separation", 8);
                box.AddChild(head);
                string enemyPart = enemyTitles.TryGetValue((fl, cb), out var en) && en.Length > 0 ? $" · {en}" : "";
                head.AddChild(ReviewTheme.MakeLabel(T($"第 {fl} 层{enemyPart} · 第 {tn} 回合", $"Floor {fl}{enemyPart} · Turn {tn}"), 14, ReviewTheme.EnergyOrange));
                head.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
                var jumpBtn = new Button { Text = T("跳转该回合", "Jump to Turn") };
                jumpBtn.AddThemeFontSizeOverride("font_size", 12);
                jumpBtn.Pressed += () => onJump(fl, cb, tn);
                head.AddChild(jumpBtn);

                var reasonsFlow = new HFlowContainer();
                reasonsFlow.AddThemeConstantOverride("h_separation", 6);
                reasonsFlow.AddThemeConstantOverride("v_separation", 4);
                foreach (var r in Items(Get(t, "reasons")))
                    reasonsFlow.AddChild(ReviewTheme.MakePill(TranslateReason(r.ToString()), ReviewTheme.EnergyOrange, 11));
                box.AddChild(reasonsFlow);

                list.AddChild(card);
            }
        }

        if (diffTurns.Length == 0)
        {
            list.AddChild(ReviewTheme.MakeLabel(
                isRunning
                    ? T("已完成回合暂未发现状态分歧，后台仍在继续分析中...", "No turn diffs found so far; background analysis continuing...")
                    : failedTurns.Length > 0
                        ? T("其余已完成检核的战斗回合均与模型等价。", "All other verified combat turns matched the model's full post-turn state.")
                        : T("本局所有战斗回合在完整状态对比下均与模型等价！", "All combat turns matched the model's full post-turn state!"),
                15, ReviewTheme.AgreeGreen));
            return;
        }

        foreach (var t in diffTurns)
        {
            int fl = Get(t, "floor").GetInt32();
            int cb = Get(t, "combat").GetInt32();
            int tn = Get(t, "turn").GetInt32();
            var card = ReviewTheme.MakeCard(ReviewTheme.CardBg, ReviewTheme.CardBorder, 12, 10);
            var box = new VBoxContainer();
            box.AddThemeConstantOverride("separation", 6);
            card.AddChild(box);

            var head = new HBoxContainer();
            head.AddThemeConstantOverride("separation", 8);
            box.AddChild(head);
            string enemyPart = enemyTitles.TryGetValue((fl, cb), out var en) && en.Length > 0 ? $" · {en}" : "";
            head.AddChild(ReviewTheme.MakeLabel(T($"第 {fl} 层{enemyPart} · 第 {tn} 回合", $"Floor {fl}{enemyPart} · Turn {tn}"), 14, ReviewTheme.Gold));
            var spacer = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            head.AddChild(spacer);
            var jumpBtn = new Button { Text = T("跳转该回合", "Jump to Turn") };
            jumpBtn.AddThemeFontSizeOverride("font_size", 12);
            jumpBtn.Pressed += () => onJump(fl, cb, tn);
            head.AddChild(jumpBtn);

            var reasonsFlow = new HFlowContainer();
            reasonsFlow.AddThemeConstantOverride("h_separation", 6);
            reasonsFlow.AddThemeConstantOverride("v_separation", 4);
            foreach (var r in Items(Get(t, "reasons")))
                reasonsFlow.AddChild(ReviewTheme.MakePill(TranslateReason(r.ToString()), ReviewTheme.DisagreeRed, 11));
            box.AddChild(reasonsFlow);

            var acts = Items(Get(t, "modelActions"));
            if (acts.Length > 0)
            {
                var actFlow = new HFlowContainer();
                actFlow.AddThemeConstantOverride("h_separation", 5);
                actFlow.AddThemeConstantOverride("v_separation", 4);
                actFlow.AddChild(ReviewTheme.MakeLabel(T("模型本回合：", "Model Turn:"), 12, ReviewTheme.ModelPurple));
                foreach (var a in acts)
                    actFlow.AddChild(ReviewTheme.MakePill(FormatModelActionShort(a), ReviewTheme.Cream, 11, ReviewTheme.CardInnerBg));
                box.AddChild(actFlow);
            }

            list.AddChild(card);
        }
    }
}
