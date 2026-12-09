using Godot;
using System;

// The overlay ignores input everywhere except the handle and the open menu.
internal partial class FloatingDebugMenu : Control
{
    private const string PlacementFile = "user://debug_home.cfg";
    private const float Margin = 12;
    private const float Gap = 14;
    private const int HeaderGap = 6;
    private const int PageGutter = 4;
    private const int TopPadding = 16, BottomPadding = 12;
    private readonly Panel _handle = new() { Name = "DebugHome", MouseDefaultCursorShape = CursorShape.PointingHand };
    private readonly Control _dismiss = new() { Visible = false };
    private readonly PanelContainer _panel = new() { Name = "DebugMenu", Visible = false };
    private readonly TextureRect _icon = new() { MouseFilter = MouseFilterEnum.Ignore,
        ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered };
    private readonly ScrollContainer _scroll = new() { Name = "PageViewport", FollowFocus = true,
        HorizontalScrollMode = ScrollContainer.ScrollMode.ShowNever, VerticalScrollMode = ScrollContainer.ScrollMode.Auto };
    private VBoxContainer? _pages;
    private Tween? _handleTween;
    private bool _pointed;
    internal VBoxContainer Content { get; } = new();
    internal Action? Opening { get; set; }
    internal bool IsOpen => _panel.Visible;
    private Vector2 _placement = new(1, 0.62f);
    private Vector2 _press, _offset;
    private bool _pressed, _dragging, _savePlacement;

    public void Initialize(bool savePlacement)
    {
        _savePlacement = savePlacement;
        if (savePlacement && FileAccess.FileExists(PlacementFile)) {
            using var config = new ConfigFile();
            if (config.Load(PlacementFile) == Error.Ok) {
                var value = config.GetValue("home", "placement", _placement);
                if (value.VariantType == Variant.Type.Vector2 && value.AsVector2().IsFinite())
                    _placement = value.AsVector2().Clamp(Vector2.Zero, Vector2.One);
            }
        }
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_dismiss);
        _dismiss.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _dismiss.GuiInput += ev => {
            if (ev is InputEventMouseButton { ButtonIndex: MouseButton.Left, Pressed: true }) {
                _dismiss.AcceptEvent();
                Close();
            }
        };
        AddChild(_panel);
        var shell = HomeCategoryButton.Slice("panel-shell", 16);
        shell.ContentMarginLeft = shell.ContentMarginRight = 18;
        shell.ContentMarginTop = TopPadding;
        shell.ContentMarginBottom = BottomPadding;
        _panel.AddThemeStyleboxOverride("panel", shell);
        _panel.AddChild(Content);
        Content.AddThemeConstantOverride("separation", HeaderGap);
        AddChild(_handle);
        _handle.Size = new Vector2(50, 50);
        _handle.TooltipText = "水流控制台 · 点按打开，拖动放置";
        _handle.AccessibilityName = "水流控制台";
        _handle.FocusMode = FocusModeEnum.All;
        _handle.AddThemeStyleboxOverride("panel", new StyleBoxEmpty());
        _icon.Texture = GD.Load<Texture2D>("res://UI/Home/home-assistive.png");
        _handle.AddChild(_icon);
        _icon.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _icon.PivotOffset = _handle.Size / 2;
        _icon.Modulate = new Color(1, 1, 1, 0.64f);
        _handle.MouseEntered += () => { _pointed = true; UpdateHandle(); };
        _handle.MouseExited += () => { _pointed = false; UpdateHandle(); };
        _handle.FocusEntered += UpdateHandle;
        _handle.FocusExited += UpdateHandle;
        _handle.GuiInput += HandleInput;
        GetWindow().FocusExited += CancelDrag;
        TreeExiting += () => GetWindow().FocusExited -= CancelDrag;
        Resized += Layout;
        _panel.Resized += PlaceMenu;
        Layout();
    }

    internal void AttachPages(VBoxContainer pages)
    {
        _pages = pages;
        Content.AddChild(_scroll);
        // Leave room above and below the grid so the lifted face is not clipped.
        var padding = new MarginContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        padding.AddThemeConstantOverride("margin_top", PageGutter);
        padding.AddThemeConstantOverride("margin_bottom", PageGutter);
        _scroll.AddChild(padding);
        padding.AddChild(pages);
        pages.MinimumSizeChanged += FitPage;
    }

    private void UpdateHandle()
    {
        if (!IsInsideTree()) return;
        bool bright = IsOpen || _pointed || _pressed || _handle.HasFocus();
        _handleTween?.Kill();
        _handleTween = CreateTween().SetParallel().SetTrans(Tween.TransitionType.Quad).SetEase(Tween.EaseType.Out);
        _handleTween.TweenProperty(_icon, "modulate:a", bright ? 1f : 0.64f, 0.14);
        _handleTween.TweenProperty(_icon, "scale", Vector2.One * (_pressed ? 0.96f : 1f), 0.09);
    }

    // Godot also routes the primary touch through its standard mouse emulation.
    private void HandleInput(InputEvent ev)
    {
        if (ev is InputEventMouseButton { ButtonIndex: MouseButton.Left } button) {
            var pointer = _handle.Position + button.Position;
            if (button.Pressed) {
                _handle.ReleaseFocus();
                _pressed = true;
                _dragging = false;
                _press = pointer;
                _offset = button.Position;
                UpdateHandle();
            } else if (_pressed) {
                if (_dragging) {
                    MoveHandle(pointer);
                    if (_savePlacement) {
                        using var config = new ConfigFile();
                        config.SetValue("home", "placement", _placement);
                        config.Save(PlacementFile);
                    }
                } else if (!button.Canceled) Toggle();
                CancelDrag();
            }
        } else if (ev is InputEventMouseMotion motion && _pressed) {
            var pointer = _handle.Position + motion.Position;
            if (!_dragging && pointer.DistanceSquaredTo(_press) >= 36) {
                _dragging = true;
                Close();
            }
            if (_dragging) MoveHandle(pointer);
        } else if (ev.IsActionPressed("ui_accept")) Toggle();
        else return;
        _handle.AcceptEvent();
    }

    private void CancelDrag() { _pressed = _dragging = false; UpdateHandle(); }
    private Vector2 Travel => (Size - _handle.Size - Vector2.One * (2 * Margin)).Max(Vector2.Zero);
    private void MoveHandle(Vector2 pointer)
    {
        var offset = (pointer - _offset - Vector2.One * Margin).Clamp(Vector2.Zero, Travel);
        _placement = offset / Travel.Max(Vector2.One);
        Layout();
    }
    private void Layout()
    {
        _handle.Position = (Vector2.One * Margin + Travel * _placement).Round();
        FitPage();
    }
    internal void FitPage()
    {
        if (_pages == null || !IsOpen) return;
        float available = Size.Y - Margin * 2 - TopPadding - BottomPadding - HeaderGap
            - Content.GetChild<Control>(0).GetCombinedMinimumSize().Y;
        float pageHeight = _pages.GetCombinedMinimumSize().Y + PageGutter * 2;
        _scroll.CustomMinimumSize = new Vector2(0, Mathf.Min(pageHeight, Mathf.Max(1,available)));
        _panel.CustomMinimumSize = new Vector2(Mathf.Clamp(Size.X - 2*Margin, 1, 311), 0);
        _panel.ResetSize();
        PlaceMenu();
    }
    internal void ScrollToTop() => _scroll.ScrollVertical = 0;
    private void PlaceMenu()
    {
        if (!IsOpen) return;
        var h = _handle.GetRect();
        var p = _panel.Size;
        float x = h.GetCenter().X < Size.X / 2 ? h.End.X + Gap : h.Position.X - Gap - p.X;
        float y = h.GetCenter().Y - p.Y / 2;
        if (x < Margin || x + p.X > Size.X - Margin) {
            x = h.GetCenter().X - p.X / 2;
            y = h.GetCenter().Y < Size.Y / 2 ? h.End.Y + Gap : h.Position.Y - p.Y - Gap;
        }
        var inset = Vector2.One * Margin;
        _panel.Position = new Vector2(x,y).Clamp(inset, (Size - p - inset).Max(inset)).Round();
    }
    internal void Toggle()
    {
        if (IsOpen) { Close(); return; }
        Opening?.Invoke();
        _dismiss.Show();
        _panel.Show();
        UpdateHandle();
        FitPage();
        Callable.From(FitPage).CallDeferred();
    }
    internal void Close()
    {
        _dismiss.Hide();
        _panel.Hide();
        UpdateHandle();
    }
}
