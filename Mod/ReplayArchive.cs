using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Multiplayer.Replay;
using MegaCrit.Sts2.Core.Runs;

namespace SpireReview;

public static partial class Recorder
{
    [HarmonyPatch(typeof(CombatReplayWriter), nameof(CombatReplayWriter.WriteReplay))]
    private static class ArchiveCombatReplay
    {
        static void Postfix(string filePath, bool stopRecording)
        {
            if (string.IsNullOrEmpty(currentRunId) || string.IsNullOrEmpty(currentReviewDir))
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
}
