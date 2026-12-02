using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using HarmonyLib;
using SpireReviewRecorder;

internal class Program
{
    static void Main(string[] args)
    {
        var directory = Path.GetFullPath(args[0]);
        AssemblyLoadContext.Default.Resolving += (context, name) => {
            var file = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(file) ? context.LoadFromAssemblyPath(file) : null;
        };
        JournalTest.Verify();
        Verify();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Verify()
    {
        var harmony = new Harmony("sylg.spirereview.test");
        try
        {
            harmony.PatchAll(typeof(Recorder).Assembly);
            foreach (var m in harmony.GetPatchedMethods()) Console.WriteLine($"{m.DeclaringType?.Name}.{m.Name}");
            if (harmony.GetPatchedMethods().Count() != 13) throw new Exception("Incomplete patch set");
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }
}


