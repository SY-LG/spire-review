using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace SpireReviewRecorder;

public static partial class Recorder
{
    // Read the visibility decisions already made by the game. Calling arbitrary card filters
    // a second time would execute other mods' code and can return a different result.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> seenHandWindows = new();

    [HarmonyPatch(typeof(NPlayerHand), "UpdateSelectModeCardVisibility")]
    private static class HandOptions
    {
        static void Postfix(NPlayerHand __instance, CardSelectorPrefs ____prefs) => Safe(() =>
        {
            if (writer == null || __instance.PeekButton.IsPeeking) return;
            var window = __instance._selectionCompletionSource;
            if (window == null || !seenHandWindows.TryAdd(window, new object())) return;
            var opening = SpireAdvisor.Game.SelectionCapture.EnteringPrompt;
            Reservation? reservation = null;
            if (opening != null) handChoices.TryGetValue(opening, out reservation);
            var cards = __instance.ActiveHolders.Select(h => h.CardNode?.Model).OfType<MegaCrit.Sts2.Core.Models.CardModel>().ToArray();
            CaptureFrame(CurrentTicket(), SpireHost.Driver.Verb.SelectCard, opening: opening, options: cards);
            var options = cards.Select(c => new {
                    card = c!.Id.Entry, instance = NetCombatCard.FromModel(c).CombatCardIndex
                }).ToArray();
            Write("visible_hand_options", CurrentTicket(), new {
                choice = reservation?.Choice, player = reservation?.Player, prompt = opening?.Serial,
                min = ____prefs.MinSelect, max = ____prefs.MaxSelect, cancelable = ____prefs.Cancelable, options
            });
        });
    }
}
