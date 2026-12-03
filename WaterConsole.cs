using Godot;
using System;
using System.Globalization;
using System.Linq;

internal partial class WaterConsole : Node
{
    private Node _limbo=null!;
    private DamBreak _scene=null!;
    private static WaterSettings Settings => DamBreak.SessionSettings;
    internal bool IsOpen => _limbo != null && _limbo.Call("is_open").AsBool();
    internal void Open() => _limbo.Call("open_console");

    private static readonly (string Command, string Method, string Description)[] Commands = {
        ("water debug solver", nameof(Solver), "选择 pbf、dfsph 或 wcsph，并重播当前场景"),
        ("water list", nameof(ListParameters), "列出水流、玻璃、方块、水面参数及取值范围"),
        ("water get", nameof(GetParameter), "查看指定参数的当前值与默认值"),
        ("water set", nameof(SetParameter), "设置参数，数值位置可输入 default 恢复该项"),
        ("water reset", nameof(ResetParameters), "恢复所有默认参数，分辨率改变时重新开局"),
        ("water profile", nameof(Profile), "查看或切换液体物理配置，省略名称可列出配置"),
        ("water preset", nameof(Preset), "按名称切换液体配置，light 和 original 只改五项流动参数"),
        ("water scene", nameof(ChangeScene), "准备 dam 溃坝、basin 静水或 drops 双滴"),
        ("water play", nameof(Play), "释放并继续模拟"),
        ("water pause", nameof(Pause), "暂停模拟"),
        ("water step", nameof(Step), "暂停并推进一个固定步"),
        ("water view", nameof(View), "切换 surface 水面或 particles 粒子视图"),
        ("water throw", nameof(ThrowBlock), "投掷 foam、pine 或 steel 方块")
    };

    public override void _Ready()
    {
        _scene=GetParent<DamBreak>();
        _limbo=GetNode("/root/LimboConsole");
        foreach(var (command,method,description) in Commands)
            _limbo.Call("register_command",new Callable(this,method),command,description);
        var names=WaterSettings.Parameters.Select(p=>p.Name).ToArray();
        Complete("water get",names);
        Complete("water set",names);
        var profiles=_scene.Profiles.Select(p=>p.Id).ToArray();
        Complete("water profile",profiles);
        Complete("water preset",profiles.Concat(new[]{"light","original"}).ToArray());
        Complete("water scene","dam","basin","drops");
        Complete("water view","surface","particles");
        Complete("water throw","foam","pine","steel");
        Complete("water debug solver", Enum.GetValues<WaterSolver>().Where(WaterSettings.IsSolverEnabled)
            .Select(method => method.ToString().ToLowerInvariant()).ToArray());
    }

    private void Complete(string command,params string[] choices) =>
        _limbo.Call("add_argument_autocomplete_source",command,0,Callable.From(()=>choices));

    public override void _ExitTree()
    {
        if (!IsInstanceValid(_limbo)) return;
        foreach(var entry in Commands) _limbo.Call("unregister_command",entry.Command);
    }

    private void Info(string text) => _limbo.Call("info",text);
    private void Error(string text) => _limbo.Call("error",text);
    private void Describe(WaterSettings.Parameter p) =>
        Info(FormattableString.Invariant($"{p.Name} = {Settings[p]}  (默认 {_scene.DefaultSettings[p]}，{p.Min}..{p.Max})  {p.Help}"));

    private WaterSettings.Parameter? FindParameter(string name)
    {
        var p=WaterSettings.Parameters.FirstOrDefault(p=>p.Name.Equals(name,StringComparison.OrdinalIgnoreCase));
        if (p==null) Error("未知参数。输入 water list 查看名称。");
        return p;
    }

    private void ListParameters()
    {
        foreach(var p in WaterSettings.Parameters) Describe(p);
    }

    private void GetParameter(string name)
    {
        if (FindParameter(name) is {} p) Describe(p);
    }

    private void SetParameter(string name,string value)
    {
        var p=FindParameter(name);
        if (p==null) return;
        float number=_scene.DefaultSettings[p];
        if (!value.Equals("default",StringComparison.OrdinalIgnoreCase) &&
            !float.TryParse(value,NumberStyles.Float,CultureInfo.InvariantCulture,out number))
        {
            Error("请输入数值或 default。");
            return;
        }
        try { _scene.ApplySettings(Settings.With(p,number)); }
        catch (ArgumentOutOfRangeException)
        {
            Error(FormattableString.Invariant($"{p.Name} 需要 {p.Min}..{p.Max} 范围内的{(p.Integer ? "整数" : "有限数值")}。"));
            return;
        }
        Describe(p);
    }

    private void ResetParameters()
    {
        _scene.ApplySettings(_scene.DefaultSettings);
        Info("已恢复全部默认参数。");
    }

    private void Profile(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Equals("list",StringComparison.OrdinalIgnoreCase))
        {
            var current=_scene.Profiles.FirstOrDefault(p=>p.Matches(Settings));
            Info($"当前液体：{current?.Label ?? "自定义"}");
            foreach (var p in _scene.Profiles) Info($"{p.Id}  {p.Label}");
            return;
        }
        var profile=_scene.FindProfile(name);
        if (profile==null) { Error("未知液体配置。输入 water profile 查看可用名称。"); return; }
        _scene.ApplySettings(profile.ApplyTo(Settings));
        Info($"已切换液体：{profile.Label} ({profile.Id})");
    }

    private void Preset(string name)
    {
        // Keep the old five-parameter presets compatible with scripts that tune block drag independently.
        bool light=name.Equals("light",StringComparison.OrdinalIgnoreCase);
        if (!light && !name.Equals("original",StringComparison.OrdinalIgnoreCase)) { Profile(name); return; }
        var profile=light ? _scene.FindProfile("light_water") : _scene.Profiles.FirstOrDefault();
        if (profile==null) { Error("找不到此预设对应的液体资源。"); return; }
        _scene.ApplySettings(profile.ApplyTo(Settings,flowOnly:true));
        foreach (var (parameter,_) in profile.Values(flowOnly:true)) Describe(parameter);
    }

    private void ChangeScene(string name)
    {
        switch(name.ToLowerInvariant()) {
            case "dam": _scene.ResetTank(); break;
            case "basin": _scene.ResetWater(WaterStart.Basin); break;
            case "drops": _scene.ResetWater(WaterStart.Drops); break;
            default: Error("可选场景为 dam、basin 和 drops。"); break;
        }
    }

    private void Play() { if (!_scene.Running) _scene.Toggle(); }
    private void Pause() { if (_scene.Running) _scene.Toggle(); }
    private void Step() { Pause(); _scene.SingleStep(); }

    private void Solver(string name)
    {
        if (name.Length == 0) { Info($"当前 {Settings.Method.ToString().ToUpperInvariant()} · pbf / dfsph / wcsph · APIC 暂缓"); return; }
        foreach (var method in Enum.GetValues<WaterSolver>())
        {
            if (!name.Equals(method.ToString(), StringComparison.OrdinalIgnoreCase)) continue;
            if (!WaterSettings.IsSolverEnabled(method)) { Error("APIC 实验暂缓。可选 pbf、dfsph 和 wcsph。"); return; }
            _scene.SelectSolver(method);
            Info($"求解器 {method.ToString().ToUpperInvariant()}");
            return;
        }
        Error("可选求解器为 pbf、dfsph 和 wcsph。");
    }

    private void View(string mode)
    {
        if (mode!="surface" && mode!="particles") { Error("可选视图为 surface 和 particles。"); return; }
        if (_scene.SurfaceVisible!=(mode=="surface")) _scene.ToggleSurface();
    }

    private void ThrowBlock(string material)
    {
        if (!Enum.TryParse<BlockMaterial>(material,true,out var kind) || !Enum.IsDefined(kind))
        { Error("可选材质为 foam、pine 和 steel。"); return; }
        _scene.SelectMaterial(kind);
        _scene.ThrowCube();
    }
}
