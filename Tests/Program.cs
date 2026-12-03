using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using HarmonyLib;
using SpireReviewRecorder;

internal class Program
{
    static void Main(string[] args)
    {
        var directory = Path.GetFullPath(args[0]);
        AssemblyLoadContext.Default.Resolving += (context, name) => {
            var file = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
        };
        JournalTest.Verify();
        VerifyFrameMatching();
        Verify();
    }

    static void VerifyFrameMatching()
    {
        var play = SpireHost.Driver.Verb.PlayCard;
        var select = SpireHost.Driver.Verb.SelectCard;
        var end = SpireHost.Driver.Verb.EndTurn;
        Recorder.ActionRow Row(int index, SpireHost.Driver.Verb verb, int slot, uint? card, uint? target) =>
            new(index, verb, 0, "", slot, -1, 0, 0, card, target);
        var rows = new[] { Row(0, play, 0, 11, 2), Row(1, play, 0, 11, 3), Row(2, play, 1, 12, 2),
            Row(3, end, -1, null, null), Row(4, select, 7, 90, null) };
        var writer = new SpireHost.Obs.Encoding.FrameWriter();
        writer.Clear();
        foreach (var row in rows)
        {
            int i = writer.AddRow(SpireHost.Obs.Schema.T.Actions);
            writer.Set(SpireHost.Obs.Schema.T.Actions, i, SpireHost.Obs.Schema.ActionC.Verb, (int)row.verb);
            writer.Set(SpireHost.Obs.Schema.T.Actions, i, SpireHost.Obs.Schema.ActionC.Seat, row.seat);
        }
        writer.Build(true, true, true, true, true, true);
        byte[] bytes = writer.Payload.ToArray();
        Recorder.ValidateFrame(bytes, rows, 0, 0);
        try {
            Recorder.ValidateFrame(bytes, rows[..^1], 0, 0);
            throw new Exception("Invalid action count accepted");
        } catch (InvalidDataException) { }
        if (Recorder.MatchRow(rows, play, 11, 3, -1) != 1 || Recorder.MatchRow(rows, play, 12, 2, -1) != 2 ||
            Recorder.MatchRow(rows, play, 12, 3, -1) != null || Recorder.MatchRow(rows, end, null, null, -1) != 3 ||
            Recorder.MatchRow(rows, select, 91, null, 7) != 4 || Recorder.MatchRow(rows, select, 90, null, -1) != null ||
            Recorder.MatchRow(rows.Append(rows[0]), play, 11, 2, -1) != null)
            throw new Exception("Canonical action match failed");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Verify()
    {
        var harmony = new Harmony("sylg.spirereview.test");
        try
        {
            harmony.PatchAll(typeof(Recorder).Assembly);
            foreach (var m in harmony.GetPatchedMethods()) Console.WriteLine($"{m.DeclaringType?.Name}.{m.Name}");
            if (harmony.GetPatchedMethods().Count() != 28) throw new Exception("Incomplete patch set");
            SpireAdvisor.Game.SelectionCapture.Install(harmony);
            SpireAdvisor.Game.IntentTracker.Install(harmony);
            SpireAdvisor.Game.DrawKnowledgeTracker.Install(harmony);
            if (SpireAdvisor.Game.SelectionCapture.PatchCount != 15 || !SpireAdvisor.Game.DrawKnowledgeTracker.IsFullyInstalled)
                throw new Exception("Incomplete observation hooks");
            Console.WriteLine($"Observation hooks OK: {SpireAdvisor.Game.SelectionCapture.PatchCount} selection, {SpireAdvisor.Game.DrawKnowledgeTracker.PatchCount} draw knowledge, 1 intent.");
        }
        finally { harmony.UnpatchAll(harmony.Id); harmony.UnpatchAll("sylg.spirereview.drawknowledge"); }
    }
}


