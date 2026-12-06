using HarmonyLib;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Models;
using System.Runtime.CompilerServices;
using MegaCrit.Sts2.Core.Nodes.Combat;
using SpireAdvisor.Advisor;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using SpireHost.Driver;
using SpireHost.Obs.Schema;

namespace SpireReviewRecorder;

public static partial class Recorder
{
    private const string EncoderCommit = "7dbeca68faed29c100c9895422b6f6b3d2c0b118";
    // PublicInputsV2 with the Calc3 truth flags.
    private const int Calc3ResetFlags = 16775963;
    private const int Calc6r4ResetFlags = 134216475;
    private static FrameSource? frames;
    private static FrameSource? calc6Frames;
    private static FrameSource? releaseFrames;

    internal static int? ExtraReleaseFlags(string character) => character switch
    {
        "SILENT" => 795,
        "DEFECT" => 6939,
        _ => null
    };
    private sealed record Observation(int resetFlags, byte[]? bytes, string? error, long elapsedUs);
    private static string? hookError;
    private static int frameStep;
    private sealed record Reservation(ulong Player, uint Choice);
    private static readonly ConditionalWeakTable<SelectionPrompt, Reservation> handChoices = new();

    private static void InstallFrameHooks()
    {
        try
        {
            var h = new Harmony("sylg.spirereview.observation");
            SelectionCapture.Install(h);
            IntentTracker.Install(h);
            DrawKnowledgeTracker.Install(h);
            if (SelectionCapture.PatchCount != 15) hookError = "selection_hooks_incomplete";
        }
        catch (Exception e) { hookError = e.Message; }
    }

    private static void BeginFrames(string character)
    {
        SpireAdvisor.Entry.Loop = null;
        frameStep = 0;
        try
        {
            if (hookError != null) throw new InvalidOperationException(hookError);
            string dir = Path.GetDirectoryName(typeof(Recorder).Assembly.Location)!;
            frames ??= new FrameSource(Path.Combine(dir, "vocab"), ReleaseInfoManager.Instance?.ReleaseInfo?.Version ?? "");
            frames.SetResetFlags(Calc3ResetFlags);
            calc6Frames ??= new FrameSource(Path.Combine(dir, "vocab"), ReleaseInfoManager.Instance?.ReleaseInfo?.Version ?? "");
            calc6Frames.SetResetFlags(Calc6r4ResetFlags);
            var profiles = new List<int> { frames.EffectiveResetFlags, calc6Frames.EffectiveResetFlags };
            if (ExtraReleaseFlags(character) is int releaseFlags)
            {
                releaseFrames ??= new FrameSource(Path.Combine(dir, "vocab"), ReleaseInfoManager.Instance?.ReleaseInfo?.Version ?? "");
                releaseFrames.SetResetFlags(releaseFlags);
                profiles.Add(releaseFrames.EffectiveResetFlags);
            }
            else releaseFrames = null;
            var scanner = new Scanner(frames);
            SpireAdvisor.Entry.Loop = scanner;
            scanner.EnsureRunContext();
            Write("observation_format", data: new { encoder = EncoderCommit, roomDecisions = true, schema = SchemaV1.Version,
                profiles, vocabHash = frames.VocabHash,
                catalogHash = unchecked((uint)frames.CatalogHash), frames.VersionWarning });
        }
        catch (Exception e)
        {
            SpireAdvisor.Entry.Loop = null;
            Write("observation_unavailable", data: new { reason = e.Message });
        }
    }

    // NetCombatCard identifies the physical hand card for the lifetime of this combat.
    // A selection row, in contrast, may represent a public class of equivalent cards.
    internal sealed record ActionRow(int index, Verb verb, int seat, string kind, int source,
        int targetOrdinal, int aux, int flags, uint? instance, uint? targetId, string? label = null, int? price = null);

    internal static int? MatchRow(IEnumerable<ActionRow> rows, Verb verb, uint? instance, uint? target, int ordinal)
    {
        int? found = null;
        foreach (var row in rows)
        {
            if (row.verb != verb || row.targetId != target) continue;
            if (verb == Verb.PlayCard && (!instance.HasValue || row.instance != instance)) continue;
            if (verb is Verb.SelectCard or Verb.UsePotion && (ordinal < 0 || row.source != ordinal)) continue;
            if (found.HasValue) return null;
            found = row.index;
        }
        return found;
    }

    internal static void ValidateFrame(byte[] bytes, ActionRow[] rows, uint vocab, uint catalog)
    {
        int Word(int i) => BitConverter.ToInt32(bytes, checked(i * 4));
        if (Word(Hd.Magic) != SchemaV1.FrameMagic || Word(Hd.SchemaVersion) != SchemaV1.Version ||
            Word(Hd.FrameBytes) != bytes.Length || Word(Hd.NActions) != rows.Length ||
            unchecked((uint)Word(Hd.VocabHash)) != vocab || unchecked((uint)Word(Hd.CatalogHash)) != catalog)
            throw new InvalidDataException("frame_header_mismatch");
        int dir = SchemaV1.DirOffsetWords + T.Actions * SchemaV1.DirStride;
        int stride = Word(dir + 2);
        int offset = Word(dir + 3);
        if (Word(dir) != T.Actions || Word(dir + 1) != rows.Length || stride != SchemaV1.NCols[T.Actions] ||
            offset < 0 || offset % 4 != 0 || offset + (long)rows.Length * stride * 4 > bytes.Length)
            throw new InvalidDataException("action_table_mismatch");
        foreach (var row in rows)
        {
            int i = offset / 4 + row.index * stride;
            if (Word(i + ActionC.Verb) != (int)row.verb || Word(i + ActionC.Seat) != row.seat)
                throw new InvalidDataException("action_row_mismatch");
        }
    }

    private static ReadOnlySpan<byte> ActionTable(byte[] bytes, int count)
    {
        int entry = SchemaV1.DirOffsetWords + T.Actions * SchemaV1.DirStride;
        int offset = BitConverter.ToInt32(bytes, (entry + 3) * sizeof(int));
        return bytes.AsSpan(offset, count * SchemaV1.NCols[T.Actions] * sizeof(int));
    }

    private static Observation EncodeObservation(FrameSource source, Decision d, int episode, int step, ActionRow[] rows)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var stats = source.Encoder.Stats;
            var before = (stats.Overflows, stats.ActionOrderViolations, stats.UnmappedActionRefs);
            byte[] bytes = source.Encode(d, episode, step, 0);
            if (before != (stats.Overflows, stats.ActionOrderViolations, stats.UnmappedActionRefs))
                throw new InvalidDataException("encoder_overflow_order_or_unmapped_action");
            ValidateFrame(bytes, rows, source.VocabHash, unchecked((uint)source.CatalogHash));
            return new(source.EffectiveResetFlags, bytes, null, timer.Elapsed.Ticks / 10);
        }
        catch (Exception e)
        {
            return new(source.EffectiveResetFlags, null, e.Message, timer.Elapsed.Ticks / 10);
        }
    }

    private static void CaptureFrame(Ticket? ticket, Verb verb, CardModel? card = null, uint? target = null,
        SelectionPrompt? opening = null, CardModel[]? options = null, RoomInput? room = null, string? selectionIds = null, MegaCrit.Sts2.Core.GameActions.PlayCardAction? executing = null, int? potionSlot = null, PotionModel? usingPotion = null)
    {
        if (writer == null) return;
        uint? choice = null;
        try
        {
            var scanner = SpireAdvisor.Entry.Loop;
            if (scanner == null || frames == null || calc6Frames == null) throw new InvalidOperationException("encoder_unavailable");
            bool hand = options != null;
            if (hand && opening == null) throw new InvalidOperationException("missing_opening_prompt");
            if (opening != null && handChoices.TryGetValue(opening, out var reservation) &&
                choices.TryGetValue((reservation.Player, reservation.Choice), out var parent))
            {
                choice = reservation.Choice;
                ticket = parent;
            }
            ScanResult scan;
            if (usingPotion != null)
                scan = new ScanResult { State = ScanState.Ask, Decision = ExecutionDecision.Build(scanner, usingPotion, potionSlot!.Value) };
            else if (executing != null)
                scan = new ScanResult { State = ScanState.Ask, Decision = ExecutionDecision.Build(scanner, executing, card!) };
            else if (opening?.Kind == CardSelectKind.ChooseACard && hand && MegaCrit.Sts2.Core.Combat.CombatManager.Instance.IsInProgress)
            {
                var ctx = scanner.EnsureRunContext()!;
                var builder = new CardSelectBuilder(opening, ctx, frames.ClassProvider, 0, options);
                var decision = new Decision();
                builder.Build(decision, Array.Empty<CardModel>(), 0);
                decision.Episode = ctx;
                decision.Seal(allowAbandon: false);
                scan = new ScanResult { State = ScanState.Ask, Selection = builder, Decision = decision };
            }
            else scan = scanner.Scan(opening, options);
            if (scan.State is not (ScanState.Ask or ScanState.Auto))
                throw new InvalidOperationException(scan.Note.Length == 0 ? scan.State.ToString() : scan.Note);
            var d = scan.Decision;
            if (d.Kind != (room?.Kind ?? (hand ? DecisionKind.CardSelect : DecisionKind.Combat)))
                throw new InvalidOperationException("unexpected_decision_" + d.Kind);
            var rows = d.Actions.Select((a, i) => new ActionRow(i, a.Verb, a.Seat, a.Source.Kind.ToString(),
                a.Source.Index, a.Target.Index, a.Aux, (int)a.Flags,
                room == null && selectionIds == null && a.Source.Kind == RefKind.Card ? NetCombatCard.FromModel(a.Source.Card).CombatCardIndex : null,
                a.Target.Kind == RefKind.Creature ? a.Target.Creature.CombatId : null, a.Source.Kind == RefKind.PotionSlot && a.Source.Object is MegaCrit.Sts2.Core.Entities.Players.Player owner
                    ? owner.GetPotionAtSlotIndex(a.Source.Index)?.Id.Entry : room == null ? null : RoomLabel(a), (a.Source.Object as MegaCrit.Sts2.Core.Entities.Merchant.MerchantEntry)?.Cost)).ToArray();
            uint? instance = card == null ? null : NetCombatCard.FromModel(card).CombatCardIndex;
            int? inputIndex = hand ? null : MatchRow(rows, verb, instance, target, potionSlot ?? -1);
            if (room != null) inputIndex = room.Match(d);
            int CandidateId(CardModel c)
            {
                if (selectionIds == "deckCards") return checked((int)NetDeckCard.FromModel(c).DeckIndex);
                if (selectionIds != "indexes") return checked((int)NetCombatCard.FromModel(c).CombatCardIndex);
                var original = opening!.GivenCards ?? opening.GivenResults?.Select(r => r.Card).ToArray();
                if (original == null) throw new InvalidDataException("missing_original_candidates");
                var indices = Enumerable.Range(0, original.Count).Where(i => ReferenceEquals(original[i], c)).ToArray();
                return indices.Length == 1 ? indices[0] : throw new InvalidDataException("ambiguous_candidate_index");
            }
            var candidates = options?.Select(c => new { card = c.Id.Entry, instance = CandidateId(c),
                row = MatchRow(rows, Verb.SelectCard, null, null, scan.Selection!.OrdinalOf(c)) }).ToArray();
            int step = ++frameStep;
            var legacy = EncodeObservation(frames, d, scanner.Episode, step, rows);
            var latest = EncodeObservation(calc6Frames, d, scanner.Episode, step, rows);
            if (legacy.bytes != null && latest.bytes != null &&
                !ActionTable(legacy.bytes, rows.Length).SequenceEqual(ActionTable(latest.bytes, rows.Length)))
                throw new InvalidDataException("profile_action_table_mismatch");
            var observations = new List<Observation> { legacy, latest };
            if (releaseFrames != null)
            {
                var release = EncodeObservation(releaseFrames, d, scanner.Episode, step, rows);
                var reference = legacy.bytes ?? latest.bytes;
                if (release.bytes != null && reference != null &&
                    !ActionTable(reference, rows.Length).SequenceEqual(ActionTable(release.bytes, rows.Length)))
                    release = release with { bytes = null, error = "release_profile_action_table_mismatch" };
                observations.Add(release);
            }
            Write("decision_frame", ticket, new { step, choice, prompt = scan.Selection?.Prompt.Serial,
                capturePoint = usingPotion != null ? "before_potion_use" : executing == null ? null : "before_payment", executionView = executing != null || usingPotion != null ? View() : null,
                uiOnly = scan.UiOnly, autoIndex = scan.AutoIndex, kind = d.Kind.ToString(), input = verb.ToString(),
                roomView = (room != null || selectionIds != null) ? RoomView() : null,
                instance, target, rows, observations, inputIndex, candidates, roomInput = room != null || (selectionIds != null && !MegaCrit.Sts2.Core.Combat.CombatManager.Instance.IsInProgress), selectionIds,
                singleOffer = opening?.Kind == CardSelectKind.ChooseACard, skipAllowed = opening?.CanSkip,
                minSelect = scan.Selection?.Context.MinSelect, maxSelect = scan.Selection?.Context.MaxSelect,
                status = hand ? (choice.HasValue ? "awaiting_result" : "unlinked_choice") : inputIndex.HasValue ? "matched_input" : "unmatched_input" });
        }
        catch (Exception e)
        {
            Write("decision_gap", ticket, new { choice, input = verb.ToString(), reason = e.Message });
        }
    }

}
