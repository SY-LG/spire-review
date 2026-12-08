using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace SpireReview;

public static partial class Recorder
{
    private sealed record LoadedSave(string Hash, string? RewrittenHash = null);
    private static readonly ConditionalWeakTable<SerializableRun, LoadedSave> origins = new();
    private sealed record Checkpoint(string Segment, long Cursor, string Hash, object? Boundary);
    private static readonly ConditionalWeakTable<RunState, LoadedSave> loadedSaves = new();

    // Hash only. The native save can contain hidden information and never enters the trace.
    private static string Fingerprint(SerializableRun save)
    {
        var node = JsonSerializer.SerializeToNode(save, JsonSerializationUtility.GetTypeInfo<SerializableRun>())!.AsObject();
        node.Remove("num_reloads"); // Setup increments and rewrites this counter even with no new decisions.
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(node)));
    }

    // Model the same JSON -> DTO step as LoadRunSave: converters can fill defaults.
    private static string StoredFingerprint(SerializableRun snapshot)
    {
        var typeInfo = JsonSerializationUtility.GetTypeInfo<SerializableRun>();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, typeInfo);
        var loaded = JsonSerializer.Deserialize(bytes, typeInfo)
            ?? throw new InvalidDataException("Could not round-trip native save");
        return Fingerprint(loaded);
    }

    [HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.LoadRunSave))]
    private static class NativeRead
    {
        static void Postfix(ReadSaveResult<SerializableRun> __result)
        {
            if (__result.Success && __result.SaveData is { } save)
                Safe(() => origins.AddOrUpdate(save, new LoadedSave(Fingerprint(save))));
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.CanonicalizeSave))]
    private static class Canonicalized
    {
        static void Postfix(SerializableRun save, SerializableRun __result)
        {
            if (origins.TryGetValue(save, out var origin)) origins.AddOrUpdate(__result, origin);
        }
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.SetUpSavedSingleplayer))]
    private static class Restore
    {
        static void Prefix(RunState state, SerializableRun save)
        {
            var marker = new LoadedSave("unresolved");
            Safe(() => {
                string rewritten = Fingerprint(save);
                marker = new LoadedSave(origins.TryGetValue(save, out var original) ? original.Hash : rewritten, StoredFingerprint(save));
            });
            loadedSaves.AddOrUpdate(state, marker);
        }
    }

    [HarmonyPatch(typeof(RunSaveManager), nameof(RunSaveManager.SaveRun), typeof(SerializableRun), typeof(bool))]
    private static class Save
    {
        static void Prefix(SerializableRun save, bool isMultiplayer, out Checkpoint? __state)
        {
            Checkpoint? checkpoint = null;
            if (!isMultiplayer && writer != null)
                Safe(() =>
                {
                    var room = save.PreFinishedRoom;
                    object? boundary = room is { IsPreFinished: true, EncounterId: not null }
                        ? new { kind = "combat_victory_saved", floor = save.FloorReached, segment, combat,
                            turn = MegaCrit.Sts2.Core.Combat.CombatManager.Instance.DebugOnlyGetState()?.RoundNumber }
                        : null;
                    checkpoint = new Checkpoint(segment, writer.Cursor, StoredFingerprint(save), boundary);
                    ArchiveFloorSave(save);
                });
            __state = checkpoint;
        }

        static void Postfix(Checkpoint? __state, ref Task __result)
        {
            if (__state != null) __result = AfterWrite(__result, __state);
        }

        private static async Task AfterWrite(Task original, Checkpoint checkpoint)
        {
            await original;
            if (segment == checkpoint.Segment)
                Safe(() => writer?.Commit(checkpoint.Cursor, checkpoint.Hash, checkpoint.Boundary));
        }
    }
}
