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
        static void Postfix(string filePath, bool stopRecording)
        {
            if (!ReviewConfig.Current.ArchiveCombatReplays || writer == null || string.IsNullOrEmpty(currentRunId) || string.IsNullOrEmpty(currentReviewDir))
                return;
            if (RunManager.Instance.NetService.Type != NetGameType.Singleplayer)
                return;
            try
            {
                string source = ProjectSettings.GlobalizePath(filePath);
                if (!File.Exists(source)) return;
                int floor = RunManager.Instance.DebugOnlyGetState()?.TotalFloor ?? 0;
                if (floor <= 0) return;
                string destDir = Path.Combine(currentReviewDir, "replays", currentRunId);
                Directory.CreateDirectory(destDir);
                string dest = Path.Combine(destDir, $"floor{floor}-combat{combat}.mcr");
                File.Copy(source, dest, overwrite: true);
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
        if (string.IsNullOrEmpty(reviewDir)) return null;
        string exact = Path.Combine(reviewDir, "replays", runId, $"floor{floor}-combat{combatIndex}.mcr");
        if (File.Exists(exact)) return exact;
        string dir = Path.Combine(reviewDir, "replays", runId);
        if (Directory.Exists(dir))
        {
            var match = Directory.EnumerateFiles(dir, $"floor{floor}-*.mcr").FirstOrDefault();
            if (match != null) return match;
        }
        return null;
    }

    internal static string? FindArchivedShop(string journalPath, string runId, int floor)
    {
        string? reviewDir = Path.GetDirectoryName(journalPath);
        if (string.IsNullOrEmpty(reviewDir)) return null;
        string exact = Path.Combine(reviewDir, "shops", runId, $"floor{floor}.shop.run.json");
        return File.Exists(exact) ? exact : null;
    }
}
