using System.Text.Json;
using static SpireReview.ReviewI18n;

namespace SpireReview;

internal sealed record ResolvedEnvironment(
    string PythonPath,
    string ModelsDir,
    string ResolverScript,
    string CombatReplayScript,
    string GameDir,
    string PythonSource,
    string ModelsSource);

internal static class EnvironmentResolver
{
    internal static ResolvedEnvironment Resolve()
    {
        var prefs = ReviewConfig.Current;
        string modDir = Path.GetDirectoryName(typeof(Recorder).Assembly.Location) ?? "";
        string modsRoot = Directory.GetParent(modDir)?.FullName ?? "";
        string localAppData = System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData);

        // Read local dev/build defaults from history-local.json if present
        string localPython = "", localModels = "", resolver = "", combatReplay = "", gameDir = "";
        string localConfig = Path.Combine(modDir, "history-local.json");
        if (File.Exists(localConfig))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(localConfig));
                var r = doc.RootElement;
                string Read(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                localPython = Read("python");
                localModels = Read("models");
                resolver = Read("resolver");
                combatReplay = Read("combatReplay");
                gameDir = Read("gameDir");
            }
            catch { }
        }

        if (string.IsNullOrEmpty(gameDir) && !string.IsNullOrEmpty(modsRoot))
            gameDir = Directory.GetParent(modsRoot)?.FullName ?? "";

        // Detect SpireAdvisor config & directories
        string advisorPython = "", advisorModels = "";
        if (prefs.PreferSpireAdvisor)
            (advisorPython, advisorModels) = DetectSpireAdvisor(modsRoot, localAppData);

        // Priority: 1. User custom setting -> 2. SpireAdvisor auto-detect -> 3. history-local.json
        string python = "", pythonSrc = T("未找到", "Not found");
        if (!string.IsNullOrWhiteSpace(prefs.CustomPythonPath) && File.Exists(prefs.CustomPythonPath.Trim()))
        {
            python = prefs.CustomPythonPath.Trim();
            pythonSrc = T("自定义路径", "Custom");
        }
        else if (!string.IsNullOrEmpty(advisorPython))
        {
            python = advisorPython;
            pythonSrc = T("复用 SpireAdvisor", "SpireAdvisor");
        }
        else if (!string.IsNullOrEmpty(localPython) && File.Exists(localPython))
        {
            python = localPython;
            pythonSrc = T("本地配置", "Local config");
        }

        string models = "", modelsSrc = T("未找到", "Not found");
        if (!string.IsNullOrWhiteSpace(prefs.CustomModelsDir) && HasCheckpoints(prefs.CustomModelsDir.Trim()))
        {
            models = prefs.CustomModelsDir.Trim();
            modelsSrc = T("自定义目录", "Custom");
        }
        else if (!string.IsNullOrEmpty(advisorModels))
        {
            models = advisorModels;
            modelsSrc = T("复用 SpireAdvisor", "SpireAdvisor");
        }
        else if (!string.IsNullOrEmpty(localModels) && HasCheckpoints(localModels))
        {
            models = localModels;
            modelsSrc = T("本地配置", "Local config");
        }

        return new ResolvedEnvironment(python, models, resolver, combatReplay, gameDir, pythonSrc, modelsSrc);
    }

    private static bool HasCheckpoints(string dir) =>
        Directory.Exists(dir) && Directory.EnumerateFiles(dir, "*.pt").Any();

    private static (string Python, string Models) DetectSpireAdvisor(string modsRoot, string localAppData)
    {
        string advisorData = Path.Combine(localAppData, "SpireAdvisor");
        string advisorMod = string.IsNullOrEmpty(modsRoot) ? "" : Path.Combine(modsRoot, "SpireAdvisor");

        var pythonCandidates = new List<string>();
        var modelCandidates = new List<string>();

        // Check SpireAdvisor.config.json in both mod dir and %LOCALAPPDATA%\SpireAdvisor
        foreach (string cfgDir in new[] { advisorMod, advisorData })
        {
            if (string.IsNullOrEmpty(cfgDir)) continue;
            string cfgPath = Path.Combine(cfgDir, "SpireAdvisor.config.json");
            if (!File.Exists(cfgPath)) continue;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
                var root = doc.RootElement;
                if (root.TryGetProperty("server_python", out var py) && py.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(py.GetString()))
                    pythonCandidates.Add(py.GetString()!.Trim());
                if (root.TryGetProperty("models_dir", out var md) && md.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(md.GetString()))
                    modelCandidates.Add(md.GetString()!.Trim());
            }
            catch { }
        }

        // Standard SpireAdvisor managed server paths
        pythonCandidates.Add(Path.Combine(advisorData, ".venv", "Scripts", "python.exe"));
        pythonCandidates.Add(Path.Combine(advisorData, "python", "python.exe"));
        modelCandidates.Add(Path.Combine(advisorData, "models"));
        if (!string.IsNullOrEmpty(advisorMod))
        {
            pythonCandidates.Add(Path.Combine(advisorMod, ".venv", "Scripts", "python.exe"));
            modelCandidates.Add(Path.Combine(advisorMod, "models"));
        }

        string foundPy = pythonCandidates.FirstOrDefault(File.Exists) ?? "";
        string foundModels = modelCandidates.FirstOrDefault(HasCheckpoints) ?? "";
        return (foundPy, foundModels);
    }

    internal static string DescribeStatus()
    {
        var env = Resolve();
        int ptCount = !string.IsNullOrEmpty(env.ModelsDir) && Directory.Exists(env.ModelsDir)
            ? Directory.EnumerateFiles(env.ModelsDir, "*.pt").Count() : 0;
        string pyLine = string.IsNullOrEmpty(env.PythonPath)
            ? T("Python：未检测到（请在下方手动指定或安装 SpireAdvisor）", "Python: Not found (configure below or install SpireAdvisor)")
            : T($"Python：已就绪（{env.PythonSource}）\n  {env.PythonPath}", $"Python: Ready ({env.PythonSource})\n  {env.PythonPath}");
        string modelLine = string.IsNullOrEmpty(env.ModelsDir)
            ? T("权重目录：未检测到 .pt 文件", "Models: No .pt checkpoints found")
            : T($"权重目录：已就绪（{env.ModelsSource}，共 {ptCount} 个权重）\n  {env.ModelsDir}",
                $"Models: Ready ({env.ModelsSource}, {ptCount} checkpoints)\n  {env.ModelsDir}");
        return pyLine + "\n" + modelLine;
    }
}
