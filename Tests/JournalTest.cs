using System.Text.Json;
using SpireReviewRecorder;

internal static class JournalTest
{
    internal static void Verify()
    {
        var dir = Directory.CreateTempSubdirectory("spire-review-");
        try
        {
            string path = Path.Combine(dir.FullName, "test.jsonl");
            object header = new { schema = 2 };
            using (var j = new RunJournal(path, header, null, null))
            {
                j.Record(new { kind = "entry" });
                long snapshot = j.Cursor;
                j.Record(new { kind = "rolled_back" });
                j.Commit(snapshot, "S");
            }
            for (int i = 0; i < 2; i++)
            {
                using var retry = new RunJournal(path, header, "S", null);
                retry.Record(new { kind = "rolled_back" });
            }
            using (var j = new RunJournal(path, header, "S", null))
            {
                j.Record(new { kind = "choice_result" });
                j.Commit(j.Cursor, "T", new { kind = "combat_victory_saved" });
                j.Record(new { kind = "unconfirmed" });
            }
            string saved = File.ReadAllText(path);
            if (saved.Contains("rolled_back") || saved.Contains("unconfirmed") ||
                !saved.Contains("choice_result") || !saved.Contains("combat_victory_saved"))
                throw new Exception("Invalid committed events");
            File.AppendAllText(path, "{partial");
            using (var j = new RunJournal(path, header, "S", null))
            {
                j.Record(new { kind = "run_ended" });
                j.Commit(j.Cursor, null);
            }
            var rows = File.ReadAllLines(path).Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
            if (rows.Length != 5 || rows[3].GetProperty("parent").GetInt32() != 1 ||
                rows[4].GetProperty("parent").GetInt32() != 3) throw new Exception("Backup rewind failed");
            using (var j = new RunJournal(path, header, "missing", null)) { }
            var gap = JsonSerializer.Deserialize<JsonElement>(File.ReadLines(path).Last());
            if (gap.GetProperty("parent").GetInt32() != 0 ||
                gap.GetProperty("events")[0].GetProperty("kind").GetString() != "gap")
                throw new Exception("Unknown checkpoint silently linked");
            Console.WriteLine("Journal buffer, three reloads, victory, terminal, backup, gap and partial write passed.");
        }
        finally { dir.Delete(recursive: true); }
    }
}
