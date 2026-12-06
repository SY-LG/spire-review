using Godot;
using System.Text.Json;

namespace SpireReview;

internal static class FloorTrend
{
    internal sealed record Floor(int FirstStep, double? Estimate, string? Segment);

    internal static Floor[] Read(JsonElement[] steps, int finalFloor)
    {
        var floors = Enumerable.Repeat(new Floor(-1, null, null), finalFloor).ToArray();
        for (int i = 0; i < steps.Length; i++)
        {
            var s = steps[i];
            if (!s.TryGetProperty("floor", out var f) || f.ValueKind != JsonValueKind.Number ||
                !f.TryGetInt32(out int n) || n < 1 || n > floors.Length) continue;
            var first = floors[n - 1].FirstStep;
            double? estimate = null;
            string? segment = StepFormatter.Get(s, "segment").GetStringOrNull();
            if (StepFormatter.Get(s, "kind").ToString() == "Map" &&
                StepFormatter.Get(s, "status").ToString() == "analyzed" &&
                s.TryGetProperty("estimatedPwin", out var v) && v.ValueKind == JsonValueKind.Number &&
                v.TryGetDouble(out var value) && value is >= 0 and <= 1)
            {
                var actual = StepFormatter.Get(s, "actual", "status").ToString();
                bool nextFloor = i + 1 < steps.Length && segment != null &&
                    StepFormatter.Get(steps[i + 1], "segment").ToString() == segment &&
                    StepFormatter.Get(steps[i + 1], "floor").ToString() == (n + 1).ToString();
                if (actual == "confirmed" || (actual == "unconfirmed_execution" && nextFloor))
                    estimate = value;
            }
            floors[n - 1] = new Floor(first < 0 ? i : first, estimate, segment);
        }
        return floors;
    }

    private static string? GetStringOrNull(this JsonElement e) =>
        e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    internal static Action<int> Add(VBoxContainer parent, Floor[] floors, string outcome, Action<int> jump)
    {
        var card = ReviewTheme.MakeCard(padH: 14, padV: 10);
        parent.AddChild(card);

        var box = new VBoxContainer();
        box.AddThemeConstantOverride("separation", 6);
        card.AddChild(box);

        var header = new HBoxContainer();
        header.AddThemeConstantOverride("separation", 10);
        box.AddChild(header);

        header.AddChild(ReviewTheme.MakeLabel(ReviewI18n.T("逐层胜率走势", "Floor Win-Rate Trend"), 14, ReviewTheme.Gold));
        var hint = ReviewTheme.MakeLabel(ReviewI18n.T("点击任意楼层跳转", "Click any floor to jump"), 13, ReviewTheme.Muted);
        hint.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        header.AddChild(hint);

        Color outcomeColor = outcome is "胜利" or "Victory" ? ReviewTheme.AgreeGreen
            : outcome is "落败" or "Defeat" ? ReviewTheme.DisagreeRed
            : ReviewTheme.Muted;
        header.AddChild(ReviewTheme.MakePill(ReviewI18n.T($"末层 {floors.Length} · {outcome}", $"Floor {floors.Length} · {outcome}"), outcomeColor, 12));

        if (floors.Length == 0 || floors.All(f => f.Estimate == null))
        {
            box.AddChild(ReviewTheme.MakeLabel(ReviewI18n.T("这份报告没有可确认的层末胜率估值。", "No confirmed floor-end win-rate estimates in this report."), 13, ReviewTheme.Subtle));
            return _ => { };
        }

        var plot = new Control { CustomMinimumSize = new Vector2(0, 124), MouseFilter = Control.MouseFilterEnum.Stop };
        box.AddChild(plot);

        int selected = -1, hover = -1;
        const float left = 46, top = 12, bottom = 24, right = 18;
        float Span() => Math.Max(1, plot.Size.X - left - right);
        float X(int i) => left + (floors.Length == 1 ? 0.5f : i / (float)(floors.Length - 1)) * Span();
        float Y(double value) => top + (float)(1 - value) * (plot.Size.Y - top - bottom);
        int Index(float x) => Math.Clamp((int)Math.Round((x - left) / Span() * (floors.Length - 1)), 0, floors.Length - 1);

        void Refresh()
        {
            int i = hover >= 0 ? hover : selected;
            if (i < 0)
            {
                hint.Text = ReviewI18n.T("悬停查看估值 · 点击楼层跳转", "Hover for estimate · Click floor to jump");
            }
            else
            {
                string value = floors[i].Estimate is double v ? $"P(win) {v:P1}" : ReviewI18n.T("无层末估值", "No estimate");
                string suffix = floors[i].FirstStep < 0 ? ReviewI18n.T(" · 无步骤记录", " · No steps") : ReviewI18n.T(" · 点击查看本层", " · Click to view");
                hint.Text = ReviewI18n.T($"第 {i + 1} 层", $"Floor {i + 1}") + $" · {value}" + (i == floors.Length - 1 ? $" · {outcome}" : "") + suffix;
            }
            plot.QueueRedraw();
        }

        plot.Draw += () =>
        {
            var font = plot.GetThemeDefaultFont();
            var grid = new Color(1, 1, 1, 0.09f);
            var areaFill = new Color(ReviewTheme.Aqua.R, ReviewTheme.Aqua.G, ReviewTheme.Aqua.B, 0.13f);
            float baseY = Y(0);

            foreach (var tick in new[] { 0, 50, 100 })
            {
                float y = Y(tick / 100.0);
                plot.DrawLine(new Vector2(left, y), new Vector2(plot.Size.X - right, y), grid, 1);
                plot.DrawString(font, new Vector2(0, y + 4), tick + "%", HorizontalAlignment.Right, left - 8, 12, ReviewTheme.Subtle);
            }

            // Soft area fill under connected segments
            for (int i = 1; i < floors.Length; i++)
            {
                if (floors[i].Estimate is double curr && floors[i - 1].Estimate is double prev && floors[i - 1].Segment == floors[i].Segment)
                {
                    float x0 = X(i - 1), x1 = X(i);
                    var poly = new[] { new Vector2(x0, baseY), new Vector2(x0, Y(prev)), new Vector2(x1, Y(curr)), new Vector2(x1, baseY) };
                    plot.DrawColoredPolygon(poly, areaFill);
                }
            }

            int focus = hover >= 0 ? hover : selected;
            float lastLabel = -100;
            for (int i = 0; i < floors.Length; i++)
            {
                float x = X(i);
                if (i == focus)
                    plot.DrawLine(new Vector2(x, top), new Vector2(x, baseY), new Color(ReviewTheme.Gold.R, ReviewTheme.Gold.G, ReviewTheme.Gold.B, 0.55f), 1.5f);

                if (floors[i].Estimate is double v)
                {
                    var pos = new Vector2(x, Y(v));
                    if (i > 0 && floors[i - 1].Estimate is double prev && floors[i - 1].Segment == floors[i].Segment)
                        plot.DrawLine(new Vector2(X(i - 1), Y(prev)), pos, ReviewTheme.Aqua, 2.2f, true);
                    if (i == focus)
                    {
                        plot.DrawCircle(pos, 7, new Color(ReviewTheme.Gold.R, ReviewTheme.Gold.G, ReviewTheme.Gold.B, 0.28f));
                        plot.DrawCircle(pos, 4.5f, ReviewTheme.Gold);
                    }
                    else
                    {
                        plot.DrawCircle(pos, 3, ReviewTheme.Aqua);
                    }
                }

                if (i == floors.Length - 1 || (x - lastLabel >= 38 && X(floors.Length - 1) - x >= 38))
                {
                    plot.DrawString(font, new Vector2(x - 14, plot.Size.Y - 4), (i + 1).ToString(),
                        HorizontalAlignment.Center, 28, 12, i == focus ? ReviewTheme.Gold : ReviewTheme.Subtle);
                    lastLabel = x;
                }
            }
        };

        plot.GuiInput += input =>
        {
            if (input is InputEventMouseMotion move) { hover = Index(move.Position.X); Refresh(); }
            if (input is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left } click)
            {
                int i = Index(click.Position.X);
                if (floors[i].FirstStep >= 0) jump(floors[i].FirstStep);
                plot.AcceptEvent();
            }
        };
        plot.MouseExited += () => { hover = -1; Refresh(); };
        return floor => { selected = floor >= 1 && floor <= floors.Length ? floor - 1 : -1; Refresh(); };
    }
}
