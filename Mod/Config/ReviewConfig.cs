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
    public int CombatReplayMaxSeconds { get; set; } = 180;
    public bool PreferSpireAdvisor { get; set; } = true;
    public string CustomPythonPath { get; set; } = "";
    public string CustomModelsDir { get; set; } = "";
}

internal static class ReviewConfig
{
    private static readonly ReviewPreferences fallback = new();
    private static Func<ReviewPreferences>? reader;

    internal static ReviewPreferences Current => reader?.Invoke() ?? fallback;

    internal static void Attach(Func<ReviewPreferences> read) => reader = read;
}
