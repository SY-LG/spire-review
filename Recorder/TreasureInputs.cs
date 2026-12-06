using HarmonyLib;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Runs;
using SpireHost.Driver;

namespace SpireReviewRecorder;

public static partial class Recorder
{
    [HarmonyPatch(typeof(NTreasureRoom), "OpenChest")]
    private static class ChestOpened
    {
        static void Prefix(NTreasureRoom __instance)
        {
            if (StartRoom(DecisionKind.Treasure, Verb.OpenChest) is Ticket ticket)
                roomOptions[__instance._room] = ticket;
        }
    }

    // Normal chest rewards have resolved before the optional extra reward screen opens.
    [HarmonyPatch(typeof(TreasureRoom), nameof(TreasureRoom.DoExtraRewardsIfNeeded))]
    private static class ChestRewards
    {
        static void Prefix(TreasureRoom __instance)
        {
            if (roomOptions.Remove(__instance, out var ticket)) FinishRoom(ticket, true);
        }
    }

    private static void RecordTreasureVote(PickRelicAction action)
    {
        var sync = RunManager.Instance.TreasureRoomRelicSynchronizer;
        var relics = sync.CurrentRelics;
        var index = action._relicIndex;
        if (relics == null || (index is int i && (uint)i >= relics.Count)) return;
        var relic = index is int slot ? relics[slot] : null;
        var ticket = StartRoom(DecisionKind.Treasure, index.HasValue ? Verb.ChooseOption : Verb.Skip, relic, index);
        if (ticket == null) return;
        bool valid = false;
        action.BeforeExecuted += _ => Safe(() =>
        {
            valid = ReferenceEquals(sync.CurrentRelics, relics) && sync._currentRound == action._roundIndex
                && !sync._singleplayerSkipped && (index is not int n ||
                    ((uint)n < relics.Count && ReferenceEquals(relics[n], relic)));
        });
        action.BeforeCancelled += _ => Safe(() => Write("cancelled", ticket));
        action.JustBeforeFinished += a => Safe(() =>
        {
            if (a.Exception != null) Write("room_faulted", ticket);
            else FinishRoom(ticket, valid && (index.HasValue ? sync._currentRound > action._roundIndex
                : sync._singleplayerSkipped));
        });
    }

    // A solo skip also calls the generic reward exit inside this button handler.
    [ThreadStatic] private static int treasureExitDepth;

    [HarmonyPatch(typeof(NTreasureRoom), "OnProceedButtonReleased")]
    private static class TreasureExit
    {
        static void Prefix(NTreasureRoom __instance, out Ticket? __state)
        {
            treasureExitDepth++;
            __state = __instance.ProceedButton.IsSkip ? null : StartRoom(DecisionKind.Treasure, Verb.Proceed);
        }

        static void Postfix(Ticket? __state)
        {
            if (__state != null) FinishRoom(__state, NMapScreen.Instance is { IsOpen: true, IsTravelEnabled: true });
        }

        static void Finalizer() => treasureExitDepth--;
    }
}
