namespace SpireReview;

public enum WorkerWarmupMode
{
    OnReviewOpen,
    OnFirstClick,
    Disabled
}

public sealed class ReviewPreferences
{
    public bool RecordingEnabled { get; set; } = true;
    public bool ArchiveCombatReplays { get; set; } = true;
    public bool ArchiveShopSnapshots { get; set; } = true;
    public WorkerWarmupMode WarmupMode { get; set; } = WorkerWarmupMode.OnReviewOpen;
    public int WorkerIdleMinutes { get; set; } = 10;
    public int DeepReplayWorkers { get; set; } = 2;
    public int WorkerTimeScale { get; set; } = 24;
    public string CombatReplayMaxSecondsText { get; set; } = "180";
    public bool PreferSpireAdvisor { get; set; } = true;
    public string CustomPythonPath { get; set; } = "";
    public string CustomModelsDir { get; set; } = "";

    public int EffectiveCombatReplayMaxSeconds =>
        int.TryParse(CombatReplayMaxSecondsText?.Trim(), out int s) ? Math.Clamp(s, 30, 1800) : 180;
}

internal static class ReviewConfig
{
    internal const string ModVersion = "0.22.0";
    internal const string MinTurnDiffVersion = "0.21.0";
    internal const string MinShopCacheVersion = "0.21.0";

    private static readonly ReviewPreferences fallback = new();
    private static Func<ReviewPreferences>? reader;

    internal static ReviewPreferences Current => reader?.Invoke() ?? fallback;

    internal static void Attach(Func<ReviewPreferences> read) => reader = read;

    internal static bool IsVersionCompatible(string? actual, string minRequired)
    {
        if (string.IsNullOrWhiteSpace(actual)) return false;
        if (!Version.TryParse(actual.Trim(), out var a) || !Version.TryParse(minRequired.Trim(), out var m))
            return false;
        return a >= m;
    }

    internal static string SanitizeCombatMaxSeconds(string? raw)
    {
        if (int.TryParse(raw?.Trim(), out int s))
            return Math.Clamp(s, 30, 1800).ToString();
        return "180";
    }
}
