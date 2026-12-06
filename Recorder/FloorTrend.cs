using Godot;
using System.Text.Json;

namespace SpireReviewRecorder;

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
            var first = floors[n-1].FirstStep;
            double? estimate = null;
            string? segment = HistoryReader.Get(s, "segment").GetStringOrNull();
            // Only the last observation on a floor can represent its departure.
            if (HistoryReader.Get(s, "kind").ToString() == "Map" &&
                HistoryReader.Get(s, "status").ToString() == "analyzed" &&
                s.TryGetProperty("estimatedPwin", out var v) && v.ValueKind == JsonValueKind.Number &&
                v.TryGetDouble(out var value) && value is >= 0 and <= 1)
            {
                var actual = HistoryReader.Get(s, "actual", "status").ToString();
                // Earlier reports can lack the vote callback. The next floor still verifies
                // the timing of this observation, independently of which route was taken.
                bool nextFloor = i+1 < steps.Length && segment != null &&
                    HistoryReader.Get(steps[i+1], "segment").ToString() == segment &&
                    HistoryReader.Get(steps[i+1], "floor").ToString() == (n+1).ToString();
                if (actual == "confirmed" || (actual == "unconfirmed_execution" && nextFloor))
                    estimate = value;
            }
            floors[n-1] = new Floor(first < 0 ? i : first, estimate, segment);
        }
        return floors;
    }

    private static string? GetStringOrNull(this JsonElement e) =>
        e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    internal static Action<int> Add(VBoxContainer parent, Floor[] floors, string outcome, Action<int> jump)
    {
        var heading = new Label { Text = $"逐层胜率估计　·　选下一间房前　　末层 {floors.Length} · {outcome}" };
        parent.AddChild(heading);
        if (floors.Length == 0 || floors.All(f => f.Estimate == null))
        {
            parent.AddChild(new Label { Text = "这份报告没有可确认的层末估值。" });
            return _ => { };
        }

        var plot = new Control { CustomMinimumSize = new Vector2(0, 116), MouseFilter = Control.MouseFilterEnum.Stop };
        parent.AddChild(plot);
        var hint = new Label();
        parent.AddChild(hint);
        int selected = -1, hover = -1;
        const float left = 50, top = 8, bottom = 25, right = 17;
        float Span() => Math.Max(1, plot.Size.X - left - right);
        float X(int i) => left + (floors.Length == 1 ? 0.5f : i / (float)(floors.Length-1)) * Span();
        float Y(double value) => top + (float)(1-value) * (plot.Size.Y - top - bottom);
        int Index(float x) => Math.Clamp((int)Math.Round((x-left) / Span() * (floors.Length-1)), 0, floors.Length-1);
        void Refresh()
        {
            int i = hover >= 0 ? hover : selected;
            string value = i >= 0 && floors[i].Estimate is double v ? v.ToString("P1") : "无层末估值";
            hint.Text = i < 0 ? "点击楼层查看决策" : $"第 {i+1} 层　{value}" +
                (i == floors.Length-1 ? $"　·　{outcome}" : "") +
                (floors[i].FirstStep < 0 ? "　·　无步骤记录" : "　·　点击查看本层决策");
            plot.QueueRedraw();
        }
        plot.Draw += () =>
        {
            var font = plot.GetThemeDefaultFont();
            var muted = new Color("aaa89d");
            var line = new Color("87cbb7");
            foreach (var tick in new[] { 0, 50, 100 })
            {
                float y = Y(tick/100.0);
                plot.DrawLine(new Vector2(left,y), new Vector2(plot.Size.X-right,y), new Color(1,1,1,0.17f));
                plot.DrawString(font, new Vector2(0,y+5), tick+"%", HorizontalAlignment.Right, left-7, 14, muted);
            }
            int focus = hover >= 0 ? hover : selected;
            float lastLabel = -100;
            for (int i=0; i<floors.Length; i++)
            {
                float x = X(i);
                if (i == focus) plot.DrawLine(new Vector2(x,top), new Vector2(x,Y(0)), muted, 1);
                if (floors[i].Estimate is double v)
                {
                    var pos = new Vector2(x,Y(v));
                    if (i > 0 && floors[i-1].Estimate is double prev && floors[i-1].Segment == floors[i].Segment)
                        plot.DrawLine(new Vector2(X(i-1),Y(prev)), pos, line, 2, true);
                    plot.DrawCircle(pos, i==focus ? 5 : 3, i==focus ? Colors.White : line);
                }
                if (i==floors.Length-1 || (x-lastLabel>=38 && X(floors.Length-1)-x>=38))
                {
                    plot.DrawString(font, new Vector2(x-14,plot.Size.Y-3), (i+1).ToString(), HorizontalAlignment.Center, 28, 14, muted);
                    lastLabel=x;
                }
            }
        };
        plot.GuiInput += input =>
        {
            if (input is InputEventMouseMotion move) { hover=Index(move.Position.X); Refresh(); }
            if (input is InputEventMouseButton { Pressed:true, ButtonIndex:MouseButton.Left } click)
            {
                int i=Index(click.Position.X);
                if (floors[i].FirstStep>=0) jump(floors[i].FirstStep);
                plot.AcceptEvent();
            }
        };
        plot.MouseExited += () => { hover=-1; Refresh(); };
        return floor => { selected = floor>=1 && floor<=floors.Length ? floor-1 : -1; Refresh(); };
    }
}
