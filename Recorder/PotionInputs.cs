using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using SpireHost.Driver;

namespace SpireReviewRecorder;

public static partial class Recorder
{
    [HarmonyPatch(typeof(PotionModel), nameof(PotionModel.OnUseWrapper))]
    private static class PotionUsed
    {
        static void Prefix(PotionModel __instance, PlayerChoiceContext choiceContext, Creature? target) => Safe(() =>
        {
            if (choiceContext is GameActionPlayerChoiceContext { Action: UsePotionAction use } &&
                Find(use) is Ticket ticket)
            {
                CaptureFrame(ticket, SpireHost.Driver.Verb.UsePotion, target: target?.CombatId, potionSlot: (int)use.PotionIndex, usingPotion: __instance);
                Write("potion_committed", ticket, new { potion = __instance.Id.Entry, slot = use.PotionIndex, target = target?.CombatId });
            }
        });
    }
}
