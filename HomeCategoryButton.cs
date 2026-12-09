using Godot;

// The button stays in the grid while its mouse-transparent face animates.
internal partial class HomeCategoryButton : Button
{
    private readonly Panel _face = new() { Name = "Face", MouseFilter = MouseFilterEnum.Ignore };
    private static readonly Color ClearWhite = new(1, 1, 1, 0);
    private readonly Panel _highlight = new() { MouseFilter = MouseFilterEnum.Ignore, Modulate = ClearWhite };
    private Tween? _motion;
    private bool _pointed, _keyboard, _raised;
    internal bool KeyboardNavigation => _keyboard;

    internal static StyleBoxTexture Slice(string asset, int margin)
    {
        var style = new StyleBoxTexture { Texture = GD.Load<Texture2D>($"res://UI/Home/{asset}.png") };
        foreach (var side in new[] { Side.Left, Side.Top, Side.Right, Side.Bottom })
            style.SetTextureMargin(side, margin);
        return style;
    }

    internal void Configure(string title, string asset, Font font, StyleBoxTexture tile)
    {
        AccessibilityName = title;
        FocusMode = FocusModeEnum.All;
        MouseDefaultCursorShape = CursorShape.PointingHand;
        SizeFlagsHorizontal = SizeFlags.ExpandFill;
        CustomMinimumSize = new Vector2(0, 54);
        var empty = new StyleBoxEmpty();
        foreach (string state in new[] { "normal", "hover", "pressed", "hover_pressed", "focus" })
            AddThemeStyleboxOverride(state, empty);
        _face.AddThemeStyleboxOverride("panel", tile);
        AddChild(_face);
        _face.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        var rim = new StyleBoxFlat { BgColor = new Color("afead009"), BorderColor = new Color("93e3cd"),
            ShadowColor = new Color("051c2266"), ShadowSize = 4, ShadowOffset = new Vector2(0, 3) };
        rim.SetBorderWidthAll(1);
        rim.SetCornerRadiusAll(9);
        _highlight.AddThemeStyleboxOverride("panel", rim);
        _face.AddChild(_highlight);
        _highlight.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var row = new HBoxContainer { MouseFilter = MouseFilterEnum.Ignore };
        row.AddThemeConstantOverride("separation", 9);
        _face.AddChild(row);
        row.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        row.OffsetLeft = 12;
        row.OffsetRight = -6;
        row.AddChild(new TextureRect { Texture = GD.Load<Texture2D>($"res://UI/Home/{asset}.png"),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            CustomMinimumSize = new Vector2(28, 28), MouseFilter = MouseFilterEnum.Ignore });
        var label = new Label { Text = title, MouseFilter = MouseFilterEnum.Ignore };
        label.AddThemeFontOverride("font", font);
        label.AddThemeFontSizeOverride("font_size", 16);
        label.AddThemeColorOverride("font_color", new Color("ecf7f6"));
        row.AddChild(label);
        MouseEntered += () => { _pointed = true; UpdateHighlight(); };
        MouseExited += () => { _pointed = false; UpdateHighlight(); };
        FocusEntered += UpdateHighlight;
        FocusExited += UpdateHighlight;
        VisibilityChanged += () => {
            if (IsVisibleInTree()) return;
            _pointed = _raised = false;
            _motion?.Kill();
            _face.Position = Vector2.Zero;
            _highlight.Modulate = ClearWhite;
        };
    }

    public override void _Input(InputEvent ev)
    {
        if (!IsVisibleInTree()) return;
        bool keyboard = ev switch {
            InputEventKey or InputEventJoypadButton => true,
            InputEventMouseMotion or InputEventMouseButton or InputEventScreenTouch => false,
            _ => _keyboard
        };
        if (keyboard == _keyboard) return;
        _keyboard = keyboard;
        UpdateHighlight();
    }

    private void UpdateHighlight()
    {
        bool active = _keyboard ? HasFocus() : _pointed;
        if (!IsVisibleInTree() || _raised == active) return;
        _raised = active;
        _motion?.Kill();
        _motion = CreateTween().SetParallel().SetTrans(Tween.TransitionType.Quad).SetEase(Tween.EaseType.Out);
        double duration = active ? 0.12 : 0.09;
        _motion.TweenProperty(_face, "position:y", active ? -3f : 0f, duration);
        _motion.TweenProperty(_highlight, "modulate:a", active ? 1f : 0f, duration);
    }
}
