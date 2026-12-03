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
    private const string EncoderCommit = "7987115759ca4101ef9a0427f32696be8fe89615";
    private static FrameSource? frames;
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

    private static void BeginFrames()
    {
        SpireAdvisor.Entry.Loop = null;
        frameStep = 0;
        try
        {
            if (hookError != null) throw new InvalidOperationException(hookError);
            string dir = Path.GetDirectoryName(typeof(Recorder).Assembly.Location)!;
            frames ??= new FrameSource(Path.Combine(dir, "vocab"), ReleaseInfoManager.Instance?.ReleaseInfo?.Version ?? "");
            frames.SetResetFlags(134216475);
            var scanner = new Scanner(frames);
            SpireAdvisor.Entry.Loop = scanner;
            scanner.EnsureRunContext();
            Write("observation_format", data: new { encoder = EncoderCommit, roomDecisions = true, schema = SchemaV1.Version,
                resetFlags = frames.EffectiveResetFlags, vocabHash = frames.VocabHash,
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
            if (verb == Verb.SelectCard && (ordinal < 0 || row.source != ordinal)) continue;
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

    private static void CaptureFrame(Ticket? ticket, Verb verb, CardModel? card = null, uint? target = null,
        SelectionPrompt? opening = null, CardModel[]? options = null, RoomInput? room = null, string? selectionIds = null)
    {
        if (writer == null) return;
        uint? choice = null;
        try
        {
            var scanner = SpireAdvisor.Entry.Loop;
            if (scanner == null || frames == null) throw new InvalidOperationException("encoder_unavailable");
            bool hand = options != null;
            if (hand && opening == null) throw new InvalidOperationException("missing_opening_prompt");
            if (opening != null && handChoices.TryGetValue(opening, out var reservation) &&
                choices.TryGetValue((reservation.Player, reservation.Choice), out var parent))
            {
                choice = reservation.Choice;
                ticket = parent;
            }
            var scan = scanner.Scan(opening, options);
            if (scan.State is not (ScanState.Ask or ScanState.Auto))
                throw new InvalidOperationException(scan.Note.Length == 0 ? scan.State.ToString() : scan.Note);
            var d = scan.Decision;
            if (d.Kind != (room?.Kind ?? (hand ? DecisionKind.CardSelect : DecisionKind.Combat)))
                throw new InvalidOperationException("unexpected_decision_" + d.Kind);
            var rows = d.Actions.Select((a, i) => new ActionRow(i, a.Verb, a.Seat, a.Source.Kind.ToString(),
                a.Source.Index, a.Target.Index, a.Aux, (int)a.Flags,
                room == null && selectionIds == null && a.Source.Kind == RefKind.Card ? NetCombatCard.FromModel(a.Source.Card).CombatCardIndex : null,
                a.Target.Kind == RefKind.Creature ? a.Target.Creature.CombatId : null, room == null ? null : RoomLabel(a), (a.Source.Object as MegaCrit.Sts2.Core.Entities.Merchant.MerchantEntry)?.Cost)).ToArray();
            uint? instance = card == null ? null : NetCombatCard.FromModel(card).CombatCardIndex;
            int? inputIndex = hand ? null : MatchRow(rows, verb, instance, target, -1);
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
            var stats = frames.Encoder.Stats;
            var overflows = stats.Overflows;
            var orderErrors = stats.ActionOrderViolations;
            int step = ++frameStep;
            byte[] bytes = frames.Encode(d, scanner.Episode, step, 0);
            if (overflows != stats.Overflows || orderErrors != stats.ActionOrderViolations)
                throw new InvalidDataException("encoder_overflow_or_action_order");
            ValidateFrame(bytes, rows, frames.VocabHash, unchecked((uint)frames.CatalogHash));
            Write("decision_frame", ticket, new { step, choice, prompt = scan.Selection?.Prompt.Serial,
                uiOnly = scan.UiOnly, autoIndex = scan.AutoIndex, kind = d.Kind.ToString(), input = verb.ToString(),
                roomView = (room != null || selectionIds != null) ? RoomView() : null,
                instance, target, rows, bytes, inputIndex, candidates, roomInput = room != null || selectionIds != null, selectionIds,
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
