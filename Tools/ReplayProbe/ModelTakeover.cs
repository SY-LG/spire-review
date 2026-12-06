using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Commands;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Nodes.Debug.Multiplayer;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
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

    // Persistent worker session state (when SPIRE_REVIEW_WORKER_SERVER is set)
    private static StreamWriter? workerWriter;
    private static StreamReader? workerReader;
    private static TaskCompletionSource<bool>? currentRunDone;
    private static string? activeOutputPath;
    private static int activeResetFlags = 134216475;
    private static FrameSource? cachedSource;
    private static int cachedResetFlags = -1;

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
            pendingChoices.Enqueue((player, choiceId));
        }
    }

    [HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueueHookAction))]
    private static class AutoHookAction
    {
        static void Postfix(GenericHookGameAction action)
        {
            if (RunManager.Instance.NetService.Type == MegaCrit.Sts2.Core.Multiplayer.Game.NetGameType.Replay)
                RunManager.Instance.ActionQueueSet.EnqueueWithoutSynchronizing(action);
        }
    }

    [HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestResumeActionAfterPlayerChoice))]
    private static class AutoResumeAction
    {
        static void Postfix(GameAction action)
        {
            if (RunManager.Instance.NetService.Type == MegaCrit.Sts2.Core.Multiplayer.Game.NetGameType.Replay && action.Id.HasValue)
                RunManager.Instance.ActionQueueSet.ResumeActionWithoutSynchronizing(action.Id.Value);
        }
    }

    private sealed class TurnLog
    {
        public int Turn { get; init; }
        public List<object> Actions { get; } = new();
        public object? EndState { get; set; }
    }

    private static object SnapshotState(Player player, CombatState? state) => new
    {
        hp = player.Creature.CurrentHp,
        maxHp = player.Creature.MaxHp,
        block = player.Creature.Block,
        energy = player.PlayerCombatState?.Energy ?? 0,
        enemies = (state?.Enemies ?? []).Select(e => new
        {
            target = e.CombatId,
            model = e.ModelId.Entry,
            hp = e.CurrentHp,
            maxHp = e.MaxHp,
            block = e.Block,
            alive = e.IsAlive
        }).ToArray()
    };

    private static FrameSource GetFrameSource(int resetFlags)
    {
        if (cachedSource == null || cachedResetFlags != resetFlags)
        {
            var vocab = Path.Combine(Path.GetDirectoryName(typeof(ReplayDriver).Assembly.Location)!, "vocab");
            cachedSource = new FrameSource(vocab, "v0.114.0");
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
                        workerWriter.WriteLine(JsonSerializer.Serialize(new { type = "done", ok = false, error = ex.Message }));
                    }
                    continue;
                }
                if (cmd != "run") continue;

                string mcr = root.GetProperty("mcr").GetString()!;
                activeOutputPath = root.GetProperty("output").GetString()!;
                activeResetFlags = root.TryGetProperty("resetFlags", out var rf) && rf.ValueKind == JsonValueKind.Number
                    ? rf.GetInt32() : 134216475;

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
                    workerWriter.WriteLine(JsonSerializer.Serialize(new { type = "done", ok = false, error = ex.Message }));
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

    internal static async Task Run(Task setup, CombatReplay replay, SceneTree tree)
    {
        if (IsWorkerMode)
        {
            try
            {
                await RunCore(setup, replay, tree, workerWriter!, workerReader!, activeOutputPath!, activeResetFlags);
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
            var parts = serverAddr.Split(':');
            using var client = new TcpClient(parts[0], int.Parse(parts[1]));
            using var stream = client.GetStream();
            using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
            using var reader = new StreamReader(stream, Encoding.UTF8);
            await RunCore(setup, replay, tree, writer, reader, outputPath, resetFlags);
            tree.Quit(0);
        }
        catch (Exception ex)
        {
            Log.Error("ModelTakeover fatal error: " + ex);
            tree.Quit(1);
        }
    }

    private static async Task RunCore(Task setup, CombatReplay replay, SceneTree tree,
        StreamWriter writer, StreamReader reader, string outputPath, int resetFlags)
    {
        combatWon = false;
        combatEnded = false;
        pendingChoices.Clear();

        await setup;

        var source = GetFrameSource(resetFlags);
        var scanner = new Scanner(source);
        SpireAdvisor.Entry.Loop = scanner;
        scanner.EnsureRunContext();

        var run = RunManager.Instance;
        var player = run.DebugOnlyGetState()!.Players.Single();

        // Wait until first play phase starts so initial hand/hp are ready
        ulong waitStart = Time.GetTicksMsec();
        while (!combatEnded && CombatManager.Instance.IsInProgress &&
               run.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase)
        {
            if (Time.GetTicksMsec() - waitStart > 30000)
                throw new TimeoutException("Timed out waiting for initial PlayPhase");
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }

        int startHp = player.Creature.CurrentHp;
        int maxHp = player.Creature.MaxHp;
        var startPotions = player.PotionSlots.Where(p => p != null).Select(p => p!.Id.Entry).ToList();
        var potionsUsed = new List<string>();
        var turns = new Dictionary<int, TurnLog>();
        TurnLog GetTurn(int t) => turns.TryGetValue(t, out var log) ? log : turns[t] = new TurnLog { Turn = t };

        int step = 0;
        int? prevAction = null;
        int safetyMaxSteps = 250;
        ulong overallStart = Time.GetTicksMsec();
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
            if (Time.GetTicksMsec() - overallStart > 90000)
                throw new TimeoutException("Model takeover timed out after 90s");

            if (await TryHandlePendingChoice())
            {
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

                ulong turnWait = Time.GetTicksMsec();
                bool sentReady = false;
                int phaseOneIdle = 0;
                while (!combatEnded && CombatManager.Instance.IsInProgress &&
                       player.PlayerCombatState?.TurnNumber == currentTurn &&
                       Time.GetTicksMsec() - turnWait < 30000)
                {
                    if (await TryHandlePendingChoice())
                        continue;
                    if (!sentReady &&
                        run.ActionQueueSynchronizer.CombatState == ActionSynchronizerCombatState.EndTurnPhaseOne &&
                        run.ActionExecutor.CurrentlyRunningAction == null &&
                        run.ActionQueueSet.IsEmpty)
                    {
                        if (++phaseOneIdle >= 3)
                        {
                            sentReady = true;
                            run.ActionQueueSet.EnqueueWithoutSynchronizing(new ReadyToBeginEnemyTurnAction(player, null));
                        }
                    }
                    else
                    {
                        phaseOneIdle = 0;
                    }
                    await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
                }
            }

            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }

        ulong endWait = Time.GetTicksMsec();
        while (!combatEnded && Time.GetTicksMsec() - endWait < 2000)
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);

        int finalHp = player.Creature.CurrentHp;
        var finalState = CombatManager.Instance.DebugOnlyGetState();
        if (turns.Count > 0)
        {
            var lastTurn = turns[turns.Keys.Max()];
            lastTurn.EndState ??= SnapshotState(player, finalState);
        }

        var result = new
        {
            status = combatEnded ? "completed" : "aborted",
            victory = combatWon || (finalHp > 0 && combatEnded),
            startHp,
            maxHp,
            finalHp,
            hpLost = startHp - finalHp,
            turnsCount = turns.Count,
            stepsCount = step,
            startPotions,
            potionsUsed,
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

    private static async Task RunShopCore(string savePath, SceneTree tree,
        StreamWriter writer, StreamReader reader, string outputPath, int resetFlags)
    {
        var typeInfo = JsonSerializationUtility.GetTypeInfo<SerializableRun>();
        var save = JsonSerializer.Deserialize(File.ReadAllBytes(savePath), typeInfo)
            ?? throw new InvalidDataException("Invalid shop SerializableRun snapshot");
        var run = RunManager.Instance;
        var runState = RunState.FromSerializable(save);
        await run.SetUpSavedSingleplayer(runState, save);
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
                if (entry is MerchantCardRemovalEntry)
                {
                    // Headless native card removal cannot open UI picker without interactive prompt; mark and stop cleanly
                    stopReason = "原生引擎删牌需选牌交互，已保留已完成前缀";
                    break;
                }
                bool ok = await entry.OnTryPurchaseUnsynchronized(inventory);
                if (!ok)
                {
                    stopReason = $"购买 {itemId} 未成功";
                    break;
                }
                steps.Add(new { verb = (int)Verb.ChooseOption, gold = goldBefore, item = itemId, price });
            }
            else
            {
                stopReason = $"不支持的商店操作 verb={act.Verb}";
                break;
            }
            await tree.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
        }

        var result = new
        {
            status,
            source = "native_worker",
            reason = stopReason,
            finalGold = player.Gold,
            steps
        };
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        File.WriteAllText(outputPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        Log.Info($"ModelTakeover shop completed status={status} steps={steps.Count} gold={player.Gold}");
    }
}
