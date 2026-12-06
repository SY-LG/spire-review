using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rooms;
using static SpireReview.StepFormatter;

namespace SpireReview;

internal static class HistoryMap
{
    private sealed record Point(int Row, int Col, string State, string Caption, Texture2D? Icon);

    private static Point ReadPoint(JsonElement node)
    {
        string kind = Get(node, "type").ToString();
        string caption = kind switch
        {
            "Monster" => "普通战斗",
            "Elite" => "精英",
            "Shop" => "商店",
            "RestSite" => "火堆",
            "Treasure" => "宝箱",
            "Ancient" => "先古",
            "Boss" => "首领",
            _ => "?"
        };
        string? path = null;
        if (kind == "Unknown" && Enum.TryParse<RoomType>(Get(node, "resolvedRoom").ToString(), out var room))
            path = NNormalMapPoint.UnknownIconPath(room);
        else if (kind is "Unknown" or "Monster" or "Elite" or "Shop" or "Treasure" or "RestSite" &&
                 Enum.TryParse<MapPointType>(kind, out var type))
            path = NNormalMapPoint.IconPath(NNormalMapPoint.IconName(type));
        Texture2D? icon = path != null && ResourceLoader.Exists(path) ? GD.Load<Texture2D>(path) : null;
        return new(Get(node, "row").GetInt32(), Get(node, "col").GetInt32(), Get(node, "state").ToString(), caption, icon);
    }

    internal static void Open(Node host, Theme theme, JsonElement step, string action, string recommendation)
    {
        var map = Get(step, "mapSnapshot");
        var points = Get(map, "nodes").EnumerateArray().Select(ReadPoint).ToArray();
        if (points.Length == 0) return;

        var targets = Get(map, "targets").EnumerateArray().ToArray();
        int Target(JsonElement row) =>
            row.ValueKind == JsonValueKind.Number && row.TryGetInt32(out int r) && (uint)r < targets.Length &&
            targets[r].ValueKind == JsonValueKind.Number ? targets[r].GetInt32() : -1;

        var actualRows = Get(step, "actual", "rows");
        int mine = Get(step, "actual", "status").ToString() == "confirmed" &&
            actualRows.ValueKind == JsonValueKind.Array && actualRows.GetArrayLength() == 1 ? Target(actualRows[0]) : -1;
        int model = Target(Get(step, "recommendedRow"));
        int current = Array.FindIndex(points, n => n.State == "current");
        var edges = Get(map, "edges").EnumerateArray().Select(e => (From: e[0].GetInt32(), To: e[1].GetInt32())).ToArray();

        var (_, body, _) = ReviewTheme.CreateOverlay(
            host,
            $"第 {Get(step, "floor")} 层 · 第 {Get(map, "actIndex").GetInt32() + 1} 幕地图",
            "选路时的公开路线快照",
            new Vector2(880, 720),
            theme,
            layerOrder: 105);

        // Legend & decision summary strip
        var legend = new HBoxContainer();
        legend.AddThemeConstantOverride("separation", 10);
        body.AddChild(legend);
        legend.AddChild(ReviewTheme.MakePill($"我的选择：{action}", ReviewTheme.PlayerBlue, 13));
        legend.AddChild(ReviewTheme.MakePill($"模型推荐：{recommendation}", ReviewTheme.ModelPurple, 13));
        if (mine >= 0 && mine == model)
            legend.AddChild(ReviewTheme.MakePill("选择一致", ReviewTheme.AgreeGreen, 13));
        legend.AddChild(ReviewTheme.MakePill("已走路径", ReviewTheme.Gold, 12));

        // Scrollable parchment-slate map board
        var board = ReviewTheme.MakeCard(new Color("121D24"), ReviewTheme.CardBorder, padH: 8, padV: 8);
        board.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        body.AddChild(board);

        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        board.AddChild(scroll);

        int top = points.Max(n => n.Row), bottom = points.Min(n => n.Row);
        int left = points.Min(n => n.Col), right = points.Max(n => n.Col);
        var plot = new Control
        {
            CustomMinimumSize = new Vector2(120 + (right - left) * 88, 100 + (top - bottom) * 66),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        scroll.AddChild(plot);

        Vector2 Position(int i) => new((plot.Size.X - (right - left) * 88) / 2 + (points[i].Col - left) * 88, 40 + (top - points[i].Row) * 66);
        Color past = ReviewTheme.Gold;
        Color player = ReviewTheme.PlayerBlue;
        Color ai = ReviewTheme.ModelPurple;
        Color both = ReviewTheme.AgreeGreen;
        Color Choice(int i) => i == mine && i == model ? both : i == mine ? player : ai;
        bool Traveled(int i) => points[i].State is "current" or "visited";

        plot.Draw += () =>
        {
            var font = plot.GetThemeDefaultFont();
            foreach (var (from, to) in edges)
            {
                var a = Position(from);
                var b = Position(to);
                bool visited = Traveled(from) && Traveled(to) && points[to].Row == points[from].Row + 1;
                bool choice = from == current && (to == mine || to == model);
                if (visited || choice)
                    plot.DrawLine(a, b, choice ? Choice(to) : past, 3.2f, true);
                else
                    plot.DrawDashedLine(a, b, new Color("4A5F6E"), 1.8f, 5);
            }

            for (int i = 0; i < points.Length; i++)
            {
                var n = points[i];
                var pos = Position(i);
                bool picked = i == mine || i == model;
                bool isCurrent = i == current;
                var ink = picked ? Choice(i) : Traveled(i) ? past : new Color("7A8E9B");

                if (picked || isCurrent)
                    plot.DrawCircle(pos, 24, new Color(ink.R, ink.G, ink.B, 0.24f));
                plot.DrawCircle(pos, 19, ink);
                plot.DrawCircle(pos, 16, new Color("E9DEC7"));
                if (n.Icon != null)
                    plot.DrawTextureRect(n.Icon, new Rect2(pos - new Vector2(14, 14), new Vector2(28, 28)), false);
                else
                    plot.DrawString(font, pos + new Vector2(-20, 5), n.Caption, HorizontalAlignment.Center, 40, 13, Colors.Black);

                string tag = isCurrent ? "当前位置"
                    : picked ? (i == mine && i == model ? "选择一致" : i == mine ? "我的选择" : "模型推荐")
                    : "";
                if (tag.Length > 0)
                {
                    var at = pos + new Vector2(-42, 35);
                    plot.DrawStringOutline(font, at, tag, HorizontalAlignment.Center, 84, 14, 4, new Color("0A1218"));
                    plot.DrawString(font, at, tag, HorizontalAlignment.Center, 84, 14, ink);
                }
            }
        };

        Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(scroll))
                scroll.ScrollVertical = (int)(Position(current >= 0 ? current : Array.FindIndex(points, n => n.Row == bottom)).Y - scroll.Size.Y * 0.68f);
        }).CallDeferred();
    }
}
