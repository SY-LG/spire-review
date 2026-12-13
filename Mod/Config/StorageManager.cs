using Godot;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Saves;
using static SpireReview.ReviewI18n;

namespace SpireReview;

internal static class StorageManager
{
    internal sealed record BucketStats(int Files, long Bytes);

    internal static string GetReviewRoot()
    {
        try
        {
            return Path.Combine(ProjectSettings.GlobalizePath(
                UserDataPathProvider.GetProfileScopedBasePath(SaveManager.Instance.CurrentProfileId)), "spire-review");
        }
        catch
        {
            return "";
        }
    }

    private static BucketStats MeasureDir(string dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return new(0, 0);
        int count = 0;
        long bytes = 0;
        foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            try { bytes += new FileInfo(file).Length; count++; }
            catch { }
        }
        return new(count, bytes);
    }

    private static BucketStats MeasureTopFiles(string dir, string pattern)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return new(0, 0);
        int count = 0;
        long bytes = 0;
        foreach (string file in Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly))
        {
            try { bytes += new FileInfo(file).Length; count++; }
            catch { }
        }
        return new(count, bytes);
    }

    internal static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        _ => $"{bytes / (1024.0 * 1024.0):F2} MB"
    };

    internal static string DescribeUsage()
    {
        string root = GetReviewRoot();
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
            return T("当前存档尚未生成复盘数据。", "No review data recorded in current profile yet.");

        var journals = MeasureTopFiles(root, "*.review.jsonl");
        var replays = MeasureDir(Path.Combine(root, "replays"));
        var shops = MeasureDir(Path.Combine(root, "shops"));
        var reports = MeasureDir(Path.Combine(root, "reports"));
        var indexes = MeasureDir(Path.Combine(root, "reports-index"));
        var legacy = MeasureDir(Path.Combine(root, "legacy"));

        long totalBytes = journals.Bytes + replays.Bytes + shops.Bytes + reports.Bytes + indexes.Bytes + legacy.Bytes;
        int reportFiles = reports.Files + indexes.Files;
        long reportBytes = reports.Bytes + indexes.Bytes;

        return string.Join("\n",
            T($"总占用：{FormatSize(totalBytes)}", $"Total: {FormatSize(totalBytes)}"),
            T($"· 对局原始日志（保留）：{journals.Files} 局 · {FormatSize(journals.Bytes)}", $"· Run journals (kept): {journals.Files} files · {FormatSize(journals.Bytes)}"),
            T($"· 战斗录像 (.mcr)：{replays.Files} 场 · {FormatSize(replays.Bytes)}", $"· Combat replays (.mcr): {replays.Files} files · {FormatSize(replays.Bytes)}"),
            T($"· 商店快照 (.run.json)：{shops.Files} 家 · {FormatSize(shops.Bytes)}", $"· Shop snapshots: {shops.Files} files · {FormatSize(shops.Bytes)}"),
            T($"· 复盘与重打缓存：{reportFiles} 个 · {FormatSize(reportBytes)}", $"· Report & replay caches: {reportFiles} files · {FormatSize(reportBytes)}"),
            T($"· 早期旧版归档 (legacy)：{legacy.Files} 个 · {FormatSize(legacy.Bytes)}", $"· Legacy archive: {legacy.Files} files · {FormatSize(legacy.Bytes)}"));
    }

    private static string? TryGetSafeSubdir(string subdir)
    {
        string root = GetReviewRoot();
        if (string.IsNullOrWhiteSpace(root) || !Path.IsPathRooted(root))
        {
            Log.Warn($"SpireReview StorageManager: invalid review root '{root}', refusing to clear '{subdir}'.");
            return null;
        }
        return Path.Combine(root, subdir);
    }

    private static void DeleteDirectoryContents(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Path.IsPathRooted(dir) || !Directory.Exists(dir)) return;
        foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            try { File.Delete(file); } catch { }
        foreach (string sub in Directory.EnumerateDirectories(dir))
            try { Directory.Delete(sub, recursive: true); } catch { }
    }

    internal static void ClearCombatReplays() => DeleteDirectoryContents(TryGetSafeSubdir("replays"));
    internal static void ClearShopSnapshots() => DeleteDirectoryContents(TryGetSafeSubdir("shops"));
    internal static void ClearLegacyFiles() => DeleteDirectoryContents(TryGetSafeSubdir("legacy"));

    internal static void ClearReportCache()
    {
        DeleteDirectoryContents(TryGetSafeSubdir("reports"));
        DeleteDirectoryContents(TryGetSafeSubdir("reports-index"));
        ShopReviewView.ResetAutoAttempts();
        RestReviewHelper.ResetAutoAttempts();
        RewardReviewHelper.ResetAutoAttempts();
    }
}
