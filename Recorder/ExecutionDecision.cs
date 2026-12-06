using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Decisions;
using SpireHost.Driver;
using SpireHost.Driver.Combat;

namespace SpireReviewRecorder;

internal static class ExecutionDecision
{
    internal static Decision Build(Scanner scanner, PlayCardAction play, CardModel card)
    {
        var run = RunManager.Instance;
        var player = play.Player;
        var state = CombatManager.Instance.DebugOnlyGetState();
        if (state == null || player.Creature.CombatState != state || card.Owner != player ||
            !ReferenceEquals(run.ActionExecutor.CurrentlyRunningAction, play) ||
            !ReferenceEquals(play.NetCombatCard.ToCardModelOrNull(), card) ||
            run.ActionQueueSynchronizer.CombatState != ActionSynchronizerCombatState.PlayPhase)
            throw new InvalidDataException("unexpected_execution_context");
        return Enumerate(scanner, player, state, null);
    }

    internal static Decision Build(Scanner scanner, PotionModel potion, int slot)
    {
        var run = RunManager.Instance;
        var player = potion.Owner;
        var state = CombatManager.Instance.DebugOnlyGetState();
        if (state == null || player?.Creature.CombatState != state ||
            run.ActionExecutor.CurrentlyRunningAction is not UsePotionAction use || use.Player != player ||
            use.PotionIndex != slot || !ReferenceEquals(player.GetPotionAtSlotIndex(slot), potion))
            throw new InvalidDataException("unexpected_potion_context");
        return Enumerate(scanner, player, state, potion);
    }

    private static Decision Enumerate(Scanner scanner, MegaCrit.Sts2.Core.Entities.Players.Player player,
        CombatState state, PotionModel? potion)
    {
        var info = new CombatContext();
        var decision = new Decision().Reset(DecisionKind.Combat, null, context: info);
        CombatDecision.EnumerateState(RunManager.Instance, player, info, decision, state, NotReady.Ready, potion);
        decision.Episode = scanner.EnsureRunContext() ?? throw new InvalidDataException("missing_run_context");
        decision.Seal(allowAbandon: false);
        return decision;
    }
}
