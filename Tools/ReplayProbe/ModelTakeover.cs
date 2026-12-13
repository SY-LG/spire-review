using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Context;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Gold;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Nodes.Debug.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Relics;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.TestSupport;
using SpireAdvisor.Advisor;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using SpireHost.Driver;
using SpireHost.Driver.Combat;
using SpireHost.Obs.Schema;

namespace SpireReviewReplayProbe;

internal static class ModelTakeover
{
    private static readonly Queue<(Player Player, uint ChoiceId)> pendingChoices = new();
    private static bool installed;
    private static bool combatWon;
    private static bool combatEnded;
    private static bool replayingPrefix;

    // Persistent worker session state (when SPIRE_REVIEW_WORKER_SERVER is set)
    private static StreamWriter? workerWriter;
    private static StreamReader? workerReader;
    private static TaskCompletionSource<bool>? currentRunDone;
    private static string? activeOutputPath;
    private static int activeResetFlags = 134216475;
    private static int activeFromTurn = 1;
    private static int activeMaxTurns = 0;
    private static int activeMaxSeconds = 180;
    private static string[] activeEventChoices = Array.Empty<string>();
    private static FrameSource? cachedSource;
    private static int cachedResetFlags = -1;

    // Shop nested popup takeover state (only active during RunShopCore)
    private static bool inShopTakeover;
    private static readonly Stack<RewardsSet> activeShopRewardsStack = new();
    private static CardReward? activeShopCardReward;

    internal static bool IsActive =>
        !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("SPIRE_REVIEW_MODEL_SERVER")) ||
        !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("SPIRE_REVIEW_WORKER_SERVER"));

    internal static bool IsWorkerMode =>
        !string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("SPIRE_REVIEW_WORKER_SERVER"));

    internal static void Install(Harmony harmony)
    {
        if (installed) return;
        installed = true;
        DrawKnowledgeTracker.Install(harmony);
        IntentTracker.Install(harmony);
        SelectionCapture.Install(harmony);
        harmony.CreateClassProcessor(typeof(ChoiceWaitHook)).Patch();
        harmony.CreateClassProcessor(typeof(AutoHookAction)).Patch();
        harmony.CreateClassProcessor(typeof(AutoResumeAction)).Patch();
        harmony.CreateClassProcessor(typeof(WorkerReadyHook)).Patch();
        harmony.CreateClassProcessor(typeof(ShopRewardsScreenHook)).Patch();
        harmony.CreateClassProcessor(typeof(ShopCardRewardScreenHook)).Patch();
        harmony.CreateClassProcessor(typeof(ShopRelicAnimateHook)).Patch();
        harmony.CreateClassProcessor(typeof(ShopCardPreviewHook)).Patch();
        CombatManager.Instance.CombatWon += _ => { combatWon = true; };
        CombatManager.Instance.CombatEnded += _ => { combatEnded = true; };
    }

    [HarmonyPatch(typeof(NMultiplayerTest), "_Ready")]
    private static class WorkerReadyHook
    {
        static void Postfix(NMultiplayerTest __instance)
        {
            if (IsWorkerMode && workerWriter == null)
                _ = StartWorkerLoop(__instance);
        }
    }

    [HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.WaitForRemoteChoice))]
    private static class ChoiceWaitHook
    {
        static void Prefix(Player player, uint choiceId)
        {
            if (!replayingPrefix)
                pendingChoices.Enqueue((player, choiceId));
        }
    }

    [HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueueHookAction))]
    private static class AutoHookAction
    {
        static void Postfix(GenericHookGameAction action)
        {
            if (!replayingPrefix && RunManager.Instance.NetService.Type == MegaCrit.Sts2.Core.Multiplayer.Game.NetGameType.Replay)
                RunManager.Instance.ActionQueueSet.EnqueueWithoutSynchronizing(action);
        }
    }

    [HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestResumeActionAfterPlayerChoice))]
    private static class AutoResumeAction
    {
        static void Postfix(GameAction action)
        {
            if (!replayingPrefix && RunManager.Instance.NetService.Type == MegaCrit.Sts2.Core.Multiplayer.Game.NetGameType.Replay && action.Id.HasValue)
                RunManager.Instance.ActionQueueSet.ResumeActionWithoutSynchronizing(action.Id.Value);
        }
    }

    [HarmonyPatch(typeof(NRewardsScreen), nameof(NRewardsScreen.ShowScreen))]
    private static class ShopRewardsScreenHook
    {
        static bool Prefix(RewardsSet set, ref NRewardsScreen? __result)
        {
            if (!inShopTakeover) return true;
            activeShopRewardsStack.Push(set);
            __result = null;
            return false;
        }
    }

    [HarmonyPatch(typeof(NCardRewardSelectionScreen), nameof(NCardRewardSelectionScreen.ShowScreen))]
    private static class ShopCardRewardScreenHook
    {
        static bool Prefix(ref NCardRewardSelectionScreen? __result)
        {
            if (!inShopTakeover) return true;
            __result = null;
            return false;
        }
    }

    [HarmonyPatch(typeof(NRelicInventory), nameof(NRelicInventory.AnimateRelic))]
    private static class ShopRelicAnimateHook
    {
        static bool Prefix() => !inShopTakeover;
    }

    [HarmonyPatch(typeof(CardCmd), "PreviewInternal")]
    private static class ShopCardPreviewHook
    {
        static bool Prefix() => !inShopTakeover;
    }

    [HarmonyPatch(typeof(CardPileCmd), nameof(CardPileCmd.RemoveFromDeck), typeof(IReadOnlyList<CardModel>), typeof(bool))]
    private static class ShopRemovePreviewHook
    {
        static void Prefix(ref bool showPreview)
        {
            if (inShopTakeover) showPreview = false;
        }
    }

    private sealed class TurnLog
    {
        public int Turn { get; init; }
        public List<object> Actions { get; } = new();
        public object? EndState { get; set; }
    }

    private static object SnapshotCard(CardModel c) => new
    {
        card = c.Id.Entry,
        level = c.CurrentUpgradeLevel,
        cost = c.EnergyCost.CostsX ? -999 : c.EnergyCost.GetWithModifiers(MegaCrit.Sts2.Core.Entities.Cards.CostModifiers.All),
        enchant = c.Enchantment?.Id.Entry ?? "",
        enchantAmount = c.Enchantment?.Amount ?? 0
    };

    private static object SnapshotPower(PowerModel p) => new
    {
        id = p.Id.Entry,
        amount = p.Amount
    };

    private static Dictionary<(string Card, int Level), int> CountDeckCards(IEnumerable<CardModel> cards)
    {
        var counts = new Dictionary<(string Card, int Level), int>();
        foreach (var c in cards)
        {
            var key = (c.Id.Entry, c.CurrentUpgradeLevel);
            counts[key] = counts.TryGetValue(key, out int n) ? n + 1 : 1;
        }
        return counts;
    }

    private static (object[] Added, object[] Removed) DiffDeckCards(
        Dictionary<(string Card, int Level), int> before,
        Dictionary<(string Card, int Level), int> after)
    {
        var added = new List<object>();
        var removed = new List<object>();
        foreach (var kv in after)
        {
            int prev = before.TryGetValue(kv.Key, out int n) ? n : 0;
            for (int i = 0; i < kv.Value - prev; i++)
                added.Add(new { card = kv.Key.Card, level = kv.Key.Level });
        }
        foreach (var kv in before)
        {
            int next = after.TryGetValue(kv.Key, out int n) ? n : 0;
            for (int i = 0; i < kv.Value - next; i++)
                removed.Add(new { card = kv.Key.Card, level = kv.Key.Level });
        }
        return (added.ToArray(), removed.ToArray());
    }

    private static object SnapshotState(Player player, CombatState? state)
    {
        var pcs = player.PlayerCombatState;
        return new
        {
            hp = player.Creature.CurrentHp,
            maxHp = player.Creature.MaxHp,
            block = player.Creature.Block,
            energy = pcs?.Energy ?? 0,
            gold = player.Gold,
            stars = pcs?.Stars ?? 0,
            orbCapacity = pcs?.OrbQueue?.Capacity ?? 0,
            orbs = (pcs?.OrbQueue?.Orbs ?? []).Select(o => new
            {
                id = o.Id.Entry,
                passive = (int)o.PassiveVal,
                evoke = (int)o.EvokeVal
            }).ToArray(),
            powers = player.Creature.Powers.OrderBy(p => p.Id.Entry, StringComparer.Ordinal).Select(SnapshotPower).ToArray(),
            relics = player.Relics.Select(r => new
            {
                id = r.Id.Entry,
                counter = r.ShowCounter ? r.DisplayAmount : -1,
                status = r.Status.ToString(),
                usedUp = r.IsUsedUp
            }).ToArray(),
            potions = player.PotionSlots.Select(p => p?.Id.Entry ?? "").ToArray(),
            allies = (state?.Allies ?? []).Where(a => a != player.Creature).Select(a => new
            {
                model = a.ModelId.Entry,
                hp = a.CurrentHp,
                maxHp = a.MaxHp,
                block = a.Block,
                alive = a.IsAlive,
                powers = a.Powers.OrderBy(p => p.Id.Entry, StringComparer.Ordinal).Select(SnapshotPower).ToArray()
            }).ToArray(),
            enemies = (state?.Enemies ?? []).Select(e => new
            {
                target = e.CombatId,
                model = e.ModelId.Entry,
                hp = e.CurrentHp,
                maxHp = e.MaxHp,
                block = e.Block,
                alive = e.IsAlive,
                powers = e.Powers.OrderBy(p => p.Id.Entry, StringComparer.Ordinal).Select(SnapshotPower).ToArray()
            }).ToArray(),
            // Strictly ordered piles (order difference in drawPile counts as a distinct state)
            drawPile = (pcs?.DrawPile?.Cards ?? []).Select(SnapshotCard).ToArray(),
            hand = (pcs?.Hand?.Cards ?? []).Select(SnapshotCard).ToArray(),
            discardPile = (pcs?.DiscardPile?.Cards ?? []).Select(SnapshotCard).ToArray(),
            exhaustPile = (pcs?.ExhaustPile?.Cards ?? []).Select(SnapshotCard).ToArray(),
            deck = PileType.Deck.GetPile(player).Cards.Select(SnapshotCard).ToArray()
        };
    }

    private static FrameSource GetFrameSource(int resetFlags)
    {
        if (cachedSource == null || cachedResetFlags != resetFlags)
        {
            var vocab = Path.Combine(Path.GetDirectoryName(typeof(ReplayDriver).Assembly.Location)!, "vocab");
            cachedSource = new FrameSource(vocab, "v0.115.0");
            cachedSource.SetResetFlags(resetFlags);
            cachedResetFlags = resetFlags;
        }
        return cachedSource;
    }

    private static (int Row, double Pwin, double Prob, int[] Ranking) QueryModel(
        StreamWriter writer, StreamReader reader, byte[] frame, int? prevAction, int step)
    {
        var req = JsonSerializer.Serialize(new
        {
            type = "infer",
            frame = Convert.ToBase64String(frame),
            prevAction,
            step
        });
        writer.WriteLine(req);
        writer.Flush();
        string line = reader.ReadLine() ?? throw new IOException("Model server closed connection");
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
            throw new InvalidOperationException("Model server error: " + err.GetString());
        int row = root.GetProperty("row").GetInt32();
        double pwin = root.TryGetProperty("pwin", out var pw) && pw.ValueKind == JsonValueKind.Number ? pw.GetDouble() : 0.0;
        double prob = root.TryGetProperty("prob", out var pr) && pr.ValueKind == JsonValueKind.Number ? pr.GetDouble() : 0.0;
        int[] ranking = root.TryGetProperty("ranking", out var rk) && rk.ValueKind == JsonValueKind.Array
            ? rk.EnumerateArray().Select(x => x.GetInt32()).ToArray()
            : [row];
        return (row, pwin, prob, ranking);
    }

    private static async Task StartWorkerLoop(NMultiplayerTest host)
    {
        var tree = host.GetTree();
        string addr = System.Environment.GetEnvironmentVariable("SPIRE_REVIEW_WORKER_SERVER")!;
        var parts = addr.Split(':');
        try
        {
            using var client = new TcpClient(parts[0], int.Parse(parts[1]));
            using var stream = client.GetStream();
            workerWriter = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            workerReader = new StreamReader(stream, Encoding.UTF8);

            // Signal ready to daemon
            workerWriter.WriteLine(JsonSerializer.Serialize(new { type = "ready" }));
            Log.Info("ModelTakeover persistent worker connected and ready");

            while (true)
            {
                string? line = await Task.Run(() => workerReader.ReadLine());
                if (line == null) break;
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string cmd = root.TryGetProperty("type", out var tp) ? tp.GetString() ?? "" : "";
                if (cmd == "quit") break;
                if (cmd == "run_shop")
                {
                    string savePath = root.GetProperty("save").GetString()!;
                    string shopOut = root.GetProperty("output").GetString()!;
                    int shopRf = root.TryGetProperty("resetFlags", out var srf) && srf.ValueKind == JsonValueKind.Number
                        ? srf.GetInt32() : 134216475;
                    try
                    {
                        await RunShopCore(savePath, tree, workerWriter, workerReader, shopOut, shopRf);
                        try { RunManager.Instance.CleanUp(graceful: false); } catch { }
                        SelectionCapture.Clear();
                        pendingChoices.Clear();
                        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                        workerWriter.WriteLine(JsonSerializer.Serialize(new { type = "done", ok = true }));
                    }
                    catch (Exception ex)
                    {
                        Log.Error("ModelTakeover shop job error: " + ex);
                        try { RunManager.Instance.CleanUp(graceful: false); } catch { }
                        SelectionCapture.Clear();
                        pendingChoices.Clear();
                        string errDetail = ex.Message;
                        if (ex.StackTrace is { } st)
                        {
                            var topFrames = string.Join(" <- ", st.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(3).Select(s => s.Trim()));
                            if (topFrames.Length > 0) errDetail += " | " + topFrames;
                        }
                        workerWriter.WriteLine(JsonSerializer.Serialize(new { type = "done", ok = false, error = errDetail }));
                    }
                    continue;
                }
                if (cmd == "run_rest")
                {
                    string savePath = root.GetProperty("save").GetString()!;
                    string restOut = root.GetProperty("output").GetString()!;
                    int restRf = root.TryGetProperty("resetFlags", out var rrf) && rrf.ValueKind == JsonValueKind.Number
                        ? rrf.GetInt32() : 134216475;
                    try
                    {
                        await RunRestCore(savePath, tree, workerWriter, workerReader, restOut, restRf);
                        try { RunManager.Instance.CleanUp(graceful: false); } catch { }
                        SelectionCapture.Clear();
                        pendingChoices.Clear();
                        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                        workerWriter.WriteLine(JsonSerializer.Serialize(new { type = "done", ok = true }));
                    }
                    catch (Exception ex)
                    {
                        Log.Error("ModelTakeover rest job error: " + ex);
                        try { RunManager.Instance.CleanUp(graceful: false); } catch { }
                        SelectionCapture.Clear();
                        pendingChoices.Clear();
                        string errDetail = ex.Message;
                        if (ex.StackTrace is { } st)
                        {
                            var topFrames = string.Join(" <- ", st.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(3).Select(s => s.Trim()));
                            if (topFrames.Length > 0) errDetail += " | " + topFrames;
                        }
                        workerWriter.WriteLine(JsonSerializer.Serialize(new { type = "done", ok = false, error = errDetail }));
                    }
                    continue;
                }
                if (cmd == "run_reward")
                {
                    string savePath = root.GetProperty("save").GetString()!;
                    string rewardOut = root.GetProperty("output").GetString()!;
                    int rewardRf = root.TryGetProperty("resetFlags", out var rrf) && rrf.ValueKind == JsonValueKind.Number
                        ? rrf.GetInt32() : 134216475;
                    try
                    {
                        await RunRewardCore(savePath, tree, workerWriter, workerReader, rewardOut, rewardRf);
                        try { RunManager.Instance.CleanUp(graceful: false); } catch { }
                        SelectionCapture.Clear();
                        pendingChoices.Clear();
                        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                        workerWriter.WriteLine(JsonSerializer.Serialize(new { type = "done", ok = true }));
                    }
                    catch (Exception ex)
                    {
                        Log.Error("ModelTakeover reward job error: " + ex);
                        try { RunManager.Instance.CleanUp(graceful: false); } catch { }
                        SelectionCapture.Clear();
                        pendingChoices.Clear();
                        string errDetail = ex.Message;
                        if (ex.StackTrace is { } st)
                        {
                            var topFrames = string.Join(" <- ", st.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(3).Select(s => s.Trim()));
                            if (topFrames.Length > 0) errDetail += " | " + topFrames;
                        }
                        workerWriter.WriteLine(JsonSerializer.Serialize(new { type = "done", ok = false, error = errDetail }));
                    }
                    continue;
                }
                if (cmd != "run") continue;

                string mcr = root.GetProperty("mcr").GetString()!;
                activeOutputPath = root.GetProperty("output").GetString()!;
                activeResetFlags = root.TryGetProperty("resetFlags", out var rf) && rf.ValueKind == JsonValueKind.Number
                    ? rf.GetInt32() : 134216475;
                activeFromTurn = root.TryGetProperty("fromTurn", out var ft) && ft.ValueKind == JsonValueKind.Number
                    ? Math.Max(0, ft.GetInt32()) : 1;
                activeMaxTurns = root.TryGetProperty("maxTurns", out var mt) && mt.ValueKind == JsonValueKind.Number
                    ? Math.Max(0, mt.GetInt32()) : 0;
                activeMaxSeconds = root.TryGetProperty("maxSeconds", out var ms) && ms.ValueKind == JsonValueKind.Number
                    ? Math.Clamp(ms.GetInt32(), 30, 1800) : 180;
                activeEventChoices = root.TryGetProperty("eventChoices", out var evc) && evc.ValueKind == JsonValueKind.Array
                    ? evc.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray()
                    : Array.Empty<string>();

                currentRunDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                try
                {
                    host.Call("LoadReplay", mcr);
                    await currentRunDone.Task;
                    // Clean up run state so the next replay starts from a fresh state
                    try { RunManager.Instance.CleanUp(graceful: false); } catch { }
                    SelectionCapture.Clear();
                    pendingChoices.Clear();
                    await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                    workerWriter.WriteLine(JsonSerializer.Serialize(new { type = "done", ok = true }));
                }
                catch (Exception ex)
                {
                    Log.Error("ModelTakeover worker job error: " + ex);
                    try { RunManager.Instance.CleanUp(graceful: false); } catch { }
                    SelectionCapture.Clear();
                    pendingChoices.Clear();
                    string errDetail = ex.Message;
                    if (ex.StackTrace is { } st)
                    {
                        var topFrames = string.Join(" <- ", st.Split('\n', StringSplitOptions.RemoveEmptyEntries).Take(3).Select(s => s.Trim()));
                        if (topFrames.Length > 0) errDetail += " | " + topFrames;
                    }
                    workerWriter.WriteLine(JsonSerializer.Serialize(new { type = "done", ok = false, error = errDetail }));
                }
                finally
                {
                    currentRunDone = null;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("ModelTakeover worker loop terminated: " + ex);
        }
        finally
        {
            workerWriter = null;
            workerReader = null;
            tree.Quit(0);
        }
    }

    internal static async Task Run(Task setup, CombatReplay replay, List<CombatReplayEvent> recordedEvents, SceneTree tree)
    {
        if (IsWorkerMode)
        {
            try
            {
                await RunCore(setup, replay, recordedEvents, tree, workerWriter!, workerReader!, activeOutputPath!, activeResetFlags, activeFromTurn, activeMaxTurns);
                currentRunDone?.TrySetResult(true);
            }
            catch (Exception ex)
            {
                Log.Error("ModelTakeover worker run failed: " + ex);
                currentRunDone?.TrySetException(ex);
            }
            return;
        }

        // Legacy single-shot mode
        try
        {
            string serverAddr = System.Environment.GetEnvironmentVariable("SPIRE_REVIEW_MODEL_SERVER")!;
            string outputPath = System.Environment.GetEnvironmentVariable("SPIRE_REVIEW_MODEL_OUTPUT")!;
            int resetFlags = int.TryParse(System.Environment.GetEnvironmentVariable("SPIRE_REVIEW_RESET_FLAGS"), out int rf)
                ? rf : 134216475;
            int fromTurn = int.TryParse(System.Environment.GetEnvironmentVariable("SPIRE_REVIEW_FROM_TURN"), out int ft)
                ? Math.Max(1, ft) : 1;
            var parts = serverAddr.Split(':');
            using var client = new TcpClient(parts[0], int.Parse(parts[1]));
            using var stream = client.GetStream();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            using var reader = new StreamReader(stream, Encoding.UTF8);
            await RunCore(setup, replay, recordedEvents, tree, writer, reader, outputPath, resetFlags, fromTurn);
            tree.Quit(0);
        }
        catch (Exception ex)
        {
            Log.Error("ModelTakeover fatal error: " + ex);
            tree.Quit(1);
        }
    }

    private static async Task RunCore(Task setup, CombatReplay replay, List<CombatReplayEvent> recordedEvents, SceneTree tree,
        StreamWriter writer, StreamReader reader, string outputPath, int resetFlags, int fromTurn, int maxTurns = 0)
    {
        combatWon = false;
        combatEnded = false;
        bool baselineOnly = fromTurn == 0;
        replayingPrefix = baselineOnly || fromTurn > 1;
        pendingChoices.Clear();

        try { await setup; }
        finally { replay.events = recordedEvents; }

        var source = GetFrameSource(resetFlags);
        var scanner = new Scanner(source);
        SpireAdvisor.Entry.Loop = scanner;
        scanner.EnsureRunContext();

        var run = RunManager.Instance;
        var player = run.DebugOnlyGetState()!.Players.Single();

        ulong lastHeartbeatMs = Time.GetTicksMsec();
        void MaybeHeartbeat(string stage, int turn)
        {
            ulong now = Time.GetTicksMsec();
            if (now - lastHeartbeatMs < 2000) return;
            lastHeartbeatMs = now;
            try
            {
                writer.WriteLine(JsonSerializer.Serialize(new { type = "heartbeat", stage, turn }));
                writer.Flush();
            }
            catch { }
        }

        // Event combats (.mcr) load into the EventRoom before the combat-triggering choice;
        // replay the recorded event options so combat actually starts.
        var curState = run.DebugOnlyGetState();
        if (!CombatManager.Instance.IsInProgress && curState?.CurrentRoom is EventRoom && activeEventChoices.Length > 0)
        {
            foreach (var optKey in activeEventChoices)
            {
                if (CombatManager.Instance.IsInProgress) break;
                ulong waitEv = Time.GetTicksMsec();
                while (!CombatManager.Instance.IsInProgress &&
                       (curState.CurrentRoom is not EventRoom erWait || erWait.LocalMutableEvent?.CurrentOptions is not { Count: > 0 }) &&
                       Time.GetTicksMsec() - waitEv < 8000)
                {
                    MaybeHeartbeat("event_setup", 1);
                    await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                }
                if (CombatManager.Instance.IsInProgress) break;
                if (curState.CurrentRoom is EventRoom evRoom && evRoom.LocalMutableEvent is { CurrentOptions: { Count: > 0 } opts })
                {
                    int idx = -1;
                    for (int i = 0; i < opts.Count; i++)
                        if (opts[i].TextKey == optKey) { idx = i; break; }
                    if (idx < 0) break;
                    string prevFirst = opts[0].TextKey;
                    run.EventSynchronizer.ChooseLocalOption(idx);
                    ulong waitNext = Time.GetTicksMsec();
                    while (!CombatManager.Instance.IsInProgress &&
                           curState.CurrentRoom is EventRoom er2 &&
                           er2.LocalMutableEvent?.CurrentOptions is { Count: > 0 } nextOpts &&
                           nextOpts[0].TextKey == prevFirst &&
                           Time.GetTicksMsec() - waitNext < 8000)
                    {
                        MaybeHeartbeat("event_setup", 1);
                        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                    }
                }
            }
            ulong waitCombat = Time.GetTicksMsec();
            while (!combatEnded && !CombatManager.Instance.IsInProgress && Time.GetTicksMsec() - waitCombat < 15000)
            {
                MaybeHeartbeat("event_combat_wait", 1);
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }
        }

        if (!combatEnded && (!CombatManager.Instance.IsInProgress || player.PlayerCombatState == null))
            throw new InvalidOperationException($"Combat did not start in room {curState?.CurrentRoom?.GetType().Name ?? "null"}");

        // Wait until first play phase starts so initial hand/hp are ready
        ulong waitStart = Time.GetTicksMsec();
        while (!combatEnded && CombatManager.Instance.IsInProgress &&
               run.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase)
        {
            MaybeHeartbeat("init", 1);
            if (Time.GetTicksMsec() - waitStart > 45000)
                throw new TimeoutException("Timed out waiting for initial PlayPhase");
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }

        int startHp = player.Creature.CurrentHp;
        int maxHp = player.Creature.MaxHp;
        var startPotions = player.PotionSlots.Where(p => p != null).Select(p => p!.Id.Entry).ToList();
        var startDeckCounts = CountDeckCards(PileType.Deck.GetPile(player).Cards);

        // Pure player baseline recording mode (fromTurn == 0): replay full .mcr and snapshot post-turn state at each turn boundary
        if (baselineOnly)
        {
            var baselinePostTurns = new Dictionary<int, object>();
            int expectedTurn = 1;
            int lastStartedTurn = 1;
            foreach (var entry in recordedEvents)
            {
                if (combatEnded || !CombatManager.Instance.IsInProgress) break;
                switch (entry.eventType)
                {
                    case CombatReplayEventType.GameAction:
                        var action = entry.action!.ToGameAction(player);
                        if (action.ActionType == GameActionType.CombatPlayPhaseOnly)
                        {
                            ulong turnStart = Time.GetTicksMsec();
                            while (player.PlayerCombatState?.TurnNumber != expectedTurn ||
                                   run.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase)
                            {
                                MaybeHeartbeat("baseline", expectedTurn);
                                if (combatEnded || !CombatManager.Instance.IsInProgress || Time.GetTicksMsec() - turnStart > 30000)
                                    break;
                                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                            }
                            if (combatEnded || !CombatManager.Instance.IsInProgress) break;
                            int nowTurn = player.PlayerCombatState?.TurnNumber ?? expectedTurn;
                            if (nowTurn > 1 && !baselinePostTurns.ContainsKey(nowTurn - 1))
                            {
                                // Only wait for idle at the exact boundary of a brand-new turn before any actions of nowTurn are enqueued
                                ulong settleStart = Time.GetTicksMsec();
                                while (!combatEnded && CombatManager.Instance.IsInProgress &&
                                       (run.ActionExecutor.CurrentlyRunningAction != null || !run.ActionQueueSet.IsEmpty) &&
                                       Time.GetTicksMsec() - settleStart < 5000)
                                    await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                                baselinePostTurns[nowTurn - 1] = new
                                {
                                    combatEnded = false,
                                    victory = false,
                                    state = SnapshotState(player, CombatManager.Instance.DebugOnlyGetState())
                                };
                            }
                            lastStartedTurn = nowTurn;
                        }
                        run.ActionQueueSet.EnqueueWithoutSynchronizing(action);
                        if (entry.action is NetEndPlayerTurnAction end)
                            expectedTurn = end.turnNumber + 1;
                        break;
                    case CombatReplayEventType.HookAction:
                        run.ActionQueueSet.EnqueueWithoutSynchronizing(run.ActionQueueSynchronizer.GetHookActionForId(
                            entry.hookId!.Value, player.NetId, entry.gameActionType!.Value));
                        break;
                    case CombatReplayEventType.ResumeAction:
                        run.ActionQueueSet.ResumeActionWithoutSynchronizing(entry.actionId!.Value);
                        break;
                    case CombatReplayEventType.PlayerChoice:
                        run.PlayerChoiceSynchronizer.ReceiveReplayChoice(player, entry.choiceId!.Value, entry.playerChoiceResult!.Value);
                        break;
                }
            }
            ulong baseEndWait = Time.GetTicksMsec();
            while (!combatEnded && CombatManager.Instance.IsInProgress && Time.GetTicksMsec() - baseEndWait < 15000)
            {
                MaybeHeartbeat("baseline_end", expectedTurn);
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }

            int endTurnKey = Math.Max(lastStartedTurn, expectedTurn - 1);
            if (!baselinePostTurns.ContainsKey(endTurnKey))
            {
                baselinePostTurns[endTurnKey] = new
                {
                    combatEnded = combatEnded,
                    victory = combatWon || (player.Creature.CurrentHp > 0 && combatEnded),
                    state = SnapshotState(player, CombatManager.Instance.DebugOnlyGetState())
                };
            }
            replayingPrefix = false;
            var baseResult = new
            {
                status = "baseline_completed",
                victory = combatWon || (player.Creature.CurrentHp > 0 && combatEnded),
                startHp,
                maxHp,
                finalHp = player.Creature.CurrentHp,
                baselinePostTurns = baselinePostTurns.OrderBy(kv => kv.Key).ToDictionary(kv => kv.Key.ToString(), kv => kv.Value)
            };
            Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
            File.WriteAllText(outputPath, JsonSerializer.Serialize(baseResult, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            Log.Info($"ModelTakeover baseline completed turns={baselinePostTurns.Count} hp={player.Creature.CurrentHp}");
            return;
        }

        // If taking over from a later turn (fromTurn > 1), replay the recorded prefix faithfully first
        if (fromTurn > 1)
        {
            int expectedTurn = player.PlayerCombatState!.TurnNumber;
            foreach (var entry in recordedEvents)
            {
                if (combatEnded || !CombatManager.Instance.IsInProgress) break;
                if (player.PlayerCombatState?.TurnNumber >= fromTurn &&
                    run.ActionQueueSynchronizer.CombatState == ActionSynchronizerCombatState.PlayPhase &&
                    run.ActionExecutor.CurrentlyRunningAction == null &&
                    run.ActionQueueSet.IsEmpty)
                    break;

                switch (entry.eventType)
                {
                    case CombatReplayEventType.GameAction:
                        var action = entry.action!.ToGameAction(player);
                        if (action.ActionType == GameActionType.CombatPlayPhaseOnly)
                        {
                            if (expectedTurn >= fromTurn)
                            {
                                // Wait until the target takeover turn's PlayPhase begins, then hand off to model
                                ulong handoffStart = Time.GetTicksMsec();
                                while (!combatEnded && CombatManager.Instance.IsInProgress &&
                                       (player.PlayerCombatState?.TurnNumber != expectedTurn ||
                                        run.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase ||
                                        run.ActionExecutor.CurrentlyRunningAction != null ||
                                        !run.ActionQueueSet.IsEmpty))
                                {
                                    MaybeHeartbeat("prefix_handoff", fromTurn);
                                    if (Time.GetTicksMsec() - handoffStart > 30000)
                                        throw new TimeoutException($"Timed out reaching takeover turn {fromTurn}");
                                    await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                                }
                                goto HandoffComplete;
                            }
                            ulong turnStart = Time.GetTicksMsec();
                            while (player.PlayerCombatState?.TurnNumber != expectedTurn ||
                                   run.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase)
                            {
                                MaybeHeartbeat("prefix", expectedTurn);
                                if (!CombatManager.Instance.IsInProgress || Time.GetTicksMsec() - turnStart > 30000)
                                    throw new InvalidOperationException($"Prefix replay did not reach turn {expectedTurn}");
                                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                            }
                        }
                        run.ActionQueueSet.EnqueueWithoutSynchronizing(action);
                        if (entry.action is NetEndPlayerTurnAction end)
                            expectedTurn = end.turnNumber + 1;
                        break;
                    case CombatReplayEventType.HookAction:
                        run.ActionQueueSet.EnqueueWithoutSynchronizing(run.ActionQueueSynchronizer.GetHookActionForId(
                            entry.hookId!.Value, player.NetId, entry.gameActionType!.Value));
                        break;
                    case CombatReplayEventType.ResumeAction:
                        run.ActionQueueSet.ResumeActionWithoutSynchronizing(entry.actionId!.Value);
                        break;
                    case CombatReplayEventType.PlayerChoice:
                        run.PlayerChoiceSynchronizer.ReceiveReplayChoice(player, entry.choiceId!.Value, entry.playerChoiceResult!.Value);
                        break;
                }
            }
        HandoffComplete:
            replayingPrefix = false;
            pendingChoices.Clear();
            Log.Info($"ModelTakeover handed off at turn={player.PlayerCombatState?.TurnNumber} hp={player.Creature.CurrentHp}");
        }
        replayingPrefix = false;
        int takeoverStartHp = player.Creature.CurrentHp;
        var potionsUsed = new List<string>();
        var turns = new Dictionary<int, TurnLog>();
        TurnLog GetTurn(int t) => turns.TryGetValue(t, out var log) ? log : turns[t] = new TurnLog { Turn = t };

        int step = 0;
        int? prevAction = null;
        int safetyMaxSteps = 250;
        int turnsCompleted = 0;
        bool stoppedByTurnLimit = false;
        string? abortReason = null;
        ulong overallStart = Time.GetTicksMsec();
        ulong overallLimitMs = (ulong)Math.Clamp(activeMaxSeconds, 30, 1800) * 1000UL;
        ulong lastProgressMs = overallStart;
        int lastObservedTurn = player.PlayerCombatState?.TurnNumber ?? fromTurn;
        int consecutiveIdleFrames = 0;

        async Task<bool> TryHandlePendingChoice()
        {
            if (pendingChoices.Count == 0 || SelectionCapture.Top() is not { IsOpen: true } prompt)
                return false;

            var (choicePlayer, choiceId) = pendingChoices.Dequeue();
            var ep = scanner.EnsureRunContext() ?? throw new InvalidDataException("missing_run_context");
            var builder = new CardSelectBuilder(prompt, scanner.Context!, source.ClassProvider, 0, null);
            var selDecision = new Decision();
            builder.Build(selDecision, Array.Empty<CardModel>(), 0);
            selDecision.Episode = ep;
            selDecision.Seal(allowAbandon: false);

            if (selDecision.Actions.Count == 0)
            {
                pendingChoices.Enqueue((choicePlayer, choiceId));
                return false;
            }

            byte[] frame = source.Encode(selDecision, scanner.Episode, ++step, 0);
            var (row, pwin, prob, ranking) = QueryModel(writer, reader, frame, prevAction, step);
            prevAction = row;

            var chosenCards = new List<CardModel>();
            int needMin = Math.Max(prompt.ExpectMin, 1);
            bool canCancel = selDecision.Actions.Any(a => a.Verb == Verb.Cancel);
            int chosenIndex = -1;

            if ((uint)row < selDecision.Actions.Count && selDecision.Actions[row].Verb == Verb.Cancel && canCancel && prompt.ExpectMin == 0)
            {
                // Empty selection / skip
            }
            else
            {
                foreach (int r in ranking)
                {
                    if ((uint)r >= selDecision.Actions.Count) continue;
                    var a = selDecision.Actions[r];
                    if (a.Verb == Verb.SelectCard && a.Source.Kind == RefKind.Card && a.Source.Card != null)
                    {
                        if (!chosenCards.Contains(a.Source.Card))
                        {
                            chosenCards.Add(a.Source.Card);
                            if (chosenIndex < 0) chosenIndex = a.Source.Index;
                        }
                        if (chosenCards.Count >= needMin) break;
                    }
                }
            }

            NetPlayerChoiceResult netChoice;
            if (prompt.Entry.ToString().Contains("ChooseACard", StringComparison.OrdinalIgnoreCase))
                netChoice = PlayerChoiceResult.FromIndex(chosenIndex >= 0 ? chosenIndex : null).ToNetData();
            else
                netChoice = PlayerChoiceResult.FromMutableCombatCards(chosenCards).ToNetData();

            int turnNum = player.PlayerCombatState?.TurnNumber ?? 1;
            GetTurn(turnNum).Actions.Add(new
            {
                verb = (int)Verb.SelectCard,
                kind = "CardSelect",
                cards = chosenCards.Select(c => new { card = c.Id.Entry, level = c.CurrentUpgradeLevel }).ToArray(),
                pwin,
                prob
            });

            run.PlayerChoiceSynchronizer.ReceiveReplayChoice(choicePlayer, choiceId, netChoice);
            if (run.ActionExecutor.CurrentlyRunningAction is { Id: uint pausedId })
            {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                if (run.ActionExecutor.CurrentlyRunningAction?.State.ToString() == "GatheringPlayerChoice")
                    run.ActionQueueSet.ResumeActionWithoutSynchronizing(pausedId);
            }
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            return true;
        }

        while (!combatEnded && CombatManager.Instance.IsInProgress && step < safetyMaxSteps)
        {
            int liveTurn = player.PlayerCombatState?.TurnNumber ?? 1;
            MaybeHeartbeat("combat", liveTurn);
            ulong nowMs = Time.GetTicksMsec();
            if (liveTurn != lastObservedTurn)
            {
                lastObservedTurn = liveTurn;
                lastProgressMs = nowMs;
            }
            if (nowMs - overallStart > overallLimitMs)
                throw new TimeoutException($"COMBAT_TIMEOUT_LIMIT:{activeMaxSeconds}");
            if (nowMs - lastProgressMs > 45000)
                throw new TimeoutException("Model takeover stalled with no progress for 45s");

            if (await TryHandlePendingChoice())
            {
                lastProgressMs = Time.GetTicksMsec();
                consecutiveIdleFrames = 0;
                continue;
            }

            if (run.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase ||
                run.ActionExecutor.CurrentlyRunningAction != null ||
                !run.ActionQueueSet.IsEmpty)
            {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                continue;
            }

            if (++consecutiveIdleFrames < 2)
            {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                continue;
            }
            consecutiveIdleFrames = 0;

            var cstateNow = CombatManager.Instance.DebugOnlyGetState();
            if (cstateNow == null || player.Creature.CombatState != cstateNow)
            {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                continue;
            }
            var info = new CombatContext();
            var decision = new Decision().Reset(DecisionKind.Combat, null, context: info);
            CombatDecision.EnumerateState(run, player, info, decision, cstateNow, NotReady.Ready, null);
            decision.Episode = scanner.EnsureRunContext() ?? throw new InvalidDataException("missing_run_context");
            decision.Seal(allowAbandon: false);
            if (decision.Actions.Count == 0)
            {
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                continue;
            }

            byte[] combatFrame = source.Encode(decision, scanner.Episode, ++step, 0);
            var (bestRow, bestPwin, bestProb, _) = QueryModel(writer, reader, combatFrame, prevAction, step);
            prevAction = bestRow;

            if ((uint)bestRow >= decision.Actions.Count)
                bestRow = decision.Actions.FindIndex(a => a.Verb == Verb.EndTurn);
            if (bestRow < 0) bestRow = 0;

            var act = decision.Actions[bestRow];
            var pcs = player.PlayerCombatState!;
            int currentTurn = pcs.TurnNumber;
            var tlog = GetTurn(currentTurn);
            var cstate = CombatManager.Instance.DebugOnlyGetState();

            if (act.Verb == Verb.PlayCard && act.Source.Kind == RefKind.Card && act.Source.Card != null)
            {
                var card = act.Source.Card;
                var target = act.Target.Kind == RefKind.Creature ? act.Target.Creature : null;
                tlog.Actions.Add(new
                {
                    verb = (int)Verb.PlayCard,
                    card = card.Id.Entry,
                    level = card.CurrentUpgradeLevel,
                    target = target?.CombatId,
                    targetModel = target?.ModelId.Entry,
                    energyBefore = pcs.Energy,
                    pwin = bestPwin,
                    prob = bestProb
                });
                run.ActionQueueSet.EnqueueWithoutSynchronizing(new PlayCardAction(card, target));
                lastProgressMs = Time.GetTicksMsec();
            }
            else if (act.Verb == Verb.UsePotion && act.Source.Kind == RefKind.PotionSlot &&
                     player.GetPotionAtSlotIndex(act.Source.Index) is { } potion)
            {
                var target = act.Target.Kind == RefKind.Creature ? act.Target.Creature : null;
                potionsUsed.Add(potion.Id.Entry);
                tlog.Actions.Add(new
                {
                    verb = (int)Verb.UsePotion,
                    potion = potion.Id.Entry,
                    target = target?.CombatId,
                    targetModel = target?.ModelId.Entry,
                    pwin = bestPwin,
                    prob = bestProb
                });
                run.ActionQueueSet.EnqueueWithoutSynchronizing(new UsePotionAction(potion, target, true));
                lastProgressMs = Time.GetTicksMsec();
            }
            else if (act.Verb == Verb.DiscardPotion && act.Source.Kind == RefKind.PotionSlot)
            {
                var discarded = player.GetPotionAtSlotIndex(act.Source.Index);
                tlog.Actions.Add(new
                {
                    verb = (int)Verb.DiscardPotion,
                    potion = discarded?.Id.Entry,
                    slot = act.Source.Index,
                    pwin = bestPwin,
                    prob = bestProb
                });
                run.ActionQueueSet.EnqueueWithoutSynchronizing(new DiscardPotionGameAction(player, (uint)act.Source.Index, true));
                lastProgressMs = Time.GetTicksMsec();
            }
            else
            {
                tlog.EndState = SnapshotState(player, cstate);
                tlog.Actions.Add(new
                {
                    verb = (int)Verb.EndTurn,
                    pwin = bestPwin,
                    prob = bestProb
                });
                run.ActionQueueSet.EnqueueWithoutSynchronizing(new EndPlayerTurnAction(player, currentTurn));
                lastProgressMs = Time.GetTicksMsec();

                ulong turnWait = Time.GetTicksMsec();
                bool sentReady = false;
                int phaseOneIdle = 0;
                while (!combatEnded && CombatManager.Instance.IsInProgress &&
                       player.PlayerCombatState?.TurnNumber == currentTurn &&
                       Time.GetTicksMsec() - turnWait < 45000)
                {
                    MaybeHeartbeat("enemy_turn", currentTurn);
                    if (await TryHandlePendingChoice())
                    {
                        lastProgressMs = Time.GetTicksMsec();
                        continue;
                    }
                    if (!sentReady &&
                        run.ActionQueueSynchronizer.CombatState is ActionSynchronizerCombatState.EndTurnPhaseOne or ActionSynchronizerCombatState.EndTurnPhaseOneFlush &&
                        run.ActionExecutor.CurrentlyRunningAction == null &&
                        run.ActionQueueSet.IsEmpty)
                    {
                        if (++phaseOneIdle >= 3)
                        {
                            sentReady = true;
                            run.ActionQueueSet.EnqueueWithoutSynchronizing(new ReadyToBeginEnemyTurnAction(player, null));
                            lastProgressMs = Time.GetTicksMsec();
                        }
                    }
                    else
                    {
                        phaseOneIdle = 0;
                    }
                    await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                }

                if (!combatEnded && CombatManager.Instance.IsInProgress &&
                    player.PlayerCombatState?.TurnNumber == currentTurn)
                {
                    abortReason = "turn_advance_timeout";
                    break;
                }

                lastProgressMs = Time.GetTicksMsec();
                lastObservedTurn = player.PlayerCombatState?.TurnNumber ?? (currentTurn + 1);
                turnsCompleted++;
                if (maxTurns > 0 && turnsCompleted >= maxTurns && !combatEnded && CombatManager.Instance.IsInProgress)
                {
                    // Wait until next turn's PlayPhase is settled so enemy damage & end-of-round effects are finalized
                    ulong settleWait = Time.GetTicksMsec();
                    while (!combatEnded && CombatManager.Instance.IsInProgress &&
                           (run.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase ||
                            run.ActionExecutor.CurrentlyRunningAction != null ||
                            !run.ActionQueueSet.IsEmpty) &&
                           Time.GetTicksMsec() - settleWait < 30000)
                    {
                        MaybeHeartbeat("settle", currentTurn);
                        if (await TryHandlePendingChoice())
                        {
                            lastProgressMs = Time.GetTicksMsec();
                            continue;
                        }
                        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                    }
                    bool settled = combatEnded || !CombatManager.Instance.IsInProgress ||
                        (player.PlayerCombatState?.TurnNumber > currentTurn &&
                         run.ActionQueueSynchronizer.CombatState == ActionSynchronizerCombatState.PlayPhase &&
                         run.ActionExecutor.CurrentlyRunningAction == null &&
                         run.ActionQueueSet.IsEmpty);
                    if (!settled)
                    {
                        abortReason = "settle_timeout";
                        break;
                    }
                    stoppedByTurnLimit = !combatEnded;
                    break;
                }
            }

            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }

        if (!combatEnded && !stoppedByTurnLimit && abortReason == null && step >= safetyMaxSteps)
            abortReason = "max_steps_reached";

        if (!stoppedByTurnLimit && abortReason == null)
        {
            ulong endWait = Time.GetTicksMsec();
            while (!combatEnded && Time.GetTicksMsec() - endWait < 2000)
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }

        int finalHp = player.Creature.CurrentHp;
        var finalState = CombatManager.Instance.DebugOnlyGetState();
        if (turns.Count > 0)
        {
            var lastTurn = turns[turns.Keys.Max()];
            lastTurn.EndState ??= SnapshotState(player, finalState);
        }

        var (deckAdded, deckRemoved) = DiffDeckCards(startDeckCounts, CountDeckCards(PileType.Deck.GetPile(player).Cards));

        var result = new
        {
            status = combatEnded ? "completed" : stoppedByTurnLimit ? "turn_completed" : "aborted",
            abortReason,
            victory = combatWon || (finalHp > 0 && combatEnded),
            fromTurn,
            maxTurns,
            takeoverStartHp,
            startHp,
            maxHp,
            finalHp,
            hpLost = startHp - finalHp,
            turnsCount = turns.Count,
            stepsCount = step,
            startPotions,
            potionsUsed,
            deckAdded,
            deckRemoved,
            postTurnState = new
            {
                combatEnded = combatEnded,
                victory = combatWon || (finalHp > 0 && combatEnded),
                state = SnapshotState(player, finalState)
            },
            turns = turns.OrderBy(kv => kv.Key).Select(kv => new
            {
                turn = kv.Value.Turn,
                actions = kv.Value.Actions,
                endState = kv.Value.EndState
            }).ToArray()
        };

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        File.WriteAllText(outputPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        Log.Info($"ModelTakeover completed victory={result.victory} hp={finalHp} turns={result.turnsCount} steps={step}");
    }

    private static bool ShouldDeferAutoGold(Player player, Decision d)
    {
        if (player.Relics.Any(r => string.Equals(r.Id.Entry, "ECTOPLASM", StringComparison.OrdinalIgnoreCase)))
            return false;
        foreach (var act in d.Actions)
        {
            if (act.Source.Kind == RefKind.Reward && act.Source.Reward is RelicReward rr && rr.Relic != null)
            {
                // Defer auto-gold when a gold-modifying relic (e.g., Golden Idol / Ceramic Fish / etc.) is on the same reward screen
                var t = rr.Relic.GetType();
                var m = t.GetMethod("ModifyGoldGained", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
                if (m != null && m.DeclaringType != typeof(MegaCrit.Sts2.Core.Models.AbstractModel))
                    return true;
            }
        }
        return false;
    }

    private static async Task RunRewardCore(string savePath, SceneTree tree,
        StreamWriter writer, StreamReader reader, string outputPath, int resetFlags)
    {
        var typeInfo = JsonSerializationUtility.GetTypeInfo<SerializableRun>();
        var save = JsonSerializer.Deserialize(File.ReadAllBytes(savePath), typeInfo)
            ?? throw new InvalidDataException("Invalid reward SerializableRun snapshot");
        if (save.PreFinishedRoom == null)
            throw new InvalidDataException("Reward snapshot missing PreFinishedRoom");

        var run = RunManager.Instance;
        var runState = RunState.FromSerializable(save);
        await run.SetUpSavedSingleplayer(runState, save);
        await run.GenerateMap();
        var player = runState.Players.Single();

        var source = GetFrameSource(resetFlags);
        var scanner = new Scanner(source);
        SpireAdvisor.Entry.Loop = scanner;
        scanner.EnsureRunContext();

        int startHp = player.Creature.CurrentHp;
        int startGold = player.Gold;
        var startDeckCounts = CountDeckCards(PileType.Deck.GetPile(player).Cards);
        var steps = new List<object>();
        var actions = new List<object>();
        int step = 0;
        int? prevAction = null;
        string currentItemLabel = "";

        var rewardSelector = new ShopModelCardSelector(
            player,
            scanner,
            source,
            writer,
            reader,
            steps,
            () => currentItemLabel,
            () => ++step,
            () => prevAction,
            v => prevAction = v);

        var skippedRewards = new HashSet<Reward>(ReferenceEqualityComparer.Instance);
        ulong? savedLocalNetId = LocalContext.NetId;
        LocalContext.NetId = player.NetId;
        inShopTakeover = true;
        activeShopRewardsStack.Clear();
        activeShopCardReward = null;
        string status = "completed";
        string? stopReason = null;
        using var selectorScope = run.CardSelectorStack.PushSelector(player, rewardSelector);
        try
        {
            var preFinishedRoom = AbstractRoom.FromSerializable(save.PreFinishedRoom, runState)
                ?? throw new InvalidDataException("Failed to deserialize PreFinishedRoom");
            var offerTask = RewardsCmd.OfferForRoomEnd(player, preFinishedRoom);

            ulong waitStart = Time.GetTicksMsec();
            int iter = 0;
            while ((!offerTask.IsCompleted || activeShopRewardsStack.Count > 0) &&
                   iter < 40 &&
                   Time.GetTicksMsec() - waitStart < 30000)
            {
                if (activeShopRewardsStack.Count > 0)
                {
                    var rSet = activeShopRewardsStack.Peek();
                    if (run.RewardsSetSynchronizer.IsRewardsSetCompleted(rSet))
                    {
                        activeShopRewardsStack.Pop();
                        waitStart = Time.GetTicksMsec();
                        continue;
                    }
                    iter++;
                    var rCtx = new RewardContext { Set = rSet, Terminal = true };
                    var rDecision = new Decision();
                    RoomDecisions.Reward(runState, rSet, rCtx, rDecision);
                    RoomDecisions.ExtendPotions(runState, player, rDecision);
                    rDecision.Actions.RemoveAll(a =>
                        a.Verb == Verb.ChooseOption &&
                        a.Source.Kind == RefKind.Reward &&
                        a.Source.Reward != null &&
                        skippedRewards.Contains(a.Source.Reward));
                    rDecision.Episode = scanner.EnsureRunContext() ?? throw new InvalidDataException("missing_run_context");
                    rDecision.Seal(allowAbandon: false);
                    if (rDecision.Actions.Count == 0)
                    {
                        run.RewardsSetSynchronizer.SkipLocalRewardsSet();
                        activeShopRewardsStack.Pop();
                        waitStart = Time.GetTicksMsec();
                        continue;
                    }

                    int rBestRow = -1;
                    bool isAutoGold = false;
                    if (!ShouldDeferAutoGold(player, rDecision))
                    {
                        for (int i = 0; i < rDecision.Actions.Count; i++)
                        {
                            if ((rDecision.Actions[i].Flags & ActionFlags.AutoGold) != 0)
                            {
                                rBestRow = i;
                                isAutoGold = true;
                                break;
                            }
                        }
                    }
                    if (rBestRow < 0)
                    {
                        if (rDecision.Actions.Count == 1)
                        {
                            rBestRow = 0;
                        }
                        else
                        {
                            byte[] rFrame = source.Encode(rDecision, scanner.Episode, ++step, 0);
                            var (qRow, _, _, _) = QueryModel(writer, reader, rFrame, prevAction, step);
                            prevAction = qRow;
                            rBestRow = (uint)qRow < rDecision.Actions.Count
                                ? qRow
                                : rDecision.Actions.FindIndex(a => a.Verb == Verb.Proceed);
                        }
                    }
                    if (rBestRow < 0)
                    {
                        run.RewardsSetSynchronizer.SkipLocalRewardsSet();
                        activeShopRewardsStack.Pop();
                        waitStart = Time.GetTicksMsec();
                        continue;
                    }

                    var rAct = rDecision.Actions[rBestRow];
                    if (rAct.Verb == Verb.Proceed)
                    {
                        run.RewardsSetSynchronizer.SkipLocalRewardsSet();
                        activeShopRewardsStack.Pop();
                        actions.Add(new { kind = "proceed" });
                    }
                    else if (rAct.Verb == Verb.DiscardPotion && rAct.Source.Kind == RefKind.PotionSlot &&
                             player.GetPotionAtSlotIndex(rAct.Source.Index) is { } rDiscarded)
                    {
                        string pid = rDiscarded.Id.Entry;
                        await PotionCmd.Discard(rDiscarded);
                        actions.Add(new { kind = "discard_potion", item = pid });
                    }
                    else if (rAct.Verb == Verb.ChooseOption && rAct.Source.Kind == RefKind.Reward && rAct.Source.Reward is { } chosenReward)
                    {
                        if (chosenReward is CardReward cr)
                        {
                            currentItemLabel = "CardReward";
                            activeShopCardReward = cr;
                            rewardSelector.ResetLastCardRewardSkipped();
                            var deckBefore = CountDeckCards(PileType.Deck.GetPile(player).Cards);
                            try
                            {
                                await run.RewardsSetSynchronizer.SelectLocalReward(cr);
                            }
                            finally
                            {
                                activeShopCardReward = null;
                            }
                            var (cAdded, _) = DiffDeckCards(deckBefore, CountDeckCards(PileType.Deck.GetPile(player).Cards));
                            if (cAdded.Length > 0)
                            {
                                actions.Add(new { kind = "card", cards = cAdded });
                            }
                            else
                            {
                                if (!cr.SuccessfullySelected) skippedRewards.Add(cr);
                                actions.Add(new { kind = "card_skip" });
                            }
                        }
                        else if (chosenReward is PotionReward pr)
                        {
                            string pid = pr.Potion?.Id.Entry ?? "";
                            bool rOk = await run.RewardsSetSynchronizer.SelectLocalReward(pr);
                            if (rOk && pid.Length > 0)
                                actions.Add(new { kind = "potion", item = pid });
                        }
                        else if (chosenReward is RelicReward rr)
                        {
                            string rid = rr.Relic?.Id.Entry ?? "";
                            currentItemLabel = rid;
                            bool rOk = await run.RewardsSetSynchronizer.SelectLocalReward(rr);
                            if (rOk && rid.Length > 0)
                                actions.Add(new { kind = "relic", item = rid });
                        }
                        else if (chosenReward is GoldReward gr)
                        {
                            int amt = gr.Amount;
                            bool rOk = await run.RewardsSetSynchronizer.SelectLocalReward(gr);
                            if (rOk)
                                actions.Add(new { kind = "gold", amount = amt, autoGold = isAutoGold });
                        }
                        else
                        {
                            await run.RewardsSetSynchronizer.SelectLocalReward(chosenReward);
                        }
                    }
                    else
                    {
                        run.RewardsSetSynchronizer.SkipLocalRewardsSet();
                        activeShopRewardsStack.Pop();
                    }
                    waitStart = Time.GetTicksMsec();
                    await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                    continue;
                }
                await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            }

            if (offerTask.IsFaulted)
            {
                status = "error";
                stopReason = offerTask.Exception?.GetBaseException().Message ?? "reward_task_faulted";
            }
            else if (offerTask.IsCanceled)
            {
                status = "error";
                stopReason = "reward_task_canceled";
            }
            else if (!offerTask.IsCompleted)
            {
                status = "partial";
                stopReason = iter >= 40 ? "max_iterations" : "wait_timeout";
            }
            else if (activeShopRewardsStack.Count > 0)
            {
                status = "partial";
                stopReason = "uncompleted_rewards_stack";
            }
        }
        finally
        {
            inShopTakeover = false;
            activeShopRewardsStack.Clear();
            activeShopCardReward = null;
            LocalContext.NetId = savedLocalNetId;
        }

        var (deckAdded, deckRemoved) = DiffDeckCards(startDeckCounts, CountDeckCards(PileType.Deck.GetPile(player).Cards));
        var result = new
        {
            status,
            stopReason,
            floor = runState.TotalFloor,
            startGold,
            finalGold = player.Gold,
            startHp,
            finalHp = player.Creature.CurrentHp,
            finalMaxHp = player.Creature.MaxHp,
            relics = player.Relics.Select(r => r.Id.Entry).ToArray(),
            potions = player.PotionSlots.Where(p => p != null).Select(p => p!.Id.Entry).ToArray(),
            deckAdded,
            deckRemoved,
            actions,
            steps
        };
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        File.WriteAllText(outputPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        Log.Info($"ModelTakeover reward {status} floor={runState.TotalFloor} actions={actions.Count} gold={startGold}->{player.Gold} hp={startHp}->{player.Creature.CurrentHp}/{player.Creature.MaxHp}");
    }

    private static async Task RunRestCore(string savePath, SceneTree tree,
        StreamWriter writer, StreamReader reader, string outputPath, int resetFlags)
    {
        var typeInfo = JsonSerializationUtility.GetTypeInfo<SerializableRun>();
        var save = JsonSerializer.Deserialize(File.ReadAllBytes(savePath), typeInfo)
            ?? throw new InvalidDataException("Invalid rest SerializableRun snapshot");
        var run = RunManager.Instance;
        var runState = RunState.FromSerializable(save);
        await run.SetUpSavedSingleplayer(runState, save);
        await run.GenerateMap();
        var player = runState.Players.Single();

        var source = GetFrameSource(resetFlags);
        var scanner = new Scanner(source);
        SpireAdvisor.Entry.Loop = scanner;
        scanner.EnsureRunContext();

        int startHp = player.Creature.CurrentHp;
        int maxHp = player.Creature.MaxHp;
        var startDeckCounts = CountDeckCards(PileType.Deck.GetPile(player).Cards);
        var steps = new List<object>();
        var actions = new List<object>();
        int step = 0;
        int? prevAction = null;
        string status = "completed";
        string currentActionLabel = "";

        var restSelector = new ShopModelCardSelector(
            player,
            scanner,
            source,
            writer,
            reader,
            steps,
            () => currentActionLabel,
            () => ++step,
            () => prevAction,
            v => prevAction = v);

        ulong? savedLocalNetId = LocalContext.NetId;
        LocalContext.NetId = player.NetId;
        inShopTakeover = true;
        activeShopRewardsStack.Clear();
        activeShopCardReward = null;
        using var selectorScope = run.CardSelectorStack.PushSelector(player, restSelector);
        try
        {
            runState.AppendToMapPointHistory(MegaCrit.Sts2.Core.Map.MapPointType.RestSite, RoomType.RestSite, null);
            var restRoom = new RestSiteRoom();
            runState.PushRoom(restRoom);
            run.RestSiteSynchronizer.BeginRestSite();
            await Hook.AfterRoomEntered(runState, restRoom);
            for (int iter = 0; iter < 8; iter++)
            {
                var restCtx = new RestContext();
                var decision = new Decision();
                if (!RoomDecisions.Rest(runState, player, restCtx, decision))
                    break;
                RoomDecisions.ExtendPotions(runState, player, decision);
                decision.Episode = scanner.EnsureRunContext() ?? throw new InvalidDataException("missing_run_context");
                decision.Seal(allowAbandon: false);
                if (decision.Actions.Count == 0) break;

                byte[] frame = source.Encode(decision, scanner.Episode, ++step, 0);
                var (bestRow, _, _, _) = QueryModel(writer, reader, frame, prevAction, step);
                prevAction = bestRow;

                if ((uint)bestRow >= decision.Actions.Count)
                    bestRow = decision.Actions.FindIndex(a => a.Verb == Verb.Proceed);
                if (bestRow < 0) break;

                var act = decision.Actions[bestRow];
                if (act.Verb == Verb.Proceed)
                {
                    actions.Add(new { option = "PROCEED" });
                    break;
                }
                if (act.Verb == Verb.DiscardPotion && act.Source.Kind == RefKind.PotionSlot &&
                    player.GetPotionAtSlotIndex(act.Source.Index) is { } discPot)
                {
                    await PotionCmd.Discard(discPot);
                    actions.Add(new { option = "DISCARD_POTION", item = discPot.Id.Entry });
                    continue;
                }
                if (act.Verb == Verb.ChooseOption && act.Source.RestOption is { } restOpt)
                {
                    var localOpts = run.RestSiteSynchronizer.GetLocalOptions();
                    int optIdx = -1;
                    for (int i = 0; i < localOpts.Count; i++)
                        if (ReferenceEquals(localOpts[i], restOpt)) { optIdx = i; break; }
                    if (optIdx < 0) break;

                    currentActionLabel = restOpt.OptionId;
                    int hpBefore = player.Creature.CurrentHp;
                    var deckBeforeOpt = CountDeckCards(PileType.Deck.GetPile(player).Cards);
                    bool ok = await run.RestSiteSynchronizer.ChooseLocalOption(optIdx);
                    await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                    if (!ok) break;
                    var (optAdded, optRemoved) = DiffDeckCards(deckBeforeOpt, CountDeckCards(PileType.Deck.GetPile(player).Cards));
                    actions.Add(new
                    {
                        option = restOpt.OptionId,
                        hpDelta = player.Creature.CurrentHp - hpBefore,
                        deckAdded = optAdded,
                        deckRemoved = optRemoved
                    });
                }
                else
                {
                    break;
                }
            }
        }
        finally
        {
            inShopTakeover = false;
            activeShopRewardsStack.Clear();
            activeShopCardReward = null;
            LocalContext.NetId = savedLocalNetId;
        }

        var (deckAdded, deckRemoved) = DiffDeckCards(startDeckCounts, CountDeckCards(PileType.Deck.GetPile(player).Cards));
        var result = new
        {
            status,
            floor = runState.TotalFloor,
            startHp,
            maxHp,
            finalHp = player.Creature.CurrentHp,
            actions,
            steps,
            deckAdded,
            deckRemoved
        };
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        File.WriteAllText(outputPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        Log.Info($"ModelTakeover rest completed floor={runState.TotalFloor} actions={actions.Count} hp={startHp}->{player.Creature.CurrentHp}");
    }

    private static async Task RunShopCore(string savePath, SceneTree tree,
        StreamWriter writer, StreamReader reader, string outputPath, int resetFlags)
    {
        var typeInfo = JsonSerializationUtility.GetTypeInfo<SerializableRun>();
        var save = JsonSerializer.Deserialize(File.ReadAllBytes(savePath), typeInfo)
            ?? throw new InvalidDataException("Invalid shop SerializableRun snapshot");
        var run = RunManager.Instance;
        var runState = RunState.FromSerializable(save);
        await run.SetUpSavedSingleplayer(runState, save);
        await run.GenerateMap();
        var player = runState.Players.Single();
        var inventory = MerchantInventory.CreateForNormalMerchant(player);

        var source = GetFrameSource(resetFlags);
        var scanner = new Scanner(source);
        SpireAdvisor.Entry.Loop = scanner;
        scanner.EnsureRunContext();

        var steps = new List<object>();
        int step = 0;
        int? prevAction = null;
        string status = "partial";
        string? stopReason = null;
        string currentPurchaseItem = "";

        var shopSelector = new ShopModelCardSelector(
            player,
            scanner,
            source,
            writer,
            reader,
            steps,
            () => currentPurchaseItem,
            () => ++step,
            () => prevAction,
            v => prevAction = v);

        ulong? savedLocalNetId = LocalContext.NetId;
        LocalContext.NetId = player.NetId;
        inShopTakeover = true;
        activeShopRewardsStack.Clear();
        activeShopCardReward = null;
        using var selectorScope = run.CardSelectorStack.PushSelector(player, shopSelector);
        try
        {
        for (int iter = 0; iter < 32; iter++)
        {
            var shopCtx = new ShopContext();
            var decision = new Decision();
            string? note = RoomDecisions.Shop(player, runState, inventory, shopCtx, decision);
            decision.Episode = scanner.EnsureRunContext() ?? throw new InvalidDataException("missing_run_context");
            decision.Seal(allowAbandon: false);
            if (decision.Actions.Count == 0)
            {
                stopReason = note ?? "no_shop_actions";
                break;
            }

            byte[] frame = source.Encode(decision, scanner.Episode, ++step, 0);
            var (bestRow, _, _, _) = QueryModel(writer, reader, frame, prevAction, step);
            prevAction = bestRow;

            if ((uint)bestRow >= decision.Actions.Count)
                bestRow = decision.Actions.FindIndex(a => a.Verb == Verb.Proceed);
            if (bestRow < 0) break;

            var act = decision.Actions[bestRow];
            int goldBefore = player.Gold;
            if (act.Verb == Verb.Proceed)
            {
                steps.Add(new { verb = (int)Verb.Proceed, gold = goldBefore });
                status = "complete";
                break;
            }
            if (act.Verb == Verb.DiscardPotion && act.Source.Kind == RefKind.PotionSlot &&
                player.GetPotionAtSlotIndex(act.Source.Index) is { } discarded)
            {
                steps.Add(new { verb = (int)Verb.DiscardPotion, gold = goldBefore, item = discarded.Id.Entry, slot = act.Source.Index });
                await PotionCmd.Discard(discarded);
            }
            else if (act.Verb == Verb.ChooseOption && act.Source.Kind == RefKind.ShopEntry)
            {
                var entry = act.Source.ShopEntry;
                string itemId = entry switch
                {
                    MerchantCardEntry ce when ce.CreationResult?.Card != null => ce.CreationResult.Card.Id.Entry,
                    MerchantRelicEntry re when re.Model != null => re.Model.Id.Entry,
                    MerchantPotionEntry pe when pe.Model != null => pe.Model.Id.Entry,
                    MerchantCardRemovalEntry => "MerchantCardRemovalEntry",
                    _ => entry.GetType().Name
                };
                int price = entry.Cost;
                currentPurchaseItem = itemId;
                if (entry is MerchantCardRemovalEntry removalEntry)
                {
                    var deckCards = PileType.Deck.GetPile(player).Cards.Where(c => c.IsRemovable).ToList();
                    if (deckCards.Count == 0)
                    {
                        stopReason = "牌组中没有可移除的牌";
                        break;
                    }
                    var prompt = new SelectionPrompt
                    {
                        Entry = CardSelectEntry.DeckForRemoval,
                        InnerEntry = CardSelectEntry.DeckGeneric,
                        Kind = CardSelectKind.DeckRemoval,
                        Player = player,
                        Filter = c => c.IsRemovable,
                        HasPrefs = true,
                        Prefs = new CardSelectorPrefs(CardSelectorPrefs.RemoveSelectionPrompt, 1) { Cancelable = true },
                        CanSkip = true,
                        Pile = PileType.Deck.GetPile(player),
                        PileType = PileType.Deck,
                        ExpectMin = 1,
                        ExpectMax = 1
                    };
                    var builder = new CardSelectBuilder(prompt, scanner.Context!, source.ClassProvider, 0, deckCards);
                    var selDecision = new Decision();
                    builder.Build(selDecision, Array.Empty<CardModel>(), 0);
                    selDecision.Episode = scanner.EnsureRunContext() ?? throw new InvalidDataException("missing_run_context");
                    selDecision.Seal(allowAbandon: false);
                    byte[] selFrame = source.Encode(selDecision, scanner.Episode, ++step, 0);
                    var (selRow, _, _, _) = QueryModel(writer, reader, selFrame, prevAction, step);
                    prevAction = selRow;

                    if ((uint)selRow < selDecision.Actions.Count && selDecision.Actions[selRow].Verb == Verb.Cancel)
                    {
                        steps.Add(new { verb = (int)Verb.ChooseOption, gold = goldBefore, item = itemId, price, cancelled = true });
                    }
                    else if ((uint)selRow < selDecision.Actions.Count &&
                             selDecision.Actions[selRow].Verb == Verb.SelectCard &&
                             selDecision.Actions[selRow].Source.Card is { } removedCard)
                    {
                        await CardPileCmd.RemoveFromDeck(removedCard, showPreview: false);
                        player.ExtraFields.CardShopRemovalsUsed++;
                        await PlayerCmd.LoseGold(price, player, GoldLossType.Spent);
                        removalEntry.SetUsed();
                        await Hook.AfterItemPurchased(runState, player, removalEntry, price);
                        steps.Add(new
                        {
                            verb = (int)Verb.ChooseOption,
                            gold = goldBefore,
                            item = itemId,
                            price,
                            removed = removedCard.Id.Entry,
                            upgrade = removedCard.CurrentUpgradeLevel
                        });
                    }
                    else
                    {
                        stopReason = "原生引擎删牌未能选中有效卡牌";
                        break;
                    }
                    await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                    continue;
                }

                int purchaseStepIdx = steps.Count;
                steps.Add(new { verb = (int)Verb.ChooseOption, gold = goldBefore, item = itemId, price });
                var skippedShopRewards = new HashSet<Reward>();
                var purchaseTask = entry.OnTryPurchaseUnsynchronized(inventory);
                ulong pWaitStart = Time.GetTicksMsec();
                int nestedSteps = 0;
                while (!purchaseTask.IsCompleted && Time.GetTicksMsec() - pWaitStart < 8000)
                {
                    if (activeShopRewardsStack.Count > 0 && nestedSteps < 32)
                    {
                        var rSet = activeShopRewardsStack.Peek();
                        if (run.RewardsSetSynchronizer.IsRewardsSetCompleted(rSet))
                        {
                            activeShopRewardsStack.Pop();
                            pWaitStart = Time.GetTicksMsec();
                            continue;
                        }
                        nestedSteps++;
                        var rCtx = new RewardContext { Set = rSet, Terminal = false };
                        var rDecision = new Decision();
                        RoomDecisions.Reward(runState, rSet, rCtx, rDecision);
                        rDecision.Actions.RemoveAll(a =>
                            a.Verb == Verb.ChooseOption &&
                            a.Source.Kind == RefKind.Reward &&
                            a.Source.Reward != null &&
                            skippedShopRewards.Contains(a.Source.Reward));
                        rDecision.Episode = scanner.EnsureRunContext() ?? throw new InvalidDataException("missing_run_context");
                        rDecision.Seal(allowAbandon: false);
                        if (rDecision.Actions.Count == 0)
                        {
                            run.RewardsSetSynchronizer.SkipLocalRewardsSet();
                            activeShopRewardsStack.Pop();
                            pWaitStart = Time.GetTicksMsec();
                            continue;
                        }
                        byte[] rFrame = source.Encode(rDecision, scanner.Episode, ++step, 0);
                        var (rBestRow, _, _, _) = QueryModel(writer, reader, rFrame, prevAction, step);
                        prevAction = rBestRow;
                        if ((uint)rBestRow >= rDecision.Actions.Count)
                            rBestRow = rDecision.Actions.FindIndex(a => a.Verb == Verb.Proceed);
                        if (rBestRow < 0)
                        {
                            run.RewardsSetSynchronizer.SkipLocalRewardsSet();
                            activeShopRewardsStack.Pop();
                            pWaitStart = Time.GetTicksMsec();
                            continue;
                        }
                        var rAct = rDecision.Actions[rBestRow];
                        if (rAct.Verb == Verb.Proceed)
                        {
                            run.RewardsSetSynchronizer.SkipLocalRewardsSet();
                            activeShopRewardsStack.Pop();
                        }
                        else if (rAct.Verb == Verb.DiscardPotion && rAct.Source.Kind == RefKind.PotionSlot &&
                                 player.GetPotionAtSlotIndex(rAct.Source.Index) is { } rDiscarded)
                        {
                            steps.Add(new { verb = (int)Verb.DiscardPotion, gold = player.Gold, item = rDiscarded.Id.Entry, slot = rAct.Source.Index });
                            await PotionCmd.Discard(rDiscarded);
                        }
                        else if (rAct.Verb == Verb.ChooseOption && rAct.Source.Kind == RefKind.Reward && rAct.Source.Reward is { } chosenReward)
                        {
                            if (chosenReward is CardReward cr)
                            {
                                activeShopCardReward = cr;
                                shopSelector.ResetLastCardRewardSkipped();
                                try
                                {
                                    await run.RewardsSetSynchronizer.SelectLocalReward(cr);
                                }
                                finally
                                {
                                    activeShopCardReward = null;
                                }
                                if (!cr.SuccessfullySelected && shopSelector.LastCardRewardSkipped)
                                    skippedShopRewards.Add(cr);
                            }
                            else if (chosenReward is PotionReward pr)
                            {
                                string pid = pr.Potion?.Id.Entry ?? "";
                                bool rOk = await run.RewardsSetSynchronizer.SelectLocalReward(pr);
                                if (rOk && pid.Length > 0)
                                    steps.Add(new { verb = (int)Verb.ChooseOption, gold = player.Gold, nested = "potion", source = itemId, item = pid });
                            }
                            else if (chosenReward is RelicReward rr)
                            {
                                string rid = rr.Relic?.Id.Entry ?? "";
                                bool rOk = await run.RewardsSetSynchronizer.SelectLocalReward(rr);
                                if (rOk && rid.Length > 0)
                                    steps.Add(new { verb = (int)Verb.ChooseOption, gold = player.Gold, nested = "relic", source = itemId, item = rid });
                            }
                            else if (chosenReward is GoldReward gr)
                            {
                                int amt = gr.Amount;
                                bool rOk = await run.RewardsSetSynchronizer.SelectLocalReward(gr);
                                if (rOk)
                                    steps.Add(new { verb = (int)Verb.ChooseOption, gold = player.Gold, nested = "gold", source = itemId, amount = amt });
                            }
                            else
                            {
                                await run.RewardsSetSynchronizer.SelectLocalReward(chosenReward);
                            }
                        }
                        else
                        {
                            run.RewardsSetSynchronizer.SkipLocalRewardsSet();
                            activeShopRewardsStack.Pop();
                        }
                        pWaitStart = Time.GetTicksMsec();
                        await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                        continue;
                    }
                    await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                }
                if (!purchaseTask.IsCompleted)
                {
                    stopReason = $"购买 {itemId} 触发了未完成的交互式弹窗，独立推演止步于此";
                    break;
                }
                bool ok = await purchaseTask;
                if (!ok)
                {
                    if (steps.Count == purchaseStepIdx + 1)
                        steps.RemoveAt(purchaseStepIdx);
                    stopReason = $"购买 {itemId} 未成功";
                    break;
                }
            }
            else
            {
                stopReason = $"不支持的商店操作 verb={act.Verb}";
                break;
            }
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }
        }
        finally
        {
            inShopTakeover = false;
            activeShopRewardsStack.Clear();
            activeShopCardReward = null;
            LocalContext.NetId = savedLocalNetId;
        }

        var finalState = new
        {
            gold = player.Gold,
            hp = player.Creature.CurrentHp,
            maxHp = player.Creature.MaxHp,
            relics = player.Relics.Select(r => r.Id.Entry).OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            potions = player.Potions.Select(p => p.Id.Entry).OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            deck = PileType.Deck.GetPile(player).Cards
                .Select(c => $"{c.Id.Entry}:{c.CurrentUpgradeLevel}:{c.Enchantment?.Id.Entry ?? ""}:{c.Enchantment?.Amount ?? 0}")
                .OrderBy(x => x, StringComparer.Ordinal)
                .ToArray()
        };
        var result = new
        {
            status,
            source = "native_worker",
            reason = stopReason,
            finalGold = player.Gold,
            finalState,
            steps
        };
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        File.WriteAllText(outputPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        Log.Info($"ModelTakeover shop completed status={status} steps={steps.Count} gold={player.Gold}");
    }

    private sealed class ShopModelCardSelector : ICardSelector
    {
        private readonly Player _player;
        private readonly Scanner _scanner;
        private readonly FrameSource _source;
        private readonly StreamWriter _writer;
        private readonly StreamReader _reader;
        private readonly List<object> _steps;
        private readonly Func<string> _getSourceItem;
        private readonly Func<int> _nextStep;
        private readonly Func<int?> _getPrevAction;
        private readonly Action<int?> _setPrevAction;

        public bool LastCardRewardSkipped { get; private set; }

        public ShopModelCardSelector(
            Player player,
            Scanner scanner,
            FrameSource source,
            StreamWriter writer,
            StreamReader reader,
            List<object> steps,
            Func<string> getSourceItem,
            Func<int> nextStep,
            Func<int?> getPrevAction,
            Action<int?> setPrevAction)
        {
            _player = player;
            _scanner = scanner;
            _source = source;
            _writer = writer;
            _reader = reader;
            _steps = steps;
            _getSourceItem = getSourceItem;
            _nextStep = nextStep;
            _getPrevAction = getPrevAction;
            _setPrevAction = setPrevAction;
        }

        public void ResetLastCardRewardSkipped() => LastCardRewardSkipped = false;

        public CardRewardSelection GetSelectedCardReward(IReadOnlyList<CardCreationResult> options, IReadOnlyList<CardRewardAlternative> alternatives)
        {
            var cr = activeShopCardReward;
            if (cr == null)
                return default;

            var ctx = new CardRewardContext();
            var exposed = new List<CardRewardAlternative>();
            var d = new Decision();
            RoomDecisions.CardReward(cr, options, alternatives, ctx, exposed, d);
            d.Episode = _scanner.EnsureRunContext() ?? throw new InvalidDataException("missing_run_context");
            d.Seal(allowAbandon: false);
            if (d.Actions.Count == 0)
            {
                LastCardRewardSkipped = true;
                return default;
            }

            int stepNum = _nextStep();
            byte[] frame = _source.Encode(d, _scanner.Episode, stepNum, 0);
            var (bestRow, _, _, _) = QueryModel(_writer, _reader, frame, _getPrevAction(), stepNum);
            _setPrevAction(bestRow);

            if ((uint)bestRow >= d.Actions.Count)
            {
                LastCardRewardSkipped = true;
                return default;
            }

            var act = d.Actions[bestRow];
            if (act.Verb == Verb.PickOfferCard && act.Source.Kind == RefKind.Card && act.Source.Card is { } pickedCard)
            {
                _steps.Add(new
                {
                    verb = (int)Verb.PickOfferCard,
                    gold = _player.Gold,
                    nested = "card_reward",
                    source = _getSourceItem(),
                    card = pickedCard.Id.Entry,
                    upgrade = pickedCard.CurrentUpgradeLevel
                });
                return new CardRewardSelection { card = pickedCard };
            }

            if (act.Verb == Verb.ChooseOption && act.Source.Kind == RefKind.CardRewardAlt && act.Source.CardRewardAlt is { } alt)
            {
                if (string.Equals(alt.OptionId, "SKIP", StringComparison.OrdinalIgnoreCase))
                {
                    LastCardRewardSkipped = true;
                    _steps.Add(new
                    {
                        verb = (int)Verb.ChooseOption,
                        gold = _player.Gold,
                        nested = "card_reward_skip",
                        source = _getSourceItem()
                    });
                }
                else
                {
                    _steps.Add(new
                    {
                        verb = (int)Verb.ChooseOption,
                        gold = _player.Gold,
                        nested = "card_reward_alt",
                        source = _getSourceItem(),
                        alt = alt.OptionId
                    });
                }
                return new CardRewardSelection { alternative = alt };
            }

            LastCardRewardSkipped = true;
            return default;
        }

        public Task<IEnumerable<CardModel>> GetSelectedCards(IEnumerable<CardModel> options, int minSelect, int maxSelect)
        {
            var candidates = options.ToList();
            if (candidates.Count == 0)
                return Task.FromResult<IEnumerable<CardModel>>(Array.Empty<CardModel>());

            SelectionPrompt prompt;
            if (SelectionCapture.Top() is { IsOpen: true } captured)
            {
                prompt = captured;
            }
            else
            {
                bool isSmith = string.Equals(_getSourceItem(), "SMITH", StringComparison.OrdinalIgnoreCase);
                prompt = new SelectionPrompt
                {
                    Entry = isSmith ? CardSelectEntry.DeckForUpgrade : CardSelectEntry.DeckGeneric,
                    InnerEntry = isSmith ? CardSelectEntry.DeckForUpgrade : CardSelectEntry.DeckGeneric,
                    Kind = isSmith ? CardSelectKind.DeckUpgrade : CardSelectKind.DeckGeneric,
                    Player = _player,
                    HasPrefs = true,
                    Prefs = new CardSelectorPrefs(isSmith ? CardSelectorPrefs.UpgradeSelectionPrompt : CardSelectorPrefs.RemoveSelectionPrompt, minSelect, maxSelect) { Cancelable = minSelect == 0 },
                    CanSkip = minSelect == 0,
                    Pile = PileType.Deck.GetPile(_player),
                    PileType = PileType.Deck,
                    ExpectMin = minSelect,
                    ExpectMax = maxSelect
                };
            }

            var chosen = new List<CardModel>();
            var builder = new CardSelectBuilder(prompt, _scanner.Context!, _source.ClassProvider, 0, candidates);
            int maxIter = Math.Max(1, maxSelect) + 2;
            for (int i = 0; i < maxIter; i++)
            {
                var selD = new Decision();
                builder.Build(selD, chosen, 0);
                selD.Episode = _scanner.EnsureRunContext() ?? throw new InvalidDataException("missing_run_context");
                selD.Seal(allowAbandon: false);
                if (selD.Actions.Count == 0) break;

                int stepNum = _nextStep();
                byte[] selFrame = _source.Encode(selD, _scanner.Episode, stepNum, 0);
                var (selRow, _, _, _) = QueryModel(_writer, _reader, selFrame, _getPrevAction(), stepNum);
                _setPrevAction(selRow);
                if ((uint)selRow >= selD.Actions.Count) break;

                var selAct = selD.Actions[selRow];
                if (selAct.Verb == Verb.SelectCard && selAct.Source.Kind == RefKind.Card && selAct.Source.Card is { } card)
                {
                    if (!chosen.Contains(card))
                        chosen.Add(card);
                    if (chosen.Count >= maxSelect)
                        break;
                }
                else if (selAct.Verb == Verb.ConfirmSelection)
                {
                    break;
                }
                else if (selAct.Verb == Verb.Cancel)
                {
                    chosen.Clear();
                    break;
                }
                else
                {
                    break;
                }
            }

            if (chosen.Count < minSelect)
            {
                foreach (var c in candidates)
                {
                    if (!chosen.Contains(c))
                    {
                        chosen.Add(c);
                        if (chosen.Count >= minSelect) break;
                    }
                }
            }

            _steps.Add(new
            {
                verb = (int)Verb.SelectCard,
                gold = _player.Gold,
                nested = "card_select",
                source = _getSourceItem(),
                cards = chosen.Select(c => c.Id.Entry).ToArray()
            });
            return Task.FromResult<IEnumerable<CardModel>>(chosen);
        }
    }
}
