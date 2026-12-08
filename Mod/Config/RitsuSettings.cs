using STS2RitsuLib;
using STS2RitsuLib.Data;
using STS2RitsuLib.Settings;
using STS2RitsuLib.Utils.Persistence;
using static SpireReview.ReviewI18n;

namespace SpireReview;

internal static class RitsuSettings
{
    private const string ModId = "SpireReview";
    private const string Key = "preferences";

    private static ModSettingsText Txt(string zh, string en) => ModSettingsText.Dynamic(() => T(zh, en));

    internal static void Register()
    {
        using (RitsuLibFramework.BeginModDataRegistration(ModId))
        {
            ModDataStore.For(ModId).Register(Key, "preferences.json", SaveScope.Global,
                () => new ReviewPreferences(), autoCreateIfMissing: true);
        }

        ReviewConfig.Attach(() => ModDataStore.For(ModId).Get<ReviewPreferences>(Key));

        var recEnabled = ModSettingsBindings.WithDefault(
            ModSettingsBindings.Global<ReviewPreferences, bool>(ModId, Key, p => p.RecordingEnabled, (p, v) => p.RecordingEnabled = v), () => true);
        var archiveMcr = ModSettingsBindings.WithDefault(
            ModSettingsBindings.Global<ReviewPreferences, bool>(ModId, Key, p => p.ArchiveCombatReplays, (p, v) => p.ArchiveCombatReplays = v), () => true);
        var archiveShop = ModSettingsBindings.WithDefault(
            ModSettingsBindings.Global<ReviewPreferences, bool>(ModId, Key, p => p.ArchiveShopSnapshots, (p, v) => p.ArchiveShopSnapshots = v), () => true);

        var warmupBinding = ModSettingsBindings.WithDefault(
            ModSettingsBindings.Global<ReviewPreferences, WorkerWarmupMode>(ModId, Key, p => p.WarmupMode, (p, v) => p.WarmupMode = v), () => WorkerWarmupMode.OnReviewOpen);
        var idleBinding = ModSettingsBindings.WithDefault(
            ModSettingsBindings.Global<ReviewPreferences, int>(ModId, Key, p => p.WorkerIdleMinutes, (p, v) => p.WorkerIdleMinutes = v), () => 10);
        var workersBinding = ModSettingsBindings.WithDefault(
            ModSettingsBindings.Global<ReviewPreferences, int>(ModId, Key, p => p.DeepReplayWorkers, (p, v) => p.DeepReplayWorkers = v), () => 2);
        var timeScaleBinding = ModSettingsBindings.WithDefault(
            ModSettingsBindings.Global<ReviewPreferences, int>(ModId, Key, p => p.WorkerTimeScale, (p, v) => p.WorkerTimeScale = v), () => 24);
        var maxSecBinding = ModSettingsBindings.WithDefault(
            ModSettingsBindings.Global<ReviewPreferences, int>(ModId, Key, p => p.CombatReplayMaxSeconds, (p, v) => p.CombatReplayMaxSeconds = v), () => 180);

        var preferAdvisor = ModSettingsBindings.WithDefault(
            ModSettingsBindings.Global<ReviewPreferences, bool>(ModId, Key, p => p.PreferSpireAdvisor, (p, v) => p.PreferSpireAdvisor = v), () => true);
        var customPy = ModSettingsBindings.WithDefault(
            ModSettingsBindings.Global<ReviewPreferences, string>(ModId, Key, p => p.CustomPythonPath, (p, v) => p.CustomPythonPath = v ?? ""), () => "");
        var customModels = ModSettingsBindings.WithDefault(
            ModSettingsBindings.Global<ReviewPreferences, string>(ModId, Key, p => p.CustomModelsDir, (p, v) => p.CustomModelsDir = v ?? ""), () => "");

        var idleChoices = new[]
        {
            new ModSettingsChoiceOption<int>(5, Txt("5 分钟", "5 min")),
            new ModSettingsChoiceOption<int>(10, Txt("10 分钟（默认）", "10 min (Default)")),
            new ModSettingsChoiceOption<int>(30, Txt("30 分钟", "30 min")),
            new ModSettingsChoiceOption<int>(0, Txt("仅随游戏关闭退出", "Exit with game only")),
        };

        var workerCountChoices = new[]
        {
            new ModSettingsChoiceOption<int>(1, Txt("1 个 Worker（最省内存）", "1 Worker (Lowest RAM)")),
            new ModSettingsChoiceOption<int>(2, Txt("2 个 Worker（默认）", "2 Workers (Default)")),
            new ModSettingsChoiceOption<int>(3, Txt("3 个 Worker", "3 Workers")),
            new ModSettingsChoiceOption<int>(4, Txt("4 个 Worker（推荐高配）", "4 Workers (Fast)")),
            new ModSettingsChoiceOption<int>(6, Txt("6 个 Worker（极限并发）", "6 Workers (Max)")),
        };
        var timeScaleChoices = new[]
        {
            new ModSettingsChoiceOption<int>(8, Txt("8x（最保守）", "8x (Conservative)")),
            new ModSettingsChoiceOption<int>(16, Txt("16x（稳健）", "16x (Balanced)")),
            new ModSettingsChoiceOption<int>(24, Txt("24x（默认推荐）", "24x (Recommended)")),
            new ModSettingsChoiceOption<int>(32, Txt("32x（极速）", "32x (Fastest)")),
        };
        var maxSecChoices = new[]
        {
            new ModSettingsChoiceOption<int>(90, Txt("90 秒（1.5 分钟）", "90s (1.5 min)")),
            new ModSettingsChoiceOption<int>(180, Txt("180 秒（默认 3 分钟）", "180s (Default 3 min)")),
            new ModSettingsChoiceOption<int>(300, Txt("300 秒（5 分钟）", "300s (5 min)")),
            new ModSettingsChoiceOption<int>(600, Txt("600 秒（10 分钟）", "600s (10 min)")),
        };

        RitsuLibFramework.RegisterModSettings(ModId, page => page
            .WithModDisplayName(Txt("SpireReview 赛后复盘", "SpireReview"))
            .WithTitle(Txt("SpireReview 设置", "SpireReview Settings"))
            .AddSection("recording", section => section
                .WithTitle(Txt("录制与归档", "Recording & Archiving"))
                .AddToggle("recording_enabled", Txt("启用对局录制", "Enable Run Recording"), recEnabled,
                    Txt("单人对局中记录公开局面与玩家操作，供赛后复盘分析。", "Record public observations and actions in single-player runs for post-game review."))
                .AddToggle("archive_mcr", Txt("自动归档战斗录像 (.mcr)", "Archive Combat Replays (.mcr)"), archiveMcr,
                    Txt("每场战斗结束时留存起点录像，供「模型重打本场」使用。", "Save each combat's .mcr replay so the model can replay it from the start."))
                .AddToggle("archive_shop", Txt("自动归档商店进店快照", "Archive Shop Entry Snapshots"), archiveShop,
                    Txt("进店时留存商店起点快照，供送货员/大锅等随机商店用原生引擎推演。", "Save shop-entry state for native-engine simulation of Courier/Cauldron shops.")))
            .AddSection("worker", section => section
                .WithTitle(Txt("后台重打引擎 (Warm Worker)", "Background Replay Worker"))
                .AddEnumChoice("warmup_mode", Txt("后台引擎预热时机", "Worker Warmup Timing"), warmupBinding,
                    mode => mode switch
                    {
                        WorkerWarmupMode.OnReviewOpen => Txt("打开赛后复盘时预热（推荐）", "On Opening Review (Recommended)"),
                        WorkerWarmupMode.OnFirstClick => Txt("首次点击重打时启动", "On First Replay Click"),
                        _ => Txt("关闭预热", "Disabled")
                    },
                    Txt("提前在后台启动静音无窗口引擎并缓存模型，可将后续单场重打压至 5~8 秒。", "Pre-warm the muted headless engine and model cache for ~5-8s replays."))
                .AddChoice("idle_minutes", Txt("空闲自动退出时间", "Idle Auto-Shutdown"), idleBinding, idleChoices,
                    Txt("后台引擎长时间无任务时自动关闭释放内存；关闭游戏时也会自动退出。", "Automatically stop the worker after inactivity (also exits when the game closes)."))
                .AddChoice("deep_workers", Txt("后台最大并发 Worker 数", "Max Background Workers"), workersBinding, workerCountChoices,
                    Txt("统一 Worker 池上限：平时预热仅常驻 1 个引擎，进行深度回合分析时按需扩容至该上限并共享同一份模型权重，结束后自动缩容回 1 个；单场接管与商店推演始终最高优先级抢占。", "Unified worker pool cap: keeps 1 warm worker at idle, scales up during deep turn analysis (sharing 1 loaded model), and shrinks back to 1 when done. Interactive replays always preempt batch jobs."))
                .AddChoice("worker_time_scale", Txt("后台引擎加速倍率 (time_scale)", "Worker Time Scale"), timeScaleBinding, timeScaleChoices,
                    Txt("控制无头引擎播放动画与结算的倍速。倍率越高重打越快（24x 约比 8x 快 1.8 倍）。", "Speed multiplier for headless engine replay (24x is ~1.8x faster than 8x)."))
                .AddChoice("combat_max_seconds", Txt("单场重打总时长上限", "Single Combat Replay Time Limit"), maxSecBinding, maxSecChoices,
                    Txt("防止极长战斗或意外循环无限占住引擎。若长 Boss 战超时，可调大此上限后重新推演。", "Safety cap for a single full-combat replay. Increase if a long boss fight hits the limit.")))
            .AddSection("environment", section => section
                .WithTitle(Txt("推理环境与自动探测", "Inference Environment"))
                .AddInfoCard("env_status", Txt("当前检测状态", "Detected Environment"),
                    ModSettingsText.Dynamic(EnvironmentResolver.DescribeStatus))
                .AddToggle("prefer_advisor", Txt("优先自动复用 SpireAdvisor 环境", "Auto-Reuse SpireAdvisor Environment"), preferAdvisor,
                    Txt("若已安装并配置 SpireAdvisor，自动复用其 Python 环境与模型权重目录。", "Automatically reuse SpireAdvisor's Python environment and checkpoints when installed."))
                .AddString("custom_python", Txt("自定义 Python 路径（留空自动探测）", "Custom Python Path (Optional)"), customPy,
                    Txt("例如 D:\\Programs\\Python\\Python310\\python.exe", "e.g. C:\\Python310\\python.exe"))
                .AddString("custom_models", Txt("自定义权重目录（留空自动探测）", "Custom Checkpoints Folder (Optional)"), customModels,
                    Txt("包含各角色 .pt 权重文件的目录路径。", "Folder containing character .pt checkpoint files."))
                .AddButton("refresh_env", Txt("刷新环境检测", "Refresh Detection"), Txt("重新检测", "Refresh"),
                    host => host.RequestRefresh(), ModSettingsButtonTone.Normal))
            .AddSection("storage", section => section
                .WithTitle(Txt("本地存储空间与清理", "Storage Usage & Cleanup"))
                .AddInfoCard("storage_usage", Txt("当前存档占用明细", "Current Profile Disk Usage"),
                    ModSettingsText.Dynamic(StorageManager.DescribeUsage))
                .AddButton("clear_mcr", Txt("清理战斗录像 (.mcr)", "Clear Combat Replays (.mcr)"), Txt("清理录像", "Clear"),
                    host => { StorageManager.ClearCombatReplays(); host.RequestRefresh(); }, ModSettingsButtonTone.Danger,
                    Txt("删除已归档的战斗 .mcr（不影响已生成的复盘报告与原始对局日志）。", "Delete archived .mcr files (journals and existing reports are kept)."))
                .AddButton("clear_shops", Txt("清理商店进店快照", "Clear Shop Snapshots"), Txt("清理快照", "Clear"),
                    host => { StorageManager.ClearShopSnapshots(); host.RequestRefresh(); }, ModSettingsButtonTone.Danger,
                    Txt("删除已归档的商店 .run.json 快照。", "Delete archived shop .run.json snapshots."))
                .AddButton("clear_reports", Txt("清理复盘与重打报告缓存", "Clear Report & Replay Caches"), Txt("清理缓存", "Clear"),
                    host => { StorageManager.ClearReportCache(); host.RequestRefresh(); }, ModSettingsButtonTone.Danger,
                    Txt("删除已生成的复盘 JSON 与模型重打缓存（原始日志保留，下次打开可重算）。", "Delete cached review & replay JSONs (recomputable from kept journals)."))
                .AddButton("clear_legacy", Txt("清理早期旧版归档 (legacy)", "Clear Legacy Archive"), Txt("清理旧档", "Clear"),
                    host => { StorageManager.ClearLegacyFiles(); host.RequestRefresh(); }, ModSettingsButtonTone.Normal,
                    Txt("删除早期测试遗留在 legacy/ 目录的碎片文件。", "Delete old test files archived under legacy/."))));
    }
}
