using System.Text.Json;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;

namespace SpireReview;

public static partial class Recorder
{
    [HarmonyPatch(typeof(CombatReplayWriter), nameof(CombatReplayWriter.WriteReplay))]
    private static class ArchiveCombatReplay
    {
        private sealed record PreWriteState(bool Enabled, string SourcePath, bool Existed, long LastWriteTicks, long Length);

        static void Prefix(CombatReplayWriter __instance, string filePath, out PreWriteState? __state)
        {
            __state = null;
            if (!ReviewConfig.Current.ArchiveCombatReplays || PracticeBranch.IsActive ||
                writer == null || string.IsNullOrEmpty(currentRunId) || string.IsNullOrEmpty(currentReviewDir))
                return;
            if (!__instance.IsEnabled || RunManager.Instance.NetService.Type != NetGameType.Singleplayer)
                return;
            try
            {
                string source = ProjectSettings.GlobalizePath(filePath);
                var fi = new FileInfo(source);
                __state = new PreWriteState(true, source, fi.Exists, fi.Exists ? fi.LastWriteTimeUtc.Ticks : 0, fi.Exists ? fi.Length : 0);
            }
            catch { }
        }

        static void Postfix(PreWriteState? __state)
        {
            if (__state is not { Enabled: true }) return;
            try
            {
                var fi = new FileInfo(__state.SourcePath);
                if (!fi.Exists) return;
                // Only archive if WriteReplay actually wrote/updated the file in this call
                if (__state.Existed && fi.LastWriteTimeUtc.Ticks == __state.LastWriteTicks && fi.Length == __state.Length)
                    return;
                int floor = RunManager.Instance.DebugOnlyGetState()?.TotalFloor ?? 0;
                if (floor <= 0) return;
                string destDir = Path.Combine(currentReviewDir, "replays", currentRunId);
                Directory.CreateDirectory(destDir);
                string dest = Path.Combine(destDir, $"floor{floor}-combat{combat}.mcr");
                File.Copy(__state.SourcePath, dest, overwrite: true);
            }
            catch (Exception ex)
            {
                Log.Warn("SpireReview replay archive skipped: " + ex.Message);
            }
        }
    }

    [HarmonyPatch(typeof(MerchantSynchronizer), nameof(MerchantSynchronizer.OnMerchantEntered))]
    private static class ArchiveShopOpeningSave
    {
        static void Prefix(List<MerchantInventory>? inventories)
        {
            if (inventories != null) return; // Fake merchant uses custom inventories
            if (!ReviewConfig.Current.ArchiveShopSnapshots || writer == null || string.IsNullOrEmpty(currentRunId) || string.IsNullOrEmpty(currentReviewDir))
                return;
            try
            {
                var run = RunManager.Instance;
                var state = run.DebugOnlyGetState();
                int floor = state?.TotalFloor ?? 0;
                if (floor <= 0) return;
                string destDir = Path.Combine(currentReviewDir, "shops", currentRunId);
                Directory.CreateDirectory(destDir);
                string dest = Path.Combine(destDir, $"floor{floor}.shop.run.json");
                if (File.Exists(dest)) return; // Preserve true pre-RNG shop-entry snapshot before MerchantInventory is generated
                var save = run.ToSave(null);
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(save, JsonSerializationUtility.GetTypeInfo<SerializableRun>());
                File.WriteAllBytes(dest, bytes);
            }
            catch (Exception ex)
            {
                Log.Warn("SpireReview shop snapshot archive skipped: " + ex.Message);
            }
        }
    }

    internal static string? FindArchivedReplay(string journalPath, string runId, int floor, int combatIndex)
    {
        string? reviewDir = Path.GetDirectoryName(journalPath);
        if (string.IsNullOrEmpty(reviewDir) || floor <= 0 || combatIndex <= 0) return null;
        string exact = Path.Combine(reviewDir, "replays", runId, $"floor{floor}-combat{combatIndex}.mcr");
        return File.Exists(exact) ? exact : null;
    }

    internal static void ArchiveFloorSave(SerializableRun save)
    {
        if (PracticeBranch.IsActive || writer == null || string.IsNullOrEmpty(currentRunId) || string.IsNullOrEmpty(currentReviewDir))
            return;
        try
        {
            bool isPost = save.PreFinishedRoom != null;
            // SaveRun(null) fires after AddVisitedMapCoord but before MapPointHistory appends the new room,
            // so a pre-room save enters floor (FloorReached + 1), while a post-room save belongs to FloorReached.
            int floor = isPost ? save.FloorReached : save.FloorReached + 1;
            if (floor <= 0) return;
            string destDir = Path.Combine(currentReviewDir, "saves", currentRunId);
            Directory.CreateDirectory(destDir);
            string dest = Path.Combine(destDir, isPost ? $"floor{floor}.post.run.json" : $"floor{floor}.run.json");
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(save, JsonSerializationUtility.GetTypeInfo<SerializableRun>());
            File.WriteAllBytes(dest, bytes);
        }
        catch (Exception ex)
        {
            Log.Warn("SpireReview floor save archive skipped: " + ex.Message);
        }
    }

    internal static string? FindArchivedFloorSave(string journalPath, string runId, int floor, bool postRoom = false)
    {
        string? reviewDir = Path.GetDirectoryName(journalPath);
        if (string.IsNullOrEmpty(reviewDir) || floor <= 0) return null;
        string dir = Path.Combine(reviewDir, "saves", runId);
        if (postRoom)
        {
            string post = Path.Combine(dir, $"floor{floor}.post.run.json");
            if (File.Exists(post)) return post;
        }
        string pre = Path.Combine(dir, $"floor{floor}.run.json");
        return File.Exists(pre) ? pre : null;
    }

    internal static string? FindArchivedShop(string journalPath, string runId, int floor)
    {
        string? reviewDir = Path.GetDirectoryName(journalPath);
        if (string.IsNullOrEmpty(reviewDir)) return null;
        string exact = Path.Combine(reviewDir, "shops", runId, $"floor{floor}.shop.run.json");
        return File.Exists(exact) ? exact : null;
    }
}
