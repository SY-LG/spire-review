using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using HarmonyLib;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace SpireReviewRecorder;

public static partial class Recorder
{
    private sealed record LoadedSave(string Hash);
    private sealed record Checkpoint(string Segment, long Cursor, string Hash);
    private static readonly ConditionalWeakTable<RunState, LoadedSave> loadedSaves = new();

    // Hash only. The native save can contain hidden information and never enters the trace.
    private static string Fingerprint(SerializableRun save)
    {
        var node = JsonSerializer.SerializeToNode(save, JsonSerializationUtility.GetTypeInfo<SerializableRun>())!.AsObject();
        node.Remove("num_reloads"); // Setup increments and rewrites this counter even with no new decisions.
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(node)));
    }

    [HarmonyPatch(typeof(RunManager), nameof(RunManager.SetUpSavedSingleplayer))]
    private static class Restore
    {
        static void Prefix(RunState state, SerializableRun save)
        {
            var marker = new LoadedSave("unresolved");
            Safe(() => marker = new LoadedSave(Fingerprint(save)));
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
                Safe(() => checkpoint = new Checkpoint(segment, sequence, Fingerprint(save)));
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
                Safe(() => Write("checkpoint", data: new { hash = checkpoint.Hash, cursor = checkpoint.Cursor }));
        }
    }
}
