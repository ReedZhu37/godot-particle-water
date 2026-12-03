using Godot;
using System;

// The overlay ignores input everywhere except the handle and the open menu.
internal partial class FloatingDebugMenu : Control
{
    private const string PlacementFile = "user://debug_home.cfg";
    private const float Margin = 12;
    private const float Gap = 8;
    private readonly Panel _handle = new() { Name = "DebugHome", MouseDefaultCursorShape = CursorShape.PointingHand };
    private readonly Control _dismiss = new() { Visible = false };
    private readonly PanelContainer _panel = new() { Name = "DebugMenu", Visible = false, CustomMinimumSize = new Vector2(252, 0) };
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
        var shell = new StyleBoxFlat { BgColor = new Color("202930fa"), BorderColor = new Color("a8bfca35"),
            ShadowColor = new Color("00000059"), ShadowSize = 9, ShadowOffset = new Vector2(0, 3),
            ContentMarginLeft = 14, ContentMarginRight = 14, ContentMarginTop = 12, ContentMarginBottom = 14 };
        shell.SetCornerRadiusAll(18);
        shell.SetBorderWidthAll(1);
        _panel.AddThemeStyleboxOverride("panel", shell);
        _panel.AddChild(Content);
        Content.AddThemeConstantOverride("separation", 9);
        AddChild(_handle);
        _handle.Size = new Vector2(48, 48);
        _handle.TooltipText = "水流控制台 · 点按打开，拖动放置";
        _handle.AccessibilityName = "水流控制台";
        _handle.FocusMode = FocusModeEnum.All;
        var buttonStyle = new StyleBoxFlat { BgColor = new Color("263038de"), BorderColor = new Color("c5d3dc49"),
            ShadowColor = new Color("00000042"), ShadowSize = 3 };
        buttonStyle.SetCornerRadiusAll(14);
        buttonStyle.SetBorderWidthAll(1);
        _handle.AddThemeStyleboxOverride("panel", buttonStyle);
        _handle.Draw += () => {
            var center = _handle.Size / 2;
            _handle.DrawCircle(center, 16, new Color("dde7ed46"), true, -1, true);
            _handle.DrawCircle(center, 13, new Color("d8e2e994"), true, -1, true);
            _handle.DrawCircle(center, 10, new Color("eef3f5"), true, -1, true);
        };
        _handle.GuiInput += HandleInput;
        GetWindow().FocusExited += CancelDrag;
        TreeExiting += () => GetWindow().FocusExited -= CancelDrag;
        Resized += Layout;
        _panel.Resized += PlaceMenu;
        Layout();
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

    private void CancelDrag() { _pressed = _dragging = false; }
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
        PlaceMenu();
    }
    internal void FitPage()
    {
        _panel.ResetSize();
        PlaceMenu();
    }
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
        FitPage();
        Callable.From(FitPage).CallDeferred();
    }
    internal void Close()
    {
        _dismiss.Hide();
        _panel.Hide();
    }
}
