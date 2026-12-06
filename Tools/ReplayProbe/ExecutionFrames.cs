using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Advisor;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using SpireHost.Driver;
using SpireHost.Driver.Combat;
using SpireHost.Obs.Schema;

namespace SpireReviewReplayProbe;

internal static class ExecutionFrames
{
    private const int ResetFlags = 134216475;
    private static string? output;
    private static FrameSource? source;
    private static int step;

    internal static void Install(Harmony harmony)
    {
        output = System.Environment.GetEnvironmentVariable("SPIRE_REVIEW_EXECUTION_FRAMES");
        if (string.IsNullOrEmpty(output)) return;
        DrawKnowledgeTracker.Install(harmony);
        IntentTracker.Install(harmony);
        harmony.CreateClassProcessor(typeof(Setup)).Patch();
        harmony.CreateClassProcessor(typeof(Spend)).Patch();
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.SetUpReplay))]
    private static class Setup
    {
        static void Postfix()
        {
            var vocab = Path.Combine(Path.GetDirectoryName(typeof(ReplayDriver).Assembly.Location)!, "vocab");
            source = new FrameSource(vocab, "v0.114.0");
            source.SetResetFlags(ResetFlags);
            SpireAdvisor.Entry.Loop = new Scanner(source);
            SpireAdvisor.Entry.Loop.EnsureRunContext();
        }
    }

    [HarmonyPatch(typeof(CardModel), nameof(CardModel.SpendResources))]
    private static class Spend
    {
        static void Prefix(CardModel __instance)
        {
            var run = RunManager.Instance;
            if (run.ActionExecutor.CurrentlyRunningAction is not PlayCardAction play ||
                !ReferenceEquals(play.NetCombatCard.ToCardModelOrNull(), __instance)) return;
            object record;
            int sequence = ++step;
            try { record = Capture(play, __instance, sequence); }
            catch (Exception ex) { record = new { sequence, card = __instance.Id.Entry, error = ex.Message }; }
            File.AppendAllText(output!, JsonSerializer.Serialize(record) + "\n");
        }
    }

    private static object Capture(PlayCardAction play, CardModel card, int sequence)
    {
        var player = play.Player;
        var state = CombatManager.Instance.DebugOnlyGetState()!;
        var scanner = SpireAdvisor.Entry.Loop!;
        var decision = SpireReviewRecorder.ExecutionDecision.Build(scanner, play, card);
        var info = (CombatContext)decision.Context!;
        var rows = decision.Actions.Select((a, index) => new {
            index, verb = (int)a.Verb, slot = a.Source.Index,
            instance = a.Source.Kind == RefKind.Card ? (uint?)NetCombatCard.FromModel(a.Source.Card).CombatCardIndex : null,
            target = a.Target.Kind == RefKind.Creature ? a.Target.Creature.CombatId : null
        }).ToArray();
        uint instance = play.NetCombatCard.CombatCardIndex;
        var selected = rows.Single(a => a.verb == (int)Verb.PlayCard && a.instance == instance && a.target == play.TargetId);
        var stats = source!.Encoder.Stats;
        var before = (stats.Overflows, stats.ActionOrderViolations, stats.UnmappedActionRefs);
        byte[] frame = source.Encode(decision, scanner.Episode, sequence, 0);
        if (source.EffectiveResetFlags != ResetFlags || before != (stats.Overflows, stats.ActionOrderViolations, stats.UnmappedActionRefs))
            throw new InvalidDataException("incompatible_or_incomplete_frame");
        int Word(int i) => BitConverter.ToInt32(frame, i * sizeof(int));
        int Cell(int table, int row, int col)
        {
            int dir = SchemaV1.DirOffsetWords + table * SchemaV1.DirStride;
            if (row < 0 || row >= Word(dir + 1)) throw new InvalidDataException("invalid_entity_reference");
            return Word(Word(dir + 3) / sizeof(int) + row * Word(dir + 2) + col);
        }
        if (Word(Hd.NActions) != rows.Length) throw new InvalidDataException("action_count_mismatch");
        foreach (var row in rows)
        {
            if (Cell(T.Actions, row.index, ActionC.Verb) != row.verb) throw new InvalidDataException("verb_mismatch");
            if (row.verb != (int)Verb.PlayCard) continue;
            int src = Cell(T.Actions, row.index, ActionC.SrcRow);
            int target = Cell(T.Actions, row.index, ActionC.TgtRow);
            if (Cell(T.Actions, row.index, ActionC.SrcTable) != T.Cards ||
                Cell(T.Cards, src, CardC.Zone) != Zone.Hand || Cell(T.Cards, src, CardC.Pos) != row.slot ||
                (target == -1 ? null : info.Creatures[target].CombatId) != row.target)
                throw new InvalidDataException("encoded_card_or_target_mismatch");
        }
        var pcs = player.PlayerCombatState!;
        return new { sequence, turn = pcs.TurnNumber, card = card.Id.Entry, instance, target = play.TargetId,
            energy = pcs.Energy, hp = player.Creature.CurrentHp, block = player.Creature.Block,
            hand = pcs.Hand.Cards.Select(c => new { card = c.Id.Entry, instance = NetCombatCard.FromModel(c).CombatCardIndex, level = c.CurrentUpgradeLevel }),
            enemies = state.Enemies.Select(e => new { target = e.CombatId, model = e.ModelId.Entry, hp = e.CurrentHp, block = e.Block }),
            rows, inputIndex = selected.index, resetFlags = ResetFlags, frame };
    }
}
