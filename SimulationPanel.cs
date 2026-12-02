using Godot;
using System;

internal sealed class SimulationPanel
{
    private readonly Label _status, _time;
    private readonly Button _play, _step, _throw;
    private readonly Button[] _materials = new Button[3];
    private readonly Button _display;
    private readonly StringName _fontColor = "font_color";
    private readonly SystemFont _font = new() { FontNames = new[] { "PingFang SC", "Microsoft YaHei UI",
        "Noto Sans CJK SC", "Segoe UI", "Arial" } };

    public SimulationPanel(Node parent, Action toggle, Action step, Action reset, Action throwCube,
        Action<BlockMaterial> select, Action stillWater, Action resetDrops, Action toggleSurface)
    {
        var canvas = new CanvasLayer();
        parent.AddChild(canvas);
        var overlay = new Control { MouseFilter = Control.MouseFilterEnum.Ignore };
        canvas.AddChild(overlay);
        overlay.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        var header = new VBoxContainer { Position = new Vector2(34,24) };
        header.AddThemeConstantOverride("separation", 1);
        overlay.AddChild(header);
        header.AddChild(Text("粒子水  /  溃坝实验", 26, "e9f2f4"));
        header.AddChild(Text($"PBF    ·    {ParticleSolver.Count:N0} 颗粒子    ·    90 Hz 固定步长", 15, "a2b6bf"));
        var picker = new VBoxContainer { Position = new Vector2(34,123) };
        overlay.AddChild(picker);
        picker.AddThemeConstantOverride("separation",7);
        picker.AddChild(Text("下一块材质",13,"a2b6bf"));
        foreach (BlockMaterial kind in Enum.GetValues<BlockMaterial>())
        {
            int index = (int)kind;
            var button = ButtonFor($"{index+1}  {kind.Label()}",() => select(kind),false);
            button.Name = $"Material{kind}";
            button.CustomMinimumSize = new Vector2(110,36);
            button.ToggleMode = true;
            button.AddThemeStyleboxOverride("pressed", Box("33515b","91ded4"));
            button.TooltipText = $"相对水密度 {kind.Density():0.00}";
            picker.AddChild(button);
            _materials[index] = button;
        }
        var calm = ButtonFor("静水对比  T", stillWater, false);
        calm.TooltipText = "清除方块，恢复一箱相同深度的静水";
        picker.AddChild(calm);
        var drops=ButtonFor("双滴相碰  C",resetDrops,false);
        drops.TooltipText="准备两团水，按空格释放，或按 N 单步观察液桥";
        picker.AddChild(drops);
        _display = ButtonFor("水面视图  V", toggleSurface, false);
        _display.Name = "WaterDisplay";
        _display.TooltipText = "切换连续水面与原始粒子";
        picker.AddChild(_display);
        var readout = new VBoxContainer();
        overlay.AddChild(readout);
        readout.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.TopRight);
        readout.OffsetLeft = -205; readout.OffsetRight = -34; readout.OffsetTop = 24;
        _status = Text("正在初始化", 18, "85dcd3");
        _time = Text("0.00 s", 16, "a2b6bf");
        _status.HorizontalAlignment = _time.HorizontalAlignment = HorizontalAlignment.Right;
        readout.AddChild(_status); readout.AddChild(_time);
        var bar = new PanelContainer();
        overlay.AddChild(bar);
        bar.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.BottomWide);
        bar.OffsetLeft = 28; bar.OffsetRight = -28; bar.OffsetTop = -85; bar.OffsetBottom = -24;
        var style = Box("192c37", "38515e");
        style.ContentMarginLeft=12; style.ContentMarginRight=18;
        style.ContentMarginTop=8; style.ContentMarginBottom=8;
        bar.AddThemeStyleboxOverride("panel", style);
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation",10);
        bar.AddChild(row);
        _play = ButtonFor("开闸  Space",toggle,true);
        _step = ButtonFor("单步  N",step,false);
        _throw = ButtonFor("投方块  B",throwCube,false);
        _throw.CustomMinimumSize = new Vector2(128,40);
        row.AddChild(_play); row.AddChild(_throw); row.AddChild(_step); row.AddChild(ButtonFor("复位  R",reset,false));
        row.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });
        row.AddChild(Text("左键选点投掷   ·   右键旋转   ·   滚轮缩放",14,"adc2cb"));
    }

    public void Update(string state, bool closed, bool running, int steps)
    {
        _status.Text = state;
        _time.Text = $"{steps * (double)ParticleSolver.Dt:0.00} s";
        _play.Text = closed ? "开闸  Space" : running ? "暂停  Space" : "继续  Space";
        _step.Disabled = running;
    }
    public void Error(string message)
    {
        _status.Text = message;
        _status.AddThemeColorOverride(_fontColor, new Color("ffb38d"));
        _play.Disabled = _step.Disabled = _throw.Disabled = true;
    }
    public void Display(bool surface, bool available) {
        _display.Text = surface ? "水面视图  V" : "粒子视图  V";
        _display.Disabled = !available;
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
