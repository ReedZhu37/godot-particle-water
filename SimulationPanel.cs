using Godot;
using System;
using System.Collections.Generic;

internal sealed class SimulationPanel
{
    private readonly Label _status, _time;
    private readonly Label _waterCount, _waterHint;
    private readonly Button _play, _step, _throw, _placeDuck, _stir, _addWater;
    private readonly Button[] _materials = new Button[3];
    private readonly Button _display, _style;
    private readonly Button _compare;
    private readonly Control _comparison = new() { Visible = false, MouseFilter = Control.MouseFilterEnum.Ignore };
    internal float ComparisonSplit { get; private set; } = 0.5f;
    private readonly VBoxContainer _particleColors = new() { Visible = false };
    private readonly OptionButton _particleColorPicker = new() { Name = "ParticleColorPicker",
        FocusMode = Control.FocusModeEnum.None };
    private readonly OptionButton _liquid = new() { Name="LiquidPicker", FocusMode=Control.FocusModeEnum.None };
    private readonly OptionButton _solver = new() { Name="WaterSolverPicker", FocusMode=Control.FocusModeEnum.None };
    private readonly IReadOnlyList<LiquidProfile> _profiles;
    private readonly StringName _fontColor = "font_color";
    private readonly SystemFont _font = new() { FontNames = new[] { "PingFang SC", "Microsoft YaHei UI",
        "Noto Sans CJK SC", "Segoe UI", "Arial" } };

    private readonly FloatingDebugMenu _menu = new();
    private readonly VBoxContainer _pages = new();
    private readonly VBoxContainer _home = new();
    private readonly Button _back;
    private readonly Label _title;

    public SimulationPanel(DamBreak parent, Action<int, Vector2, GradientTexture1D> setParticleColor,
        Action<float> setComparisonSplit, Action openConsole)
    {
        _profiles = parent.Profiles;
        var canvas = new CanvasLayer();
        parent.AddChild(canvas);
        BuildComparison(canvas, setComparisonSplit);
        canvas.AddChild(_menu);
        _menu.Initialize(!parent.VerificationControlsClock);
        _waterHint=Text("",15,"e4f5f2");
        canvas.AddChild(_waterHint);
        _waterHint.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopWide);
        _waterHint.OffsetTop=14;
        _waterHint.HorizontalAlignment=HorizontalAlignment.Center;
        var header = new HBoxContainer();
        _menu.Content.AddChild(header);
        _back = ButtonFor("‹", ShowHome, false);
        _back.CustomMinimumSize = new Vector2(36, 36);
        _back.AccessibilityName = "返回水流控制台首页";
        header.AddChild(_back);
        _title = Text("水流控制台", 19, "eef2f4");
        _title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        header.AddChild(_title);
        _time = Text("0.00 s", 13, "a8bbc3");
        header.AddChild(_time);
        _menu.Content.AddChild(_pages);
        _pages.AddChild(_home);
        _home.AddThemeConstantOverride("separation", 8);
        _status = Text("正在初始化", 14, "a6d8ce");
        _home.AddChild(_status);
        var grid = new GridContainer { Columns = 2 };
        grid.AddThemeConstantOverride("h_separation", 6);
        grid.AddThemeConstantOverride("v_separation", 6);
        _home.AddChild(grid);
        VBoxContainer Page(string title, string id, string icon)
        {
            var page = new VBoxContainer { Visible = false };
            page.AddThemeConstantOverride("separation", 7);
            _pages.AddChild(page);
            var link = ButtonFor("", () => ShowPage(page,title), false);
            link.Name = id;
            link.AccessibilityName = title;
            link.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            link.CustomMinimumSize = new Vector2(96,68);
            var contents = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore,
                Alignment = BoxContainer.AlignmentMode.Center };
            contents.AddThemeConstantOverride("separation",0);
            link.AddChild(contents);
            var symbol = Text(icon,21,"c2e7df");
            var caption = Text(title,14,"edf2f5");
            symbol.HorizontalAlignment = caption.HorizontalAlignment = HorizontalAlignment.Center;
            contents.AddChild(symbol);
            contents.AddChild(caption);
            contents.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            grid.AddChild(link);
            return page;
        }
        var view = Page("视觉", "WaterVisualPage", "◉");
        var physics = Page("物理", "WaterPhysicsPage", "≈");
        var scenes = Page("场景", "WaterScenePage", "◇");
        var interaction = Page("交互", "WaterInteractionPage", "↔");
        var debug = Page("调试", "WaterDebugPage", "▷");
        _compare = ButtonFor("分屏对比", parent.ToggleComparison, false);
        _compare.Name = "WaterComparison";
        _home.AddChild(ButtonFor("打开控制台", () => { _menu.Close(); openConsole(); }, false));

        _play = ButtonFor("继续  Space", parent.Toggle,true);
        _step = ButtonFor("单步  N",parent.SingleStep,false);
        debug.AddChild(_play);
        debug.AddChild(_step);
        _waterCount=Text("",13,"a8bbc3");
        debug.AddChild(_waterCount);
        debug.AddChild(Text("流体求解器",13,"a8bbc3"));
        _solver.AddThemeFontOverride("font",_font);
        foreach (var method in Enum.GetValues<WaterSolver>())
        {
            bool enabled=WaterSettings.IsSolverEnabled(method);
            string label=method.ToString().ToUpperInvariant();
            _solver.AddItem(enabled ? label : $"{label}（暂缓）", (int)method);
            _solver.SetItemDisabled(_solver.ItemCount-1, !enabled);
        }
        _solver.ItemSelected += index => parent.SelectSolver((WaterSolver)_solver.GetItemId((int)index));
        debug.AddChild(_solver);
        WaterCount(parent.Grid.Count);

        physics.AddChild(Text("液体预设",13,"a8bbc3"));
        _liquid.AddThemeFontOverride("font",_font);
        foreach (var profile in _profiles) _liquid.AddItem(profile.Label);
        _liquid.AddItem("自定义");
        _liquid.SetItemDisabled(_profiles.Count,true);
        _liquid.ItemSelected += index => parent.ApplySettings(_profiles[(int)index].ApplyTo(DamBreak.SessionSettings));
        physics.AddChild(_liquid);
        scenes.AddChild(ButtonFor("开场落水", () => parent.ResetWater(WaterStart.Fall), false));
        scenes.AddChild(ButtonFor("静水对比  T", () => parent.ResetWater(WaterStart.Basin), false));
        scenes.AddChild(ButtonFor("双滴相碰  C", () => parent.ResetWater(WaterStart.Drops), false));
        scenes.AddChild(ButtonFor("重置当前场景  R", parent.ResetCurrent, false));

        _display = ButtonFor("切换到粒子视图  V", parent.ToggleSurface, false);
        _display.Name = "WaterDisplay";
        view.AddChild(_display);
        _style = ButtonFor("", parent.ToggleWaterStyle, false);
        ShowWaterStyle(parent.ToonWater);
        view.AddChild(_style);
        view.AddChild(_compare);
        view.AddChild(_particleColors);
        BuildParticleColors(setParticleColor);
        view.AddChild(Text("右键旋转  ·  滚轮缩放", 13, "a8bbc3"));

        _stir = ButtonFor("搅水", parent.ToggleStir, true);
        _stir.Name = "StirWater";
        interaction.AddChild(_stir);
        _addWater = ButtonFor("放入一团水  G", parent.ToggleWaterPlacement, false);
        _addWater.Name = "AddWater";
        interaction.AddChild(_addWater);
        interaction.AddChild(Text("下一块材质",13,"a8bbc3"));
        var materials = new HBoxContainer();
        interaction.AddChild(materials);
        foreach (BlockMaterial kind in Enum.GetValues<BlockMaterial>()) {
            int index = (int)kind;
            var button = ButtonFor($"{index+1}  {kind.Label()}", () => parent.SelectMaterial(kind), false);
            button.Name = $"Material{kind}";
            button.ToggleMode = true;
            button.AddThemeStyleboxOverride("pressed", Box("33515b","91ded4"));
            button.CustomMinimumSize = new Vector2(0, 40);
            button.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            materials.AddChild(button);
            _materials[index] = button;
        }
        _throw = ButtonFor("放置方块  B", parent.TogglePlacement, true);
        interaction.AddChild(_throw);
        _placeDuck = ButtonFor("放置橡胶鸭  D", parent.ToggleDuckPlacement, true);
        _placeDuck.Name = "PlaceRubberDuck";
        interaction.AddChild(_placeDuck);
        interaction.AddChild(Text("左键放置或拖动物体 · Esc 取消", 13, "a8bbc3"));

        _menu.Opening = () => { parent.CancelInteraction(); ShowHome(); };
        ShowHome();
    }

    private void ShowHome() => ShowPage(_home, "水流控制台");
    private void ShowPage(VBoxContainer page, string title)
    {
        foreach (Control child in _pages.GetChildren()) child.Visible = child == page;
        _back.Visible = page != _home;
        _title.Text = title;
        _menu.FitPage();
    }

    public bool Back()
    {
        if (!_menu.IsOpen) return false;
        if (_home.Visible) _menu.Close();
        else ShowHome();
        return true;
    }
    public void ToggleMenu() => _menu.Toggle();
    public void Close() => _menu.Close();
    public void WaterCount(int count) => _waterCount.Text=$"{count:N0} 颗粒子  ·  90 Hz";
    public void WaterHint(string message) => _waterHint.Text=message;

    private void BuildComparison(CanvasLayer canvas, Action<float> setSplit)
    {
        const float gripWidth = 38;
        var divider = new Control { Name = "WaterComparisonDivider", MouseFilter = Control.MouseFilterEnum.Pass,
            MouseDefaultCursorShape = Control.CursorShape.Hsize, AccessibilityName = "拖动分屏线" };
        var particles = Text("粒子", 15, "e4f5f2");
        var surface = Text("着色水面", 15, "e4f5f2");
        canvas.AddChild(_comparison);
        _comparison.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        _comparison.AddChild(divider);
        foreach (var label in new[] { particles, surface }) {
            _comparison.AddChild(label);
            label.AddThemeColorOverride("font_outline_color", new Color("14212b"));
            label.AddThemeConstantOverride("outline_size", 5);
        }

        void PlaceLabel(Label label, float start, float end)
        {
            var width = label.GetCombinedMinimumSize().X;
            label.Visible = end - start >= width + 20;
            label.Position = new Vector2((start + end - width) / 2, 18);
        }
        void Layout()
        {
            float x = ComparisonSplit * _comparison.Size.X;
            divider.Position = new Vector2(x - gripWidth / 2, 0);
            divider.Size = new Vector2(gripWidth, _comparison.Size.Y);
            PlaceLabel(particles, 0, x);
            PlaceLabel(surface, x, _comparison.Size.X);
            divider.QueueRedraw();
        }
        var accent = new Color("c2e7df");
        var dark = new Color("263038");
        divider.Draw += () => {
            float x = gripWidth / 2, y = divider.Size.Y / 2;
            var center = new Vector2(x, y);
            divider.DrawLine(new Vector2(x, 0), new Vector2(x, divider.Size.Y), dark, 3);
            divider.DrawLine(new Vector2(x, 0), new Vector2(x, divider.Size.Y), accent, 1);
            divider.DrawCircle(center, 16, accent, true, -1, true);
            divider.DrawCircle(center, 15, dark, true, -1, true);
            divider.DrawPolyline(new[] { center + new Vector2(-5, -4), center + new Vector2(-9, 0),
                center + new Vector2(-5, 4) }, accent, 1.5f, true);
            divider.DrawPolyline(new[] { center + new Vector2(5, -4), center + new Vector2(9, 0),
                center + new Vector2(5, 4) }, accent, 1.5f, true);
        };

        bool dragging = false;
        float grabOffset = 0;
        void Move(float localX)
        {
            var width = _comparison.Size.X;
            if (width <= 0) return;
            float pointer = divider.Position.X + localX;
            float x = pointer <= 1 ? 0 : pointer >= width - 1 ? width : pointer - grabOffset;
            var split = Mathf.Clamp(x / width, 0, 1);
            if (split == ComparisonSplit) return;
            ComparisonSplit = split;
            setSplit(split);
            Layout();
        }
        divider.GuiInput += ev => {
            if (ev is InputEventMouseButton { ButtonIndex: MouseButton.Left } button) {
                if (button.Pressed) grabOffset = button.Position.X - gripWidth / 2;
                else if (dragging && !button.Canceled) Move(button.Position.X);
                dragging = button.Pressed;
            } else if (dragging && ev is InputEventMouseMotion motion) Move(motion.Position.X);
            else return;
            divider.AcceptEvent();
        };
        void CancelDrag() => dragging = false;
        var window = canvas.GetWindow();
        window.FocusExited += CancelDrag;
        _comparison.TreeExiting += () => window.FocusExited -= CancelDrag;
        _comparison.VisibilityChanged += CancelDrag;
        _comparison.Resized += Layout;
        Layout();
    }

    private void BuildParticleColors(Action<int, Vector2, GradientTexture1D> setColor)
    {
        GradientTexture1D Ramp(string low, string middle, string high) => new() {
            Gradient = new Gradient {
                Offsets = new[] { 0f, 0.5f, 1f },
                Colors = new[] { new Color(low), new Color(middle), new Color(high) }
            }
        };
        var speed = Ramp("375ea7", "23bca5", "ffe276");
        var diverging = Ramp("3574c5", "e8e9df", "df5439");
        var modes = new[] {
            (Name:"流速", Channel:0, Range:new Vector2(0,6), Ramp:speed,
                Caption:"流速大小 · 场景单位/秒", Low:"0", Mid:"3", High:"≥6"),
            (Name:"垂直速度", Channel:1, Range:new Vector2(-4,4), Ramp:diverging,
                Caption:"垂直速度 · 场景单位/秒", Low:"≤−4 ↓", Mid:"0", High:"↑ ≥4"),
            (Name:"相对密度", Channel:2, Range:new Vector2(0.85f,1.15f), Ramp:diverging,
                Caption:"局部密度 / 静止密度", Low:"≤0.85", Mid:"1.00", High:"≥1.15"),
            (Name:"原始水色", Channel:-1, Range:new Vector2(0,1), Ramp:speed,
                Caption:"", Low:"", Mid:"", High:"")
        };
        _particleColors.AddChild(Text("粒子着色", 13, "a2b6bf"));
        var picker = _particleColorPicker;
        picker.AddThemeFontOverride("font", _font);
        foreach (var mode in modes) picker.AddItem(mode.Name);
        _particleColors.AddChild(picker);
        var legend = new VBoxContainer();
        _particleColors.AddChild(legend);
        var caption = Text("", 13, "d9e7ec");
        legend.AddChild(caption);
        var strip = new TextureRect { CustomMinimumSize = new Vector2(0, 9),
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize, MouseFilter = Control.MouseFilterEnum.Ignore };
        legend.AddChild(strip);
        var ticks = new HBoxContainer();
        legend.AddChild(ticks);
        var low = Text("", 13, "d9e7ec");
        var mid = Text("", 13, "d9e7ec");
        var high = Text("", 13, "d9e7ec");
        mid.HorizontalAlignment = HorizontalAlignment.Center;
        high.HorizontalAlignment = HorizontalAlignment.Right;
        foreach (var tick in new[] { low, mid, high }) {
            tick.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
            ticks.AddChild(tick);
        }
        void Select(long index)
        {
            var mode = modes[(int)index];
            caption.Text = mode.Caption;
            low.Text = mode.Low;
            mid.Text = mode.Mid;
            high.Text = mode.High;
            strip.Texture = mode.Ramp;
            legend.Visible = mode.Channel >= 0;
            setColor(mode.Channel, mode.Range, mode.Ramp);
        }
        picker.ItemSelected += Select;
        Select(0);
    }

    public void SetParticleColor(int index)
    {
        _particleColorPicker.Select(index);
        _particleColorPicker.EmitSignal(OptionButton.SignalName.ItemSelected, index);
    }

    public void UpdateSettings(WaterSettings settings)
    {
        _solver.Select(_solver.GetItemIndex((int)settings.Method));
        int selection=0;
        while (selection<_profiles.Count && !_profiles[selection].Matches(settings)) selection++;
        _liquid.Select(selection);
        for (int i=0;i<_materials.Length;i++)
            _materials[i].TooltipText=$"相对水密度 {settings[WaterSettings.MaterialDensity[i]]:0.00}";
    }

    public void Update(bool running, int steps)
    {
        _status.Text = running ? "水流模拟中" : "已暂停";
        _time.Text = $"{steps * (double)ParticleSolver.Dt:0.00} s";
        _play.Text = running ? "暂停  Space" : "继续  Space";
        _step.Disabled = running;
    }
    public void Error(string message)
    {
        _status.Text = message;
        _status.AddThemeColorOverride(_fontColor, new Color("ffb38d"));
        _play.Disabled = _step.Disabled = _throw.Disabled = _placeDuck.Disabled = _stir.Disabled = _addWater.Disabled = true;
    }
    public void ShowWaterStyle(bool toon) => _style.Text = toon ? "水面风格 · 动画  H" : "水面风格 · 自然  H";

    public void Display(bool surface, bool available, bool comparing) {
        _style.Visible = (surface || comparing) && available;
        _comparison.Visible = comparing;
        _compare.Text = comparing ? "关闭分屏对比" : "分屏对比";
        _compare.Disabled = !available;
        _particleColors.Visible = comparing || !surface;
        _display.Text = available ? (surface ? "切换到粒子视图  V" : "切换到水面视图  V") : "水面不可用";
        _display.Disabled = !available;
        _menu.FitPage();
        if (!available) _display.TooltipText = "水面初始化失败，详见输出";
    }
    public void SelectMaterial(BlockMaterial kind)
    {
        for (int i=0; i<_materials.Length; i++) _materials[i].SetPressedNoSignal(i == (int)kind);
    }
    private Label Text(string text, int size, string color)
    {
        var label = new Label { Text=text, MouseFilter=Control.MouseFilterEnum.Ignore };
        label.AddThemeFontOverride("font",_font);
        label.AddThemeFontSizeOverride("font_size",size);
        label.AddThemeColorOverride(_fontColor,new Color(color));
        return label;
    }
    private static StyleBoxFlat Box(string fill, string border)
    {
        var box = new StyleBoxFlat { BgColor=new Color(fill), BorderColor=new Color(border) };
        box.SetCornerRadiusAll(7); box.SetBorderWidthAll(1);
        return box;
    }
    private Button ButtonFor(string text, Action action, bool primary)
    {
        var b = new Button { Text=text, CustomMinimumSize=new Vector2(primary ? 147 : 107,40),
            FocusMode=Control.FocusModeEnum.None };
        b.AddThemeFontOverride("font",_font); b.AddThemeFontSizeOverride("font_size",15);
        b.AddThemeColorOverride(_fontColor,new Color(primary ? "122c31" : "d9e7ec"));
        b.AddThemeColorOverride("font_hover_color",new Color(primary ? "122c31" : "ffffff"));
        b.AddThemeColorOverride("font_pressed_color",new Color(primary ? "122c31" : "ffffff"));
        b.AddThemeStyleboxOverride("normal",Box(primary?"8be0d4":"243c49",primary?"8be0d4":"415968"));
        b.AddThemeStyleboxOverride("hover",Box(primary?"adeee3":"35505f",primary?"adeee3":"64828e"));
        b.AddThemeStyleboxOverride("pressed",Box(primary?"71cabc":"1a323d","61808a"));
        b.AddThemeStyleboxOverride("disabled",Box("20313c","304651"));
        b.Pressed += action;
        return b;
    }
}
