using Godot;

namespace SpireReview;

internal static class ReviewTheme
{
    // Native STS2 dark slate, gold trim, and parchment cream palette
    internal static readonly Color Backdrop = new(0.02f, 0.04f, 0.06f, 0.82f);
    internal static readonly Color PanelBg = new("0F1B24");
    internal static readonly Color PanelHeaderBg = new("13232F");
    internal static readonly Color CardBg = new("162734");
    internal static readonly Color CardInnerBg = new("1C3140");
    internal static readonly Color CardBorder = new("2B4454");
    internal static readonly Color GoldBorder = new("A6894A");
    internal static readonly Color Gold = new("EFC851");
    internal static readonly Color Cream = new("FFF6E2");
    internal static readonly Color Muted = new("9AB3C2");
    internal static readonly Color Subtle = new("6F8B9C");
    internal static readonly Color Aqua = new("2AEBBE");
    internal static readonly Color PlayerBlue = new("73C7F0");
    internal static readonly Color ModelPurple = new("CE9FF8");
    internal static readonly Color AgreeGreen = new("7AD98C");
    internal static readonly Color DisagreeRed = new("FF6E6E");
    internal static readonly Color EnergyOrange = new("FFA938");
    internal static readonly Color HpRed = new("F26868");
    internal static readonly Color BlockBlue = new("6CB6EE");

    internal static Font? FindGameFont(Node? host)
    {
        if (host == null) return null;
        var queue = new Queue<Node>();
        queue.Enqueue(host);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node is Label lbl)
            {
                var font = lbl.GetThemeFont("font");
                if (font != null) return font;
            }
            if (node is RichTextLabel rtl)
            {
                var font = rtl.GetThemeFont("normal_font");
                if (font != null) return font;
            }
            foreach (var child in node.GetChildren())
                queue.Enqueue(child);
        }
        return host is Control c ? c.GetThemeDefaultFont() : null;
    }

    internal static StyleBoxFlat Box(Color bg, Color? border = null, int radius = 8, int borderWidth = 1,
        int padH = 12, int padV = 8, int shadow = 0)
    {
        var style = new StyleBoxFlat
        {
            BgColor = bg,
            BorderColor = border ?? Colors.Transparent,
            BorderWidthLeft = border.HasValue ? borderWidth : 0,
            BorderWidthRight = border.HasValue ? borderWidth : 0,
            BorderWidthTop = border.HasValue ? borderWidth : 0,
            BorderWidthBottom = border.HasValue ? borderWidth : 0,
            CornerRadiusTopLeft = radius,
            CornerRadiusTopRight = radius,
            CornerRadiusBottomLeft = radius,
            CornerRadiusBottomRight = radius,
            ContentMarginLeft = padH,
            ContentMarginRight = padH,
            ContentMarginTop = padV,
            ContentMarginBottom = padV,
            ShadowSize = shadow,
            ShadowColor = shadow > 0 ? new Color(0, 0, 0, 0.55f) : Colors.Transparent,
            AntiAliasing = true
        };
        return style;
    }

    internal static Theme Create(Font? font)
    {
        var theme = new Theme();
        if (font != null) theme.DefaultFont = font;
        theme.DefaultFontSize = 15;

        theme.SetColor("font_color", "Label", Cream);

        var btnNormal = Box(new Color("1D3343"), new Color("385669"), radius: 6, borderWidth: 1, padH: 12, padV: 6);
        var btnHover = Box(new Color("264458"), Gold, radius: 6, borderWidth: 1, padH: 12, padV: 6);
        var btnPressed = Box(new Color("132430"), GoldBorder, radius: 6, borderWidth: 1, padH: 12, padV: 6);
        var btnDisabled = Box(new Color("131F28"), new Color("223440"), radius: 6, borderWidth: 1, padH: 12, padV: 6);

        foreach (string cls in new[] { "Button", "OptionButton" })
        {
            theme.SetStylebox("normal", cls, btnNormal);
            theme.SetStylebox("hover", cls, btnHover);
            theme.SetStylebox("pressed", cls, btnPressed);
            theme.SetStylebox("focus", cls, btnHover);
            theme.SetStylebox("disabled", cls, btnDisabled);
            theme.SetColor("font_color", cls, Cream);
            theme.SetColor("font_hover_color", cls, Gold);
            theme.SetColor("font_pressed_color", cls, Gold);
            theme.SetColor("font_focus_color", cls, Cream);
            theme.SetColor("font_disabled_color", cls, Subtle);
        }

        var popupBg = Box(PanelBg, GoldBorder, radius: 6, borderWidth: 1, padH: 6, padV: 6, shadow: 10);
        var popupHover = Box(new Color("244054"), GoldBorder, radius: 4, borderWidth: 1, padH: 8, padV: 4);
        theme.SetStylebox("panel", "PopupMenu", popupBg);
        theme.SetStylebox("hover", "PopupMenu", popupHover);
        theme.SetColor("font_color", "PopupMenu", Cream);
        theme.SetColor("font_hover_color", "PopupMenu", Gold);

        var scrollTrack = Box(new Color("0B141B"), null, radius: 4, borderWidth: 0, padH: 3, padV: 3);
        var scrollGrabber = Box(new Color("345266"), null, radius: 4, borderWidth: 0, padH: 3, padV: 3);
        var scrollGrabberHover = Box(GoldBorder, null, radius: 4, borderWidth: 0, padH: 3, padV: 3);
        foreach (string bar in new[] { "VScrollBar", "HScrollBar" })
        {
            theme.SetStylebox("scroll", bar, scrollTrack);
            theme.SetStylebox("grabber", bar, scrollGrabber);
            theme.SetStylebox("grabber_highlight", bar, scrollGrabberHover);
            theme.SetStylebox("grabber_pressed", bar, scrollGrabberHover);
        }

        return theme;
    }

    internal static (CanvasLayer Layer, VBoxContainer Body, Action Close) CreateOverlay(
        Node parent, string title, string? subtitle, Vector2 size, Theme theme, int layerOrder = 100, Action? onClose = null)
    {
        var layer = new CanvasLayer { Layer = layerOrder };
        parent.AddChild(layer);

        var root = new Control
        {
            Theme = theme,
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        root.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        layer.AddChild(root);

        void Close()
        {
            if (GodotObject.IsInstanceValid(layer)) layer.QueueFree();
            onClose?.Invoke();
        }

        var backdrop = new ColorRect
        {
            Color = Backdrop,
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        backdrop.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        backdrop.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left })
            {
                Close();
                backdrop.AcceptEvent();
            }
        };
        root.AddChild(backdrop);

        var viewport = parent.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1280, 720);
        var clamped = new Vector2(
            Math.Min(size.X, Math.Max(640, viewport.X - 32)),
            Math.Min(size.Y, Math.Max(460, viewport.Y - 24)));

        var shell = new PanelContainer
        {
            Size = clamped,
            Position = new Vector2(Math.Max(8, (viewport.X - clamped.X) * 0.5f), Math.Max(8, (viewport.Y - clamped.Y) * 0.5f)),
            CustomMinimumSize = new Vector2(Math.Min(720, clamped.X), Math.Min(480, clamped.Y)),
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        shell.AddThemeStyleboxOverride("panel", Box(PanelBg, GoldBorder, radius: 12, borderWidth: 2, padH: 0, padV: 0, shadow: 20));
        root.AddChild(shell);

        var outer = new VBoxContainer();
        outer.AddThemeConstantOverride("separation", 0);
        shell.AddChild(outer);

        // Header bar (draggable)
        var headerPanel = new PanelContainer
        {
            MouseDefaultCursorShape = Control.CursorShape.Move
        };
        headerPanel.AddThemeStyleboxOverride("panel", new StyleBoxFlat
        {
            BgColor = PanelHeaderBg,
            BorderColor = new Color("2A4252"),
            BorderWidthBottom = 1,
            CornerRadiusTopLeft = 10,
            CornerRadiusTopRight = 10,
            ContentMarginLeft = 20,
            ContentMarginRight = 16,
            ContentMarginTop = 10,
            ContentMarginBottom = 10
        });
        outer.AddChild(headerPanel);

        bool dragging = false;
        Vector2 dragOffset = Vector2.Zero;
        headerPanel.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton { ButtonIndex: MouseButton.Left } mb)
            {
                dragging = mb.Pressed;
                if (dragging) dragOffset = mb.GlobalPosition - shell.Position;
                headerPanel.AcceptEvent();
            }
            else if (dragging && ev is InputEventMouseMotion mm)
            {
                var vp = parent.GetViewport()?.GetVisibleRect().Size ?? viewport;
                var nextPos = mm.GlobalPosition - dragOffset;
                nextPos.X = Math.Clamp(nextPos.X, -(shell.Size.X - 180), vp.X - 180);
                nextPos.Y = Math.Clamp(nextPos.Y, 0, vp.Y - 56);
                shell.Position = nextPos;
                headerPanel.AcceptEvent();
            }
        };

        var headerRow = new HBoxContainer();
        headerRow.AddThemeConstantOverride("separation", 12);
        headerPanel.AddChild(headerRow);

        var titleBox = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        titleBox.AddThemeConstantOverride("separation", 12);
        headerRow.AddChild(titleBox);

        var titleLabel = MakeLabel(title, 20, Gold);
        titleBox.AddChild(titleLabel);

        if (!string.IsNullOrEmpty(subtitle))
        {
            var subLabel = MakeLabel(subtitle, 13, Muted);
            subLabel.VerticalAlignment = VerticalAlignment.Center;
            titleBox.AddChild(subLabel);
        }

        var headerActions = new HBoxContainer { Name = "HeaderActions" };
        headerActions.AddThemeConstantOverride("separation", 8);
        headerRow.AddChild(headerActions);

        var closeBtn = new Button { Text = ReviewI18n.T("✕ 关闭", "✕ Close"), CustomMinimumSize = new Vector2(88, 32) };
        closeBtn.Pressed += Close;
        headerRow.AddChild(closeBtn);

        // Body container
        var bodyMargin = new MarginContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        foreach (var (side, val) in new[] { ("left", 18), ("right", 18), ("top", 14), ("bottom", 16) })
            bodyMargin.AddThemeConstantOverride("margin_" + side, val);
        outer.AddChild(bodyMargin);

        var body = new VBoxContainer { SizeFlagsVertical = Control.SizeFlags.ExpandFill };
        body.AddThemeConstantOverride("separation", 10);
        bodyMargin.AddChild(body);

        // Bottom-right resize grip overlay
        var gripLayer = new Control
        {
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            SizeFlagsVertical = Control.SizeFlags.ExpandFill
        };
        shell.AddChild(gripLayer);
        var grip = new Control
        {
            CustomMinimumSize = new Vector2(18, 18),
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.Fdiagsize
        };
        grip.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomRight);
        grip.OffsetLeft = -18;
        grip.OffsetTop = -18;
        grip.OffsetRight = 0;
        grip.OffsetBottom = 0;
        grip.Draw += () =>
        {
            var c = new Color(GoldBorder.R, GoldBorder.G, GoldBorder.B, 0.7f);
            grip.DrawLine(new Vector2(6, 15), new Vector2(15, 6), c, 1.5f);
            grip.DrawLine(new Vector2(10, 15), new Vector2(15, 10), c, 1.5f);
        };
        bool resizing = false;
        Vector2 resizeOriginMouse = Vector2.Zero;
        Vector2 resizeOriginSize = Vector2.Zero;
        grip.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton { ButtonIndex: MouseButton.Left } mb)
            {
                resizing = mb.Pressed;
                if (resizing)
                {
                    resizeOriginMouse = mb.GlobalPosition;
                    resizeOriginSize = shell.Size;
                }
                grip.AcceptEvent();
            }
            else if (resizing && ev is InputEventMouseMotion mm)
            {
                var vp = parent.GetViewport()?.GetVisibleRect().Size ?? viewport;
                var delta = mm.GlobalPosition - resizeOriginMouse;
                float maxW = Math.Max(720, vp.X - shell.Position.X - 8);
                float maxH = Math.Max(480, vp.Y - shell.Position.Y - 8);
                shell.Size = new Vector2(
                    Math.Clamp(resizeOriginSize.X + delta.X, 720, maxW),
                    Math.Clamp(resizeOriginSize.Y + delta.Y, 480, maxH));
                grip.AcceptEvent();
            }
        };
        gripLayer.AddChild(grip);

        root.GuiInput += ev =>
        {
            if (ev is InputEventKey { Pressed: true, Keycode: Key.Escape })
            {
                Close();
                root.AcceptEvent();
            }
        };

        return (layer, body, Close);
    }

    internal static Label MakeLabel(string text, int fontSize = 15, Color? color = null, bool wrap = false)
    {
        var label = new Label { Text = text };
        label.AddThemeFontSizeOverride("font_size", fontSize);
        if (color.HasValue) label.AddThemeColorOverride("font_color", color.Value);
        if (wrap)
        {
            label.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            label.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        }
        return label;
    }

    internal static PanelContainer MakeCard(Color? bg = null, Color? border = null, int padH = 14, int padV = 10)
    {
        var panel = new PanelContainer();
        panel.AddThemeStyleboxOverride("panel", Box(bg ?? CardBg, border ?? CardBorder, radius: 8, borderWidth: 1, padH: padH, padV: padV));
        return panel;
    }

    internal static PanelContainer MakePill(string text, Color accent, int fontSize = 13, Color? bgOverride = null)
    {
        var bg = bgOverride ?? new Color(accent.R, accent.G, accent.B, 0.16f);
        var border = new Color(accent.R, accent.G, accent.B, 0.55f);
        var pill = new PanelContainer();
        pill.AddThemeStyleboxOverride("panel", Box(bg, border, radius: 6, borderWidth: 1, padH: 9, padV: 3));
        pill.AddChild(MakeLabel(text, fontSize, accent));
        return pill;
    }

    internal static PanelContainer MakeProbabilityRow(string text, double probability, bool isPlayer, bool isRecommended)
    {
        var accent = isRecommended && isPlayer ? AgreeGreen
            : isRecommended ? ModelPurple
            : isPlayer ? PlayerBlue
            : Muted;
        var bg = isRecommended || isPlayer ? new Color(accent.R, accent.G, accent.B, 0.10f) : CardInnerBg;
        var border = isRecommended || isPlayer ? new Color(accent.R, accent.G, accent.B, 0.45f) : CardBorder;

        var rowCard = new PanelContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        rowCard.AddThemeStyleboxOverride("panel", Box(bg, border, radius: 6, borderWidth: 1, padH: 10, padV: 6));

        var vbox = new VBoxContainer();
        vbox.AddThemeConstantOverride("separation", 4);
        rowCard.AddChild(vbox);

        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 8);
        vbox.AddChild(top);

        var nameLbl = MakeLabel(text, 14, isRecommended || isPlayer ? Cream : Muted, wrap: true);
        top.AddChild(nameLbl);

        if (isRecommended) top.AddChild(MakePill(ReviewI18n.T("模型首选", "Model Top"), ModelPurple, 11));
        if (isPlayer) top.AddChild(MakePill(ReviewI18n.T("我的选择", "Mine"), PlayerBlue, 11));

        var pctLbl = MakeLabel($"{probability:P1}", 14, accent);
        pctLbl.HorizontalAlignment = HorizontalAlignment.Right;
        pctLbl.CustomMinimumSize = new Vector2(56, 0);
        top.AddChild(pctLbl);

        // Bar track + fill
        var track = new Control { CustomMinimumSize = new Vector2(0, 6), SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        float ratio = (float)Math.Clamp(probability, 0.0, 1.0);
        track.Draw += () =>
        {
            var rect = new Rect2(Vector2.Zero, track.Size);
            track.DrawRect(rect, new Color(1, 1, 1, 0.08f));
            if (ratio > 0.002f)
                track.DrawRect(new Rect2(Vector2.Zero, new Vector2(track.Size.X * ratio, track.Size.Y)), accent);
        };
        vbox.AddChild(track);

        return rowCard;
    }

    internal static void FitButtonText(Button btn, int baseFontSize = 14, int minFontSize = 10, int reservePx = 0)
    {
        if (!GodotObject.IsInstanceValid(btn)) return;
        float width = Math.Max(btn.Size.X, btn.CustomMinimumSize.X);
        if (width <= 0) return;
        int pad = reservePx > 0 ? reservePx : (btn is OptionButton ? 44 : 20);
        float avail = width - pad;
        if (avail <= 8) return;
        var font = btn.GetThemeFont("font");
        if (font == null) return;
        string text = btn.Text ?? "";
        int chosen = baseFontSize;
        while (chosen > minFontSize && font.GetStringSize(text, HorizontalAlignment.Left, -1, chosen).X > avail)
            chosen--;
        btn.AddThemeFontSizeOverride("font_size", chosen);
    }

    internal static Button MakeAccentButton(string text, Color accent)
    {
        var btn = new Button { Text = text, FocusMode = Control.FocusModeEnum.None };
        var normal = Box(new Color(accent.R, accent.G, accent.B, 0.18f), new Color(accent.R, accent.G, accent.B, 0.65f), 6, 1, 12, 6);
        var hover = Box(new Color(accent.R, accent.G, accent.B, 0.30f), accent, 6, 1, 12, 6);
        btn.AddThemeStyleboxOverride("normal", normal);
        btn.AddThemeStyleboxOverride("hover", hover);
        btn.AddThemeStyleboxOverride("focus", normal);
        btn.AddThemeColorOverride("font_color", Cream);
        btn.AddThemeColorOverride("font_hover_color", Colors.White);
        return btn;
    }
}
