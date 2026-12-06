using System.Text.Json;
using Godot;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Acts;
using MegaCrit.Sts2.Core.Models.Events;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rooms;
using static SpireReview.ReviewI18n;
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

    private static (Texture2D? Icon, Texture2D? Outline) ResolveAncientIcons(string? ancientEntry, int actIndex)
    {
        string entry = !string.IsNullOrEmpty(ancientEntry)
            ? ancientEntry
            : actIndex == 0 ? ModelDb.AncientEvent<Neow>().Id.Entry : "";
        if (string.IsNullOrEmpty(entry)) return (null, null);
        string slug = entry.ToLowerInvariant();
        string iconPath = ImageHelper.GetImagePath($"packed/map/ancients/ancient_node_{slug}.png");
        string outlinePath = ImageHelper.GetImagePath($"packed/map/ancients/ancient_node_{slug}_outline.png");
        return (LoadTex(iconPath), LoadTex(outlinePath));
    }

    private static (Texture2D? Icon, Texture2D? Outline) ResolveBossIcons(string? bossEntry)
    {
        if (string.IsNullOrEmpty(bossEntry)) return (null, null);
        try
        {
            var boss = ModelDb.AllEncounters.FirstOrDefault(e => e.Id.Entry == bossEntry);
            if (boss != null && !string.IsNullOrEmpty(boss.BossNodePath))
                return (LoadTex(boss.BossNodePath + ".png"), LoadTex(boss.BossNodePath + "_outline.png"));
        }
        catch { }
        return (null, null);
    }

    private static Point ReadPoint(JsonElement node, (Texture2D? Icon, Texture2D? Outline) ancientArt, (Texture2D? Icon, Texture2D? Outline) bossArt)
    {
        string kind = Get(node, "type").ToString();
        string caption = kind switch
        {
            "Monster" => T("战斗", "Monster"),
            "Elite" => T("精英", "Elite"),
            "Shop" => T("商店", "Shop"),
            "RestSite" => T("火堆", "Rest"),
            "Treasure" => T("宝箱", "Treasure"),
            "Ancient" => T("先古", "Ancient"),
            "Boss" => T("首领", "Boss"),
            _ => "?"
        };
        Texture2D? icon = null;
        Texture2D? outline = null;
        if (kind == "Ancient")
        {
            (icon, outline) = ancientArt;
        }
        else if (kind == "Boss")
        {
            (icon, outline) = bossArt;
        }
        else if (kind == "Unknown" && Enum.TryParse<RoomType>(Get(node, "resolvedRoom").ToString(), out var room))
        {
            icon = LoadTex(NNormalMapPoint.UnknownIconPath(room));
            outline = LoadTex(NNormalMapPoint.UnknownOutlinePath(room));
        }
        else if (kind is "Unknown" or "Monster" or "Elite" or "Shop" or "Treasure" or "RestSite" &&
                 Enum.TryParse<MapPointType>(kind, out var type))
        {
            string iconName = NNormalMapPoint.IconName(type);
            icon = LoadTex(NNormalMapPoint.IconPath(iconName));
            outline = LoadTex(NNormalMapPoint.OutlinePath(iconName));
        }
        return new(
            Get(node, "row").GetInt32(),
            Get(node, "col").GetInt32(),
            Get(node, "state").ToString(),
            kind,
            caption,
            icon,
            outline);
    }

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

    internal static void Open(Node host, Theme theme, JsonElement step, ModelId[] acts,
        string?[] actAncients, string?[] actBosses, string action, string recommendation)
    {
        var map = Get(step, "mapSnapshot");
        int actIndex = Get(map, "actIndex").GetInt32();
        var act = ResolveAct(acts, actIndex);
        var ancientArt = ResolveAncientIcons((uint)actIndex < actAncients.Length ? actAncients[actIndex] : null, actIndex);
        string? bossEntry = Get(map, "bossId") is { ValueKind: JsonValueKind.String } bid && !string.IsNullOrEmpty(bid.GetString())
            ? bid.GetString()
            : ((uint)actIndex < actBosses.Length ? actBosses[actIndex] : null);
        var bossArt = ResolveBossIcons(bossEntry);

        var points = Get(map, "nodes").EnumerateArray().Select(n => ReadPoint(n, ancientArt, bossArt)).ToArray();
        if (points.Length == 0) return;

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

        string actTitle = Loc("acts", act.Id.Entry + ".title", T($"第 {actIndex + 1} 幕", $"Act {actIndex + 1}"));
        var (_, body, _) = ReviewTheme.CreateOverlay(
            host,
            T($"第 {Get(step, "floor")} 层 · {actTitle} 地图", $"Floor {Get(step, "floor")} · {actTitle} Map"),
            T("选路时的公开路线快照", "Public map snapshot before route choice"),
            new Vector2(920, 740),
            theme,
            layerOrder: 105);

        // Legend & decision summary strip
        var legend = new HBoxContainer();
        legend.AddThemeConstantOverride("separation", 10);
        body.AddChild(legend);
        legend.AddChild(ReviewTheme.MakePill(T($"我的选择：{action}", $"Mine: {action}"), ReviewTheme.PlayerBlue, 13));
        legend.AddChild(ReviewTheme.MakePill(T($"模型推荐：{recommendation}", $"Model: {recommendation}"), ReviewTheme.ModelPurple, 13));
        if (mine >= 0 && mine == model)
            legend.AddChild(ReviewTheme.MakePill(T("选择一致", "Agreed"), ReviewTheme.AgreeGreen, 13));
        legend.AddChild(ReviewTheme.MakePill(T("已走路径", "Traveled"), ReviewTheme.Gold, 12));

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
        const float padTop = 108f;
        const float padBottom = 104f;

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

            // 1. Draw native 3-slice parchment scroll centered with uniform scale so seams align cleanly
            if (topTex != null && midTex != null && botTex != null)
            {
                float maxTexW = Math.Max(topTex.GetWidth(), Math.Max(midTex.GetWidth(), botTex.GetWidth()));
                float scale = w / Math.Max(1f, maxTexW);
                float topW = topTex.GetWidth() * scale;
                float topH = topTex.GetHeight() * scale;
                float midW = midTex.GetWidth() * scale;
                float botW = botTex.GetWidth() * scale;
                float botH = botTex.GetHeight() * scale;
                float midH = Math.Max(0f, h - topH - botH);

                plot.DrawTextureRect(topTex, new Rect2((w - topW) * 0.5f, 0, topW, topH), false);
                if (midH > 0)
                    plot.DrawTextureRect(midTex, new Rect2((w - midW) * 0.5f, topH, midW, midH), false);
                plot.DrawTextureRect(botTex, new Rect2((w - botW) * 0.5f, topH + midH, botW, botH), false);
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

                float margin = 24f;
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

            // 3. Draw native map points (use White tint on Icon so internal details remain crisp)
            for (int i = 0; i < points.Length; i++)
            {
                var n = points[i];
                var pos = Position(i);
                bool picked = i == mine || i == model;
                bool isCurrent = i == current;
                bool traveled = Traveled(i);
                bool isSpecial = n.Kind is "Boss" or "Ancient";

                float ringRadius = isSpecial ? 32f : 22f;
                if (picked)
                {
                    var glow = ChoiceGlow(i);
                    var ring = ChoiceInk(i);
                    plot.DrawCircle(pos, ringRadius + 5f, new Color(glow.R, glow.G, glow.B, 0.34f));
                    plot.DrawArc(pos, ringRadius + 1f, 0, Mathf.Tau, 32, ring, 3.2f, true);
                }
                else if (isCurrent)
                {
                    plot.DrawCircle(pos, ringRadius + 5f, new Color(ReviewTheme.Gold.R, ReviewTheme.Gold.G, ReviewTheme.Gold.B, 0.32f));
                    plot.DrawArc(pos, ringRadius + 1f, 0, Mathf.Tau, 32, new Color("8A2218"), 3.2f, true);
                }
                else if (traveled)
                {
                    plot.DrawArc(pos, ringRadius - 1f, 0.15f, Mathf.Tau - 0.1f, 24, new Color(inkTraveled.R, inkTraveled.G, inkTraveled.B, 0.72f), 2.2f, true);
                }

                if (n.Icon != null)
                {
                    float iconSize = isSpecial ? 56f : 36f;
                    var rect = new Rect2(pos - new Vector2(iconSize * 0.5f, iconSize * 0.5f), new Vector2(iconSize, iconSize));
                    if (n.Outline != null)
                        plot.DrawTextureRect(n.Outline, rect, false, bgParchment);
                    // Native NNormalMapPoint uses Colors.White for traveled/active icons and half-transparent white for untraveled
                    Color iconTint = picked || isCurrent || traveled
                        ? Colors.White
                        : new Color(1f, 1f, 1f, 0.72f);
                    plot.DrawTextureRect(n.Icon, rect, false, iconTint);
                }
                else
                {
                    float r = isSpecial ? 25f : 17f;
                    plot.DrawCircle(pos, r, new Color(bgParchment.R, bgParchment.G, bgParchment.B, 0.92f));
                    plot.DrawArc(pos, r, 0, Mathf.Tau, 28, inkTraveled, isSpecial ? 2.8f : 1.8f, true);
                    plot.DrawString(font, pos + new Vector2(-28, 5), n.Caption, HorizontalAlignment.Center, 56, isSpecial ? 15 : 13, inkTraveled);
                }

                string tag = isCurrent ? T("当前位置", "Current")
                    : picked ? (i == mine && i == model ? T("选择一致", "Agreed") : i == mine ? T("我的选择", "Mine") : T("模型推荐", "Model"))
                    : "";
                if (tag.Length > 0)
                {
                    var tagColor = isCurrent ? ReviewTheme.Gold : ChoiceGlow(i);
                    var at = pos + new Vector2(-46, isSpecial ? 46 : 36);
                    plot.DrawStringOutline(font, at, tag, HorizontalAlignment.Center, 92, 14, 5, new Color("10161B"));
                    plot.DrawString(font, at, tag, HorizontalAlignment.Center, 92, 14, tagColor);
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
