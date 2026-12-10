using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Nodes.Debug.Multiplayer;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace SpireReviewReplayProbe;

[ModInitializer(nameof(Initialize))]
[HarmonyPatch(typeof(NMultiplayerTest), "RunReplay")]
public static class ReplayDriver
{
    public static void Initialize()
    {
        string? sandbox = System.Environment.GetEnvironmentVariable("SPIRE_REVIEW_REPLAY_USERDIR");
        if (string.IsNullOrEmpty(sandbox) ||
            !string.Equals(Path.GetFullPath(sandbox), Path.GetFullPath(OS.GetUserDataDir()),
                StringComparison.OrdinalIgnoreCase))
            return;

        MegaCrit.Sts2.Core.Assets.PreloadManager.Enabled = false;
        CombatManager.Instance.CombatEnded += _ =>
        {
            var player = RunManager.Instance.DebugOnlyGetState()?.Players.SingleOrDefault();
            if (player != null)
                Log.Info($"ReplayProbe combat-ended hp={player.Creature.CurrentHp}");
        };
        var harmony = new Harmony("sylg.spirereview.replayprobe");
        harmony.CreateClassProcessor(typeof(ReplayDriver)).Patch();
        harmony.CreateClassProcessor(typeof(SuppressFtueSeenPatch)).Patch();
        harmony.CreateClassProcessor(typeof(SuppressPopupSeenPatch)).Patch();
        if (ModelTakeover.IsActive)
            ModelTakeover.Install(harmony);
        else
            ExecutionFrames.Install(harmony);
    }

    // Let the native loader initialize the room, RNG, synchronizers and checksum tracker.
    static void Prefix(CombatReplay replay, out List<CombatReplayEvent> __state)
    {
        if (replay.serializableRun.Players.Count != 1)
            throw new NotSupportedException("ReplayProbe requires a single-player recording.");
        __state = replay.events;
        replay.events = new();
    }

    static void Postfix(CombatReplay replay, SceneTree sceneTree, List<CombatReplayEvent> __state,
        ref Task __result) => __result = ModelTakeover.IsActive
            ? ModelTakeover.Run(__result, replay, __state, sceneTree)
            : Play(__result, replay, __state, sceneTree);

    static async Task Play(Task setup, CombatReplay replay, List<CombatReplayEvent> events, SceneTree tree)
    {
        try { await setup; }
        finally { replay.events = events; }

        var run = RunManager.Instance;
        var player = run.DebugOnlyGetState()!.Players.Single();
        int expectedTurn = player.PlayerCombatState!.TurnNumber;
        Log.Info($"ReplayProbe events={events.Count} checksums={replay.checksumData.Count} first={replay.nextChecksumId}");
        foreach (var entry in events)
        {
            switch (entry.eventType)
            {
                case CombatReplayEventType.GameAction:
                    var action = entry.action!.ToGameAction(player);
                    if (action.ActionType == GameActionType.CombatPlayPhaseOnly)
                    {
                        ulong start = Time.GetTicksMsec();
                        while (player.PlayerCombatState?.TurnNumber != expectedTurn ||
                               run.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase)
                        {
                            if (!CombatManager.Instance.IsInProgress || Time.GetTicksMsec() - start > 30000)
                                throw new InvalidOperationException($"Replay did not reach player turn {expectedTurn} for {action}.");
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
                default:
                    throw new NotSupportedException($"Unknown replay event {entry.eventType}");
            }
        }
        Log.Info("ReplayProbe submitted the final event");
    }
}

[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SeenFtue))]
internal static class SuppressFtueSeenPatch
{
    static bool Prefix(ref bool __result)
    {
        __result = true;
        return false;
    }
}

[HarmonyPatch(typeof(SaveManager), nameof(SaveManager.SeenPopup))]
internal static class SuppressPopupSeenPatch
{
    static bool Prefix(ref bool __result)
    {
        __result = true;
        return false;
    }
}
