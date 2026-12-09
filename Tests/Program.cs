using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using HarmonyLib;
using SpireReview;

internal class Program
{
    static void Main(string[] args)
    {
        var directory = Path.GetFullPath(args[0]);
        AssemblyLoadContext.Default.Resolving += (context, name) => {
            var file = Path.Combine(directory, name.Name + ".dll");
            if (File.Exists(file)) return context.LoadFromAssemblyPath(file);
            var gameRoot = Directory.GetParent(directory)?.FullName;
            if (gameRoot != null)
            {
                var ritsuRoot = Path.Combine(gameRoot, "mods", "RitsuLib");
                if (Directory.Exists(ritsuRoot))
                {
                    var match = Directory.EnumerateFiles(ritsuRoot, name.Name + ".dll", SearchOption.AllDirectories).FirstOrDefault();
                    if (match != null) return context.LoadFromAssemblyPath(match);
                }
            }
            return null;
        };
        JournalTest.Verify();
        VerifyHistoryMatch();
        VerifyFloorTrend();
        VerifyStepClassification();
        VerifyRealReportsRegression();
        foreach (var reportPath in args.Skip(1))
        {
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(reportPath));
            var root = json.RootElement;
            HistoryReader.ReadReport(reportPath, root.GetProperty("runId").GetString()!, root.GetProperty("character").GetString()!);
            var steps = root.GetProperty("steps").EnumerateArray().ToArray();
            int last = steps.Select(s => s.TryGetProperty("floor", out var f) && f.ValueKind == System.Text.Json.JsonValueKind.Number ? f.GetInt32() : 0).DefaultIfEmpty().Max();
            var trend = FloorTrend.Read(steps, last);
            Console.WriteLine($"Floor trend {Path.GetFileName(reportPath)}: {string.Join(", ", trend.Select((f,i) => $"{i+1}={f.Estimate:P1}@{f.FirstStep}"))}");
        }
        VerifyFrameMatching();
        if (Recorder.ExtraReleaseFlags("SILENT") != 795 || Recorder.ExtraReleaseFlags("DEFECT") != 6939 ||
            new[] { "IRONCLAD", "REGENT", "NECROBINDER", "FOOL" }.Any(role => Recorder.ExtraReleaseFlags(role) != null))
            throw new Exception("Unexpected v2.1 recording profile");
        Verify();
    }

    static void VerifyFloorTrend()
    {
        using var json = System.Text.Json.JsonDocument.Parse("""
            [
              {"floor":1,"kind":"Shop","estimatedPwin":0.4},
              {"floor":1,"kind":"Map","segment":"a","status":"analyzed","actual":{"status":"confirmed"},"estimatedPwin":0.7},
              {"floor":2,"kind":"Combat","segment":"a","estimatedPwin":0.1},
              {"floor":3,"kind":"Map","segment":"a","status":"analyzed","actual":{"status":"unconfirmed_execution"},"estimatedPwin":0.8},
              {"floor":4,"kind":"Map","segment":"a","status":"analyzed","actual":{"status":"confirmed"},"estimatedPwin":0.4},
              {"floor":4,"kind":"decision_gap"},
              {"floor":5,"kind":"Combat","estimatedPwin":0.0}
            ]
            """);
        var data = FloorTrend.Read(json.RootElement.EnumerateArray().ToArray(), 6);
        if (!data.Select(f => f.Estimate).SequenceEqual(new double?[] { 0.7, null, 0.8, null, null, null })
            || !data.Select(f => f.FirstStep).SequenceEqual(new[] { 0, 2, 3, 4, 6, -1 }))
            throw new Exception("Invalid floor estimates or navigation targets");
    }

    static void VerifyStepClassification()
    {
        using var json = System.Text.Json.JsonDocument.Parse("""
            [
              {
                "step": 1, "segment": "s1", "floor": 2, "kind": "Reward", "status": "analyzed",
                "agreesWithFirst": false, "recommendedRow": 1,
                "actual": {"status": "confirmed", "rows": [0], "label": "GoldReward"},
                "rows": [
                  {"index": 0, "verb": 11, "kind": "Reward", "label": "GoldReward"},
                  {"index": 1, "verb": 11, "kind": "Reward", "label": "CardReward"},
                  {"index": 2, "verb": 13, "kind": "None", "label": "Proceed"}
                ]
              },
              {
                "step": 2, "segment": "s1", "floor": 2, "kind": "Reward", "status": "analyzed",
                "agreesWithFirst": true, "recommendedRow": 0,
                "actual": {"status": "confirmed", "rows": [0], "label": "CardReward"},
                "rows": [
                  {"index": 0, "verb": 11, "kind": "Reward", "label": "CardReward"},
                  {"index": 1, "verb": 13, "kind": "None", "label": "Proceed"}
                ]
              },
              {
                "step": 3, "segment": "s1", "floor": 2, "kind": "Reward", "status": "analyzed",
                "agreesWithFirst": false, "recommendedRow": 0,
                "actual": {"status": "confirmed", "rows": [1], "label": "Proceed"},
                "rows": [
                  {"index": 0, "verb": 11, "kind": "Reward", "label": "PotionReward"},
                  {"index": 1, "verb": 13, "kind": "None", "label": "Proceed"}
                ]
              },
              {
                "step": 4, "segment": "s1", "floor": 2, "kind": "Reward", "status": "analyzed",
                "agreesWithFirst": true, "recommendedRow": 1,
                "actual": {"status": "confirmed", "rows": [1], "label": "Proceed"},
                "rows": [
                  {"index": 0, "verb": 11, "kind": "Reward", "label": "RelicReward"},
                  {"index": 1, "verb": 13, "kind": "None", "label": "Proceed"}
                ]
              },
              {
                "step": 5, "segment": "s1", "floor": 2, "kind": "Map", "status": "analyzed",
                "agreesWithFirst": true, "recommendedRow": 0, "estimatedPwin": 0.65,
                "actual": {"status": "confirmed", "rows": [0], "label": "(0, 1)"},
                "rows": [
                  {"index": 0, "verb": 6, "kind": "MapNode", "label": "(0, 1)"}
                ]
              }
            ]
            """);
        var steps = json.RootElement.EnumerateArray().ToArray();
        var phases = StepFormatter.Phases(steps);

        // Step 0: GoldReward before CardReward -> equivalent order, not disagreement, hidden as trivial
        if (!StepFormatter.IsRewardOrderEquivalent(steps, 0) || StepFormatter.IsDisagreement(steps, 0))
            throw new Exception("Gold-before-Card reward order should be treated as equivalent");
        if (!StepFormatter.IsTrivialOutOfCombatStep(steps, 0, phases[0]))
            throw new Exception("Routine GoldReward claim should be hidden by default");

        // Step 1: Opening CardReward -> trivial
        if (!StepFormatter.IsTrivialOutOfCombatStep(steps, 1, phases[1]))
            throw new Exception("Routine CardReward opener should be hidden by default");

        // Step 2: Player Proceeds while model wants PotionReward -> real disagreement, never hidden
        if (!StepFormatter.IsDisagreement(steps, 2) || StepFormatter.IsTrivialOutOfCombatStep(steps, 2, phases[2]))
            throw new Exception("Skipped PotionReward disagreement must be preserved");

        // Step 3: Both Proceed while RelicReward remains -> must NOT be hidden
        if (StepFormatter.IsTrivialOutOfCombatStep(steps, 3, phases[3]))
            throw new Exception("Proceed with unclaimed RelicReward must NOT be hidden");

        // Step 4: Single-option Map -> trivial for step list, but FloorTrend on rawSteps still keeps estimate
        if (!StepFormatter.IsTrivialOutOfCombatStep(steps, 4, phases[4]))
            throw new Exception("Single-option Map should be trivial in step list");
        var trend = FloorTrend.Read(steps, 2);
        if (trend[1].Estimate is not double est || Math.Abs(est - 0.65) > 1e-6)
            throw new Exception("FloorTrend on rawSteps lost single-option Map estimate");
    }

    static void VerifyRealReportsRegression()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string steamRoot = Path.Combine(appData, "SlayTheSpire2", "steam");
        if (!Directory.Exists(steamRoot)) return;

        var reports = Directory.EnumerateFiles(steamRoot, "*.json", SearchOption.AllDirectories)
            .Where(p => p.Contains($"{Path.DirectorySeparatorChar}spire-review{Path.DirectorySeparatorChar}reports{Path.DirectorySeparatorChar}")
                     && !Path.GetFileName(p).StartsWith("combat-")
                     && !Path.GetFileName(p).StartsWith("shop-"))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Take(3)
            .ToArray();

        foreach (var path in reports)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(path));
            var root = doc.RootElement;
            if (!root.TryGetProperty("mode", out var m) || m.GetString() != "inference") continue;
            if (!root.TryGetProperty("steps", out var stepsEl) || stepsEl.ValueKind != System.Text.Json.JsonValueKind.Array) continue;

            var rawSteps = stepsEl.EnumerateArray()
                .Where(s => StepFormatter.Get(s, "actual", "status").ToString() != "room_declined")
                .ToArray();
            if (rawSteps.Length == 0) continue;

            var rawPhases = StepFormatter.Phases(rawSteps);
            int maxFloor = rawSteps
                .Select(s => s.TryGetProperty("floor", out var f) && f.ValueKind == System.Text.Json.JsonValueKind.Number ? f.GetInt32() : 0)
                .DefaultIfEmpty(0).Max();

            // 1. FloorTrend continuity check against all floors that have a confirmed Map estimate
            var trend = FloorTrend.Read(rawSteps, maxFloor);
            int estimatedFloors = trend.Count(f => f.Estimate.HasValue);
            for (int fl = 1; fl <= maxFloor; fl++)
            {
                bool hasConfirmedMap = rawSteps.Any(s =>
                    StepFormatter.Get(s, "floor").ToString() == fl.ToString() &&
                    StepFormatter.Get(s, "kind").ToString() == "Map" &&
                    StepFormatter.Get(s, "status").ToString() == "analyzed" &&
                    StepFormatter.Get(s, "actual", "status").ToString() == "confirmed" &&
                    StepFormatter.Get(s, "estimatedPwin").ValueKind == System.Text.Json.JsonValueKind.Number);
                if (hasConfirmedMap && !trend[fl - 1].Estimate.HasValue)
                    throw new Exception($"FloorTrend lost confirmed Map estimate on floor {fl} in {Path.GetFileName(path)}");
            }

            // 2. Combat vs Macro diff & trivial filter sanity check
            int combatDiffs = 0, macroDiffs = 0, hiddenTrivial = 0;
            for (int i = 0; i < rawSteps.Length; i++)
            {
                bool trivial = StepFormatter.IsTrivialOutOfCombatStep(rawSteps, i, rawPhases[i]);
                if (trivial)
                {
                    if (StepFormatter.IsDisagreement(rawSteps, i))
                        throw new Exception($"Disagreement step #{i} was erroneously marked trivial in {Path.GetFileName(path)}");
                    hiddenTrivial++;
                    continue;
                }
                if (StepFormatter.IsDisagreement(rawSteps, i))
                {
                    if (StepFormatter.IsCombatStep(rawSteps[i], rawPhases[i])) combatDiffs++;
                    else macroDiffs++;
                }
            }
            Console.WriteLine($"Real report regression OK [{Path.GetFileName(path)}]: floors={maxFloor} ({estimatedFloors} est), combatDiff={combatDiffs}, macroDiff={macroDiffs}, hiddenTrivial={hiddenTrivial}");
        }
    }

    static void VerifyHistoryMatch()
    {
        var id = Recorder.RunIdentity(1796415511, "NECROBINDER", "71TR132VTRFZ");
        if (id != "3A1AD3632963318AE970151CE56C46D50A327E4A55378DC4A628C7CE8FA0D5BF")
            throw new Exception("Native history identity mismatch");
        var file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(new { runId=id, character="NECROBINDER", mode="inference", steps=Array.Empty<object>() }));
            HistoryReader.ReadReport(file,id,"NECROBINDER");
            try { HistoryReader.ReadReport(file,"different-run","NECROBINDER"); }
            catch (InvalidDataException) { return; }
            throw new Exception("Accepted a different run's report");
        }
        finally { File.Delete(file); }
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

    // Pandora's Box supplies a lazy transformation sequence whose enumeration consumes RNG.
    static void VerifyDeferredTransform()
    {
        int enumerations = 0;
        IEnumerable<MegaCrit.Sts2.Core.Entities.Cards.CardTransformation> Transformations()
        {
            enumerations++;
            yield break;
        }
        var scanner = new SpireAdvisor.Decisions.Scanner(null!);
        typeof(SpireAdvisor.Decisions.Scanner).GetProperty("Context")!.SetValue(scanner,
            RuntimeHelpers.GetUninitializedObject(typeof(SpireHost.Driver.RunContext)));
        SpireAdvisor.Entry.Loop = scanner;
        try
        {
            var prefix = AccessTools.DeclaredMethod(typeof(SpireAdvisor.Game.DrawKnowledgeTracker), "TransformPrefix");
            object?[] args = { Transformations(), null };
            prefix.Invoke(null, args);
            if (enumerations != 0) throw new Exception("Recorder enumerated an out-of-combat transform");
            foreach (var _ in (System.Collections.IEnumerable)args[0]!) { }
            if (enumerations != 1) throw new Exception("Game must enumerate transformations exactly once");
        }
        finally { SpireAdvisor.Entry.Loop = null; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Verify()
    {
        var harmony = new Harmony("sylg.spirereview.test");
        try
        {
            harmony.PatchAll(typeof(Recorder).Assembly);
            foreach (var m in harmony.GetPatchedMethods()) Console.WriteLine($"{m.DeclaringType?.Name}.{m.Name}");
            if (harmony.GetPatchedMethods().Count() != 45) throw new Exception("Incomplete patch set");
            SpireAdvisor.Game.SelectionCapture.Install(harmony);
            SpireAdvisor.Game.IntentTracker.Install(harmony);
            SpireAdvisor.Game.DrawKnowledgeTracker.Install(harmony);
            if (SpireAdvisor.Game.SelectionCapture.PatchCount != 15 || !SpireAdvisor.Game.DrawKnowledgeTracker.IsFullyInstalled)
                throw new Exception("Incomplete observation hooks");
            VerifyDeferredTransform();
            Console.WriteLine($"Observation hooks OK: {SpireAdvisor.Game.SelectionCapture.PatchCount} selection, {SpireAdvisor.Game.DrawKnowledgeTracker.PatchCount} draw knowledge, 1 intent.");
        }
        finally { harmony.UnpatchAll(harmony.Id); harmony.UnpatchAll("sylg.spirereview.drawknowledge"); }
    }
}


