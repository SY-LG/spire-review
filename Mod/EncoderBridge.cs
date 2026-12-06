using Godot;
using SpireAdvisor.Decisions;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("PatchTest")]

namespace SpireAdvisor
{
    internal static class Entry
    {
        internal static Scanner? Loop { get; set; }
    }
}

namespace SpireAdvisor.Game
{
    internal static class Assist
    {
        public static List<T> FindAll<T>(Node start) where T : Node
        {
            List<T> found = new List<T>();
            Rec(start, found);
            return found;
        }

        private static void Rec<T>(Node n, List<T> found) where T : Node
        {
            if (!GodotObject.IsInstanceValid(n))
            {
                return;
            }
            if (n is T t)
            {
                found.Add(t);
            }
            foreach (Node c in n.GetChildren())
            {
                Rec(c, found);
            }
        }
    }
}
