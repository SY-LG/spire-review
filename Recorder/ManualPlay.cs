using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;

namespace SpireReviewRecorder;

public static partial class Recorder
{
    private sealed record Attempt(CardModel Card, uint? Target, Ticket Ticket, Attempt? Previous);
    [ThreadStatic] private static Attempt? currentAttempt;

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.TryManualPlay))]
    private static class ManualPlay
    {
        static void Prefix(CardModel __instance, Creature? target, out Attempt? __state)
        {
            Attempt? attempt = null;
            Safe(() =>
            {
                if (writer == null) return;
                var t = new Ticket(++nextTicket, segment);
                attempt = new Attempt(__instance, target?.CombatId, t, currentAttempt);
                currentAttempt = attempt;
                CaptureFrame(t, SpireHost.Driver.Verb.PlayCard, __instance, target?.CombatId);
                Write("manual_attempt", t, new { card = __instance.Id.Entry, instance = NetCombatCard.FromModel(__instance).CombatCardIndex,
                    target = target?.CombatId, view = View() });
            });
            __state = attempt;
        }

        static void Postfix(bool __result, Attempt? __state)
        {
            if (!__result && __state != null) Safe(() => Write("input_rejected", __state.Ticket));
        }

        static void Finalizer(Attempt? __state)
        {
            if (__state != null) currentAttempt = __state.Previous;
        }
    }

    private static Ticket TicketForSubmission(GameAction action)
    {
        if (action is PlayCardAction p && currentAttempt is { } a && p.TargetId == a.Target &&
            ReferenceEquals(p.NetCombatCard.ToCardModelOrNull(), a.Card)) return a.Ticket;
        return new Ticket(++nextTicket, segment);
    }
}
