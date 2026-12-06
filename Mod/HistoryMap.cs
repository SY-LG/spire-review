using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Acts;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rooms;
using static SpireReview.StepFormatter;

namespace SpireReview;

internal static class HistoryMap
{
    private sealed record Point(int Row, int Col, string State, string Kind, string Caption, Texture2D? Icon, Texture2D? Outline);

    private static Texture2D? LoadTex(string? path) =>
        !string.IsNullOrEmpty(path) && ResourceLoader.Exists(path) ? GD.Load<Texture2D>(path) : null;

    private static Texture2D? LoadMapDotTexture()
    {
        const string scenePath = "res://scenes/ui/map_dot.tscn";
        if (!ResourceLoader.Exists(scenePath)) return null;
        try
        {
            var packed = GD.Load<PackedScene>(scenePath);
            if (packed?.Instantiate() is TextureRect rect)
            {
                var tex = rect.Texture;
                rect.Free();
                return tex;
            }
        }
        catch { }
        return null;
    }

    private static ActModel ResolveAct(ModelId[] acts, int actIndex)
    {
        if ((uint)actIndex < acts.Length && ModelDb.GetByIdOrNull<ActModel>(acts[actIndex]) is { } matched)
            return matched;
        return actIndex switch
        {
            0 => ModelDb.Act<Overgrowth>(),
            1 => ModelDb.Act<Hive>(),
            _ => ModelDb.Act<Glory>()
        };
    }

    private static Point ReadPoint(JsonElement node)
    {
        string kind = Get(node, "type").ToString();
        string caption = kind switch
        {
            "Monster" => "战斗",
            "Elite" => "精英",
            "Shop" => "商店",
            "RestSite" => "火堆",
            "Treasure" => "宝箱",
            "Ancient" => "先古",
            "Boss" => "首领",
            _ => "?"
        };
        string? iconPath = null;
        string? outlinePath = null;
        if (kind == "Unknown" && Enum.TryParse<RoomType>(Get(node, "resolvedRoom").ToString(), out var room))
        {
            iconPath = NNormalMapPoint.UnknownIconPath(room);
            outlinePath = NNormalMapPoint.UnknownOutlinePath(room);
        }
        else if (kind is "Unknown" or "Monster" or "Elite" or "Shop" or "Treasure" or "RestSite" &&
                 Enum.TryParse<MapPointType>(kind, out var type))
        {
            string iconName = NNormalMapPoint.IconName(type);
            iconPath = NNormalMapPoint.IconPath(iconName);
            outlinePath = NNormalMapPoint.OutlinePath(iconName);
        }
        return new(
            Get(node, "row").GetInt32(),
            Get(node, "col").GetInt32(),
            Get(node, "state").ToString(),
            kind,
            caption,
            LoadTex(iconPath),
            LoadTex(outlinePath));
    }

    // Deterministic pseudo-random in [-1, 1] so map jitter never flickers on redraw
    private static float HashFloat(int a, int b, int salt)
    {
        unchecked
        {
            uint h = (uint)(a * 374761393 + b * 668265263 + salt * 2147483647);
            h = (h ^ (h >> 13)) * 1274126177u;
            h ^= h >> 16;
            return (h & 0xFFFF) / 32767.5f - 1.0f;
        }
    }

    internal static void Open(Node host, Theme theme, JsonElement step, ModelId[] acts, string action, string recommendation)
    {
        var map = Get(step, "mapSnapshot");
        var points = Get(map, "nodes").EnumerateArray().Select(ReadPoint).ToArray();
        if (points.Length == 0) return;

        int actIndex = Get(map, "actIndex").GetInt32();
        var act = ResolveAct(acts, actIndex);
        var topTex = LoadTex(act.MapTopBgPath);
        var midTex = LoadTex(act.MapMidBgPath);
        var botTex = LoadTex(act.MapBotBgPath);
        var dotTex = LoadMapDotTexture();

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

        string actTitle = Loc("acts", act.Id.Entry + ".title", $"第 {actIndex + 1} 幕");
        var (_, body, _) = ReviewTheme.CreateOverlay(
            host,
            $"第 {Get(step, "floor")} 层 · {actTitle} 地图",
            "选路时的公开路线快照",
            new Vector2(920, 740),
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

        // Scrollable native parchment map board
        var board = ReviewTheme.MakeCard(new Color("0D151B"), ReviewTheme.GoldBorder, padH: 6, padV: 6);
        board.SizeFlagsVertical = Control.SizeFlags.ExpandFill;
        body.AddChild(board);

        var scroll = new ScrollContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        board.AddChild(scroll);

        int top = points.Max(n => n.Row), bottom = points.Min(n => n.Row);
        int left = points.Min(n => n.Col), right = points.Max(n => n.Col);
        const float colStep = 94f;
        const float rowStep = 74f;
        const float padTop = 100f;
        const float padBottom = 96f;

        float minW = Math.Max(820f, 180f + (right - left) * colStep);
        float totalH = padTop + padBottom + (top - bottom) * rowStep;

        var plot = new Control
        {
            CustomMinimumSize = new Vector2(minW, totalH),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            MouseFilter = Control.MouseFilterEnum.Ignore
        };
        scroll.AddChild(plot);

        Vector2 Position(int i)
        {
            var p = points[i];
            float cx = (plot.Size.X - (right - left) * colStep) * 0.5f + (p.Col - left) * colStep;
            float cy = padTop + (top - p.Row) * rowStep;
            if (p.Kind is not ("Boss" or "Ancient"))
            {
                cx += HashFloat(p.Row, p.Col, actIndex * 31 + 7) * 14f;
                cy += HashFloat(p.Row, p.Col, actIndex * 31 + 19) * 12f;
            }
            return new Vector2(cx, cy);
        }

        Color bgParchment = act.MapBgColor;
        Color inkTraveled = act.MapTraveledColor;
        Color inkUntraveled = act.MapUntraveledColor;
        Color playerColor = new("1D8AD6");
        Color modelColor = new("8F46D6");
        Color bothColor = new("1F9E58");
        Color ChoiceInk(int i) => i == mine && i == model ? bothColor : i == mine ? playerColor : modelColor;
        Color ChoiceGlow(int i) => i == mine && i == model ? ReviewTheme.AgreeGreen : i == mine ? ReviewTheme.PlayerBlue : ReviewTheme.ModelPurple;
        bool Traveled(int i) => points[i].State is "current" or "visited";

        plot.Draw += () =>
        {
            var font = plot.GetThemeDefaultFont();
            float w = plot.Size.X;
            float h = plot.Size.Y;

            // 1. Draw native 3-slice parchment scroll background (Top / Mid / Bot)
            if (topTex != null && midTex != null && botTex != null)
            {
                float scale = w / Math.Max(1f, midTex.GetWidth());
                float topH = topTex.GetHeight() * scale;
                float botH = botTex.GetHeight() * scale;
                float midH = Math.Max(0f, h - topH - botH);
                plot.DrawTextureRect(topTex, new Rect2(0, 0, w, topH), false);
                if (midH > 0)
                    plot.DrawTextureRect(midTex, new Rect2(0, topH, w, midH), true);
                plot.DrawTextureRect(botTex, new Rect2(0, topH + midH, w, botH), false);
            }
            else
            {
                plot.DrawRect(new Rect2(0, 0, w, h), bgParchment);
            }

            // 2. Draw native dotted path edges
            foreach (var (from, to) in edges)
            {
                var a = Position(from);
                var b = Position(to);
                var delta = b - a;
                float dist = delta.Length();
                if (dist < 1f) continue;
                var dir = delta / dist;
                float angle = dir.Angle() + Mathf.Pi * 0.5f;

                bool visited = Traveled(from) && Traveled(to) && points[to].Row == points[from].Row + 1;
                bool isChoice = from == current && (to == mine || to == model);
                Color dotColor = isChoice ? ChoiceInk(to)
                    : visited ? inkTraveled
                    : inkUntraveled;

                float margin = 22f;
                float stepDist = isChoice ? 16f : 19f;
                int count = Math.Max(1, (int)((dist - margin * 2) / stepDist));
                for (int k = 0; k <= count; k++)
                {
                    float t = count == 0 ? 0.5f : (float)k / count;
                    float along = margin + t * Math.Max(0f, dist - margin * 2);
                    var pt = a + dir * along;
                    pt += new Vector2(
                        HashFloat(from * 97 + to, k, 11) * 1.8f,
                        HashFloat(from * 97 + to, k, 23) * 1.8f);

                    if (dotTex != null)
                    {
                        float dotScale = isChoice ? 0.52f : visited ? 0.48f : 0.40f;
                        float rot = angle + HashFloat(from, to * 13 + k, 37) * 0.12f;
                        plot.DrawSetTransform(pt, rot, new Vector2(dotScale, dotScale));
                        var half = dotTex.GetSize() * 0.5f;
                        plot.DrawTexture(dotTex, -half, dotColor);
                    }
                    else
                    {
                        plot.DrawCircle(pt, isChoice ? 4f : visited ? 3.2f : 2.3f, dotColor);
                    }
                }
                if (dotTex != null)
                    plot.DrawSetTransform(Vector2.Zero, 0f, Vector2.One);
            }

            // 3. Draw native map points (outline + icon + highlight rings)
            for (int i = 0; i < points.Length; i++)
            {
                var n = points[i];
                var pos = Position(i);
                bool picked = i == mine || i == model;
                bool isCurrent = i == current;
                bool traveled = Traveled(i);
                bool isSpecial = n.Kind is "Boss" or "Ancient";

                // Outer highlight halo for chosen / recommended / current
                if (picked)
                {
                    var glow = ChoiceGlow(i);
                    var ring = ChoiceInk(i);
                    plot.DrawCircle(pos, 27, new Color(glow.R, glow.G, glow.B, 0.34f));
                    plot.DrawArc(pos, 23, 0, Mathf.Tau, 32, ring, 3.2f, true);
                }
                else if (isCurrent)
                {
                    plot.DrawCircle(pos, 27, new Color(ReviewTheme.Gold.R, ReviewTheme.Gold.G, ReviewTheme.Gold.B, 0.32f));
                    plot.DrawArc(pos, 23, 0, Mathf.Tau, 32, new Color("8A2218"), 3.2f, true);
                }
                else if (traveled)
                {
                    // Hand-drawn style traveled ink ring
                    plot.DrawArc(pos, 20, 0.15f, Mathf.Tau - 0.1f, 24, new Color(inkTraveled.R, inkTraveled.G, inkTraveled.B, 0.72f), 2.2f, true);
                }

                if (n.Icon != null)
                {
                    float iconSize = isSpecial ? 46f : 34f;
                    var rect = new Rect2(pos - new Vector2(iconSize * 0.5f, iconSize * 0.5f), new Vector2(iconSize, iconSize));
                    if (n.Outline != null)
                        plot.DrawTextureRect(n.Outline, rect, false, bgParchment);
                    Color tint = picked || isCurrent || traveled
                        ? new Color(inkTraveled.R, inkTraveled.G, inkTraveled.B, 1f)
                        : new Color(inkTraveled.R, inkTraveled.G, inkTraveled.B, 0.62f);
                    plot.DrawTextureRect(n.Icon, rect, false, tint);
                }
                else
                {
                    // Boss / Ancient fallback badge styled in parchment ink
                    float r = isSpecial ? 24f : 17f;
                    plot.DrawCircle(pos, r, new Color(bgParchment.R, bgParchment.G, bgParchment.B, 0.92f));
                    plot.DrawArc(pos, r, 0, Mathf.Tau, 28, inkTraveled, isSpecial ? 2.8f : 1.8f, true);
                    plot.DrawString(font, pos + new Vector2(-28, 5), n.Caption, HorizontalAlignment.Center, 56, isSpecial ? 15 : 13, inkTraveled);
                }

                string tag = isCurrent ? "当前位置"
                    : picked ? (i == mine && i == model ? "选择一致" : i == mine ? "我的选择" : "模型推荐")
                    : "";
                if (tag.Length > 0)
                {
                    var tagColor = isCurrent ? ReviewTheme.Gold : ChoiceGlow(i);
                    var at = pos + new Vector2(-44, isSpecial ? 42 : 36);
                    plot.DrawStringOutline(font, at, tag, HorizontalAlignment.Center, 88, 14, 5, new Color("10161B"));
                    plot.DrawString(font, at, tag, HorizontalAlignment.Center, 88, 14, tagColor);
                }
            }
        };

        Callable.From(() =>
        {
            if (GodotObject.IsInstanceValid(scroll))
                scroll.ScrollVertical = Math.Max(0, (int)(Position(current >= 0 ? current : Array.FindIndex(points, n => n.Row == bottom)).Y - scroll.Size.Y * 0.65f));
        }).CallDeferred();
    }
}
