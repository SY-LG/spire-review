using HarmonyLib;
using MegaCrit.Sts2.Core.CardSelection;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Nodes.Combat;

namespace SpireReviewRecorder;

public static partial class Recorder
{
    // Read the visibility decisions already made by the game. Calling arbitrary card filters
    // a second time would execute other mods' code and can return a different result.
    [HarmonyPatch(typeof(NPlayerHand), "UpdateSelectModeCardVisibility")]
    private static class HandOptions
    {
        static void Postfix(NPlayerHand __instance, CardSelectorPrefs ____prefs) => Safe(() =>
        {
            if (writer == null || __instance.PeekButton.IsPeeking) return;
            var options = __instance.ActiveHolders.Select(h => h.CardNode?.Model)
                .Where(c => c != null).Select(c => new {
                    card = c!.Id.Entry, instance = NetCombatCard.FromModel(c).CombatCardIndex
                }).ToArray();
            Write("visible_hand_options", CurrentTicket(), new {
                min = ____prefs.MinSelect, max = ____prefs.MaxSelect, cancelable = ____prefs.Cancelable, options
            });
        });
    }
}
