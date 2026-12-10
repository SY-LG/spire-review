using System.Runtime.CompilerServices;
using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace SpireReview;

[ModInitializer(nameof(Initialize))]
public static partial class Recorder
{
    private sealed record Ticket(long Number, string Segment) { public bool Accepted; public bool CapturedPrepayment; }
    private static readonly ConditionalWeakTable<GameAction, Ticket> tickets = new();
    private static readonly Dictionary<(ulong, uint), Ticket?> choices = new();
    private static RunJournal? writer;
    private static string currentReviewDir = "";
    private static string currentRunId = "";
    private static string segment = "";
    private static long sequence;
    private static long nextTicket;
    private static int combat;

    public static void Initialize()
    {
        var harmony = new Harmony("sylg.spirereview.core");
        try
        {
            try { RitsuSettings.Register(); }
            catch (Exception regErr) { Log.Warn("SpireReview RitsuLib settings registration skipped: " + regErr.Message); }
            harmony.PatchAll(typeof(Recorder).Assembly);
            InstallFrameHooks();
            CombatManager.Instance.CombatBegan += _ => Safe(() => { combat++; Write("combat_began"); });
            CombatManager.Instance.CombatWon += _ => Safe(() => Write("combat_won"));
            CombatManager.Instance.CombatEnded += _ => Safe(() => Write("combat_ended"));
            CombatManager.Instance.PlayerEndedTurn += (player, _) => Safe(() =>
                Write("player_ended_turn", CurrentTicket(), new { player = player.NetId }));
        }
        catch (Exception error)
        {
            harmony.UnpatchAll(harmony.Id);
            Log.Error("SpireReview initialization failed: " + error);
        }
    }

    private static void Safe(Action operation)
    {
        try { operation(); }
        catch (Exception error)
        {
            Log.Error("SpireReview capture error: " + error);
            if (writer == null) return;
            if (error is IOException)
            {
                AbortWriter();
                return;
            }
            try
            {
                Write("decision_gap", CurrentTicket(), new
                {
                    reason = "capture_exception",
                    type = error.GetType().Name,
                    message = error.Message
                });
            }
            catch (Exception writeError)
            {
                Log.Error("SpireReview journal write failed after error: " + writeError);
                AbortWriter();
            }
        }
    }

    private static void AbortWriter()
    {
        var failed = writer;
        writer = null;
        try { failed?.Dispose(); } catch (IOException) { }
    }

    private static void Write(string kind, Ticket? ticket = null, object? data = null)
    {
        if (writer == null || (ticket != null && ticket.Segment != segment)) return;
        var run = RunManager.Instance.DebugOnlyGetState();
        var battle = CombatManager.Instance.DebugOnlyGetState();
        writer.Record(new {
            segment,
            seq = ++sequence, kind, action = ticket?.Number, combat,
            floor = run?.TotalFloor, turn = battle?.RoundNumber, data
        });
    }

    private static Ticket? Find(GameAction? action) =>
        action != null && tickets.TryGetValue(action, out var t) ? t : null;

    private static Ticket? CurrentTicket() => Find(RunManager.Instance.ActionExecutor?.CurrentlyRunningAction);

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.Launch))]
    private static class Launch
    {
        static void Postfix(RunManager __instance, RunState __result, long ____startTime) => Safe(() =>
        {
            writer?.Dispose();
            writer = null;
            currentRunId = "";
            currentReviewDir = "";
            choices.Clear();
            ClearRoomInputs();
            if (PracticeBranch.IsActive || __instance.NetService.Type != NetGameType.Singleplayer || !ReviewConfig.Current.RecordingEnabled) return;
            segment = Guid.NewGuid().ToString("N");
            string directory = System.IO.Path.Combine(ProjectSettings.GlobalizePath(
                UserDataPathProvider.GetProfileScopedBasePath(SaveManager.Instance.CurrentProfileId)), "spire-review");
            Directory.CreateDirectory(directory);
            var character = __result.Players[0].Character.Id.Entry;
            var profile = SaveManager.Instance.CurrentProfileId;
            string runId = RunIdentity(____startTime, character, __result.Rng.StringSeed);
            currentReviewDir = directory;
            currentRunId = runId;
            var header = new {
                schema = 2, runId, historyStartTime = ____startTime, profile,
                mode = __result.GameMode.ToString(), ascension = __result.AscensionLevel,
                custom = __result.IsCustomGame, modifiers = __result.Modifiers.Select(m => m.Id.Entry).ToArray(),
                character, recorder = ReviewConfig.ModVersion, game = typeof(GameAction).Module.ModuleVersionId, modelComparable = false
            };
            string? diagnostic = null;
            if (File.Exists(System.IO.Path.Combine(directory, "diagnostics.enabled")))
            {
                var folder = System.IO.Path.Combine(directory, "diagnostics");
                Directory.CreateDirectory(folder);
                diagnostic = System.IO.Path.Combine(folder, segment + ".jsonl");
            }
            loadedSaves.TryGetValue(__result, out var load);
            writer = new RunJournal(System.IO.Path.Combine(directory, $"{____startTime}-{runId}.review.jsonl"),
                header, load?.Hash, diagnostic);
            if (load?.RewrittenHash is string alias && alias != load.Hash)
                writer.Commit(writer.Cursor, alias);
            sequence = nextTicket = combat = 0;
            Write("segment_started", data: new { segment });
            BeginFrames(character);
            __instance.PlayerChoiceSynchronizer.PlayerChoiceReceived += OnChoice;
        });
    }

    private static void Accept(GameAction action, Ticket t)
    {
        if (t.Accepted) return;
        t.Accepted = true;
        Write("accepted", t, new { queueId = action.Id });
    }

    private static object? View()
    {
        var manager = RunManager.Instance;
        var player = manager.DebugOnlyGetState()?.Players[0];
        var state = player?.PlayerCombatState;
        if (state == null || player == null) return null;
        return new {
            queueEmpty = manager.ActionQueueSet.IsEmpty,
            executing = manager.ActionExecutor.CurrentlyRunningAction?.GetType().Name,
            energy = state.Energy, hp = player.Creature.CurrentHp, block = player.Creature.Block,
            hand = state.Hand.Cards.Select(c => new { card = c.Id.Entry, level = c.CurrentUpgradeLevel,
                instance = NetCombatCard.FromModel(c).CombatCardIndex }).ToArray(),
            enemies = player.Creature.CombatState?.Enemies.Select(e => new {
                target = e.CombatId, model = e.ModelId.Entry, hp = e.CurrentHp, block = e.Block }).ToArray()
        };
    }

    [HarmonyPatch(typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueue))]
    private static class Submit
    {
        static void Prefix(GameAction action) => Safe(() =>
        {
            if (writer == null) return;
            if (action is PickRelicAction pick) { RecordTreasureVote(pick); return; }
            if (action is DiscardPotionGameAction discard) { RecordRoomDiscardPotion(discard); return; }
            var potion = action as UsePotionAction;
            if (action is not (PlayCardAction or EndPlayerTurnAction) && potion?.WasEnqueuedInCombat != true) return;
            var existing = Find(action);
            if (existing != null) { Write("request_reentered", existing); return; }
            var ticket = TicketForSubmission(action);
            tickets.Add(action, ticket);
            var play = action as PlayCardAction;
            if (action is EndPlayerTurnAction) CaptureFrame(ticket, SpireHost.Driver.Verb.EndTurn);
            Write("submitted", ticket, new { type = action.GetType().Name, card = play?.CardModelId.Entry,
                instance = play?.NetCombatCard.CombatCardIndex, target = potion?.TargetId ?? play?.TargetId, slot = potion?.PotionIndex,
                potion = potion?.Player.GetPotionAtSlotIndex((int)potion.PotionIndex)?.Id.Entry, view = View() });
            void Mark(string kind, GameAction a) => Safe(() => Write(kind, ticket, new { queueId = a.Id }));
            action.BeforeExecuted += a => Safe(() => { Accept(a, ticket); Mark("execution_started", a); });
            action.BeforeCancelled += a => Mark("cancelled", a);
            action.BeforePausedForPlayerChoice += a => Mark("paused_for_choice", a);
            action.BeforeReadyToResumeAfterPlayerChoice += a => Mark("resume_queued", a);
            action.BeforeResumedAfterPlayerChoice += a => Mark("resumed", a);
            action.JustBeforeFinished += a => Mark(a.Exception == null ? "execution_returned" : "execution_faulted", a);
        });
    }

    [HarmonyPatch(typeof(ActionQueueSet), nameof(ActionQueueSet.EnqueueWithoutSynchronizing))]
    private static class Queue
    {
        static void Postfix(GameAction gameAction) => Safe(() =>
        {
            if (Find(gameAction) is Ticket t &&
                gameAction.State == MegaCrit.Sts2.Core.Entities.Actions.GameActionState.WaitingForExecution)
                Accept(gameAction, t);
        });
    }

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.OnPlayWrapper))]
    private static class Play
    {
        static void Prefix(CardModel __instance, PlayerChoiceContext choiceContext, bool isAutoPlay) => Safe(() =>
        {
            if (!isAutoPlay && choiceContext is GameActionPlayerChoiceContext { Action: PlayCardAction play }
                && Find(play) is Ticket t && ReferenceEquals(play.NetCombatCard.ToCardModelOrNull(), __instance))
            {
                if (!t.CapturedPrepayment)
                    Write("decision_gap", t, new { input = "PlayCard", reason = "missing_prepayment_frame" });
                Write("play_committed", t);
            }
        });
    }

    [HarmonyPatch(typeof(PlayerChoiceSynchronizer), nameof(PlayerChoiceSynchronizer.ReserveChoiceId))]
    private static class Reserve
    {
        static void Postfix(Player player, uint __result) => Safe(() =>
        {
            if (writer == null || (player.Creature.CombatState == null && SpireAdvisor.Game.SelectionCapture.EnteringPrompt == null)) return;
            var parent = CurrentTicket();
            choices[(player.NetId, __result)] = parent;
            if (SpireAdvisor.Game.SelectionCapture.EnteringPrompt is { } prompt && ReferenceEquals(prompt.Player, player))
                handChoices.AddOrUpdate(prompt, new Reservation(player.NetId, __result));
            Write("choice_reserved", parent, new { choice = __result, player = player.NetId });
            if (CombatManager.Instance.IsInProgress && SpireAdvisor.Game.SelectionCapture.EnteringPrompt is
                { Kind: SpireHost.Driver.CardSelectKind.ChooseACard, GivenCards: { } offered } pick)
                CaptureFrame(parent, SpireHost.Driver.Verb.SelectCard, opening: pick, options: offered.ToArray(), selectionIds: "indexes");
        });
    }

    private static void OnChoice(Player player, uint choice, NetPlayerChoiceResult result) => Safe(() =>
    {
        if (writer == null || (player.Creature.CombatState == null && !choices.ContainsKey((player.NetId, choice)))) return;
        bool reserved = choices.Remove((player.NetId, choice), out var parent);
        bool stableDeck = true;
        if (deckWindows.Remove((player.NetId, choice), out var opened) && result.deckCards != null)
            stableDeck = result.deckCards.All(c => opened.TryGetValue(c.DeckIndex, out var before) &&
                c.DeckIndex < player.Deck.Cards.Count && ReferenceEquals(before, player.Deck.Cards[(int)c.DeckIndex]));
        Write("choice_result", parent, new { stableDeck,
            choice, player = player.NetId, reserved, type = result.type.ToString(),
            combatCards = result.combatCards?.Select(c => c.CombatCardIndex).ToArray(),
            canonicalCards = result.canonicalCards?.Select(c => c.Id.Entry).ToArray(),
            deckCards = result.deckCards?.Select(c => c.DeckIndex).ToArray(),
            mutableCards = result.mutableCards?.Select(c => c.Id?.Entry).ToArray(),
            result.indexes, result.playerId
        });
    });

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.OnEnded))]
    private static class End
    {
        static void Prefix(RunManager __instance, out bool __state) => __state = !__instance.HasRunEnded;
        static void Postfix(bool isVictory, bool __state) => Safe(() =>
        {
            if (!__state || writer == null) return;
            Write("run_ended", data: new { isVictory });
            writer.Commit(writer.Cursor, null);
        });
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.CleanUp))]
    private static class Cleanup
    {
        static void Prefix() => Safe(() =>
        {
            Write("segment_closed");
        });

        // Clear writer and archive context in Postfix so RunManager.CleanUp's internal WriteReplay (on defeat) still archives the final combat .mcr.
        static void Postfix() => Safe(() =>
        {
            writer?.Dispose();
            writer = null;
            currentRunId = "";
            currentReviewDir = "";
            choices.Clear();
            ClearRoomInputs();
        });
    }
}


