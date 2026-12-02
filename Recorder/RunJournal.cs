using System.Text;
using System.Text.Json;

namespace SpireReviewRecorder;

// One newline-terminated JSON batch is the unit of publication. Parent indexes are
// physical batch numbers so restoring a backup never destroys an alternate history.
internal sealed class RunJournal : IDisposable
{
    private readonly FileStream file;
    private readonly List<JsonElement> pending = new();
    private readonly Dictionary<string, List<int>> snapshots = new();
    private readonly StreamWriter? diagnostic;
    private int last;
    private int parent;
    private long committed;
    public long Cursor => committed + pending.Count;

    public RunJournal(string path, object header, string? restore, string? diagnosticPath)
    {
        file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            // An interrupted append may leave an unterminated tail. All earlier lines are complete.
            long end = file.Length;
            while (end > 0)
            {
                file.Position = end - 1;
                if (file.ReadByte() == '\n') break;
                end--;
            }
            file.SetLength(end);
            file.Position = 0;
            using var reader = new StreamReader(file, Encoding.UTF8, false, 4096, leaveOpen: true);
            if (reader.ReadLine() is string first)
            {
                using var doc = JsonDocument.Parse(first);
                if (doc.RootElement.GetProperty("schema").GetInt32() != 2 || restore == null)
                    throw new InvalidDataException("Unexpected journal or run ID collision");
                while (reader.ReadLine() is string line)
                {
                    using var batch = JsonDocument.Parse(line);
                    var row = batch.RootElement;
                    if (row.GetProperty("id").GetInt32() != ++last)
                        throw new InvalidDataException("Invalid batch sequence");
                    Remember(row.GetProperty("save").GetString(), last);
                }
            }
            else Append(header);
            file.Position = file.Length;
            if (diagnosticPath != null)
                diagnostic = new StreamWriter(diagnosticPath) { AutoFlush = true };
            if (restore != null)
            {
                bool matched = snapshots.TryGetValue(restore, out var ids) && ids.Count == 1;
                parent = matched ? ids![0] : 0;
                if (!matched)
                    Record(new { kind = "gap", reason = "missing or ambiguous save checkpoint" });
                if (!matched || parent != last) Commit(Cursor, null);
            }
        }
        catch { Dispose(); throw; }
    }

    public void Record(object row)
    {
        var element = JsonSerializer.SerializeToElement(row);
        diagnostic?.WriteLine(element.GetRawText());
        pending.Add(element);
    }

    private void Remember(string? hash, int id)
    {
        if (hash == null) return;
        if (!snapshots.TryGetValue(hash, out var ids)) snapshots[hash] = ids = new();
        ids.Add(id);
    }

    public void Commit(long cursor, string? save, object? boundary = null)
    {
        if (cursor < committed || cursor > Cursor) throw new InvalidDataException("Invalid save cursor");
        int count = checked((int)(cursor - committed));
        if (count == 0 && save != null && snapshots.TryGetValue(save, out var ids) && ids.Contains(parent))
            return;
        var events = pending.GetRange(0, count);
        if (boundary != null) events.Add(JsonSerializer.SerializeToElement(boundary));
        int id = last + 1;
        Append(new { id, parent, save, events });
        last = parent = id;
        Remember(save, id);
        pending.RemoveRange(0, count);
        committed = cursor;
    }

    private void Append(object item)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(item);
        file.Write(bytes);
        file.WriteByte((byte)'\n');
        file.Flush(true);
    }

    public void Dispose()
    {
        file.Dispose();
        diagnostic?.Dispose();
    }
}
