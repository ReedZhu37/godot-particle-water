using Godot;
using System;
using System.Globalization;
using System.Linq;
using Category = WaterSettings.Category;

internal partial class WaterConsole : Node
{
    private Node _limbo=null!;
    private DamBreak _scene=null!;
    private static WaterSettings Settings => DamBreak.SessionSettings;
    internal bool IsOpen => _limbo != null && _limbo.Call("is_open").AsBool();
    internal event Action<string>? LinePrinted;
    internal event Action? OutputCleared;

    internal void Execute(string command)
    {
        if (_limbo.Get("enabled").AsBool()) _limbo.Call("execute_command", command);
        else LinePrinted?.Invoke("当前构建已禁用命令控制台。");
    }
    internal string[] History() => _limbo.Call("get_command_history").AsStringArray();
    internal string[] Completions(string text) => _limbo.Call("get_completions", text).AsStringArray();
    private void OnLinePrinted(string text) => LinePrinted?.Invoke(text);
    private void OnOutputCleared() => OutputCleared?.Invoke();
    private void OnConsoleToggled(bool open)
    {
        if (open) _scene.InteractionControlsOpened();
    }

    private static readonly (string Command, string Method, string Description)[] Commands = {
        ("water", nameof(Help), "查看水流控制台的功能分组"),
        ("water visual", nameof(VisualHelp), "视觉：视图、分屏、粒子着色与水面外观"),
        ("water visual view", nameof(View), "切换 surface 水面或 particles 粒子视图"),
        ("water visual compare", nameof(Compare), "用 on 或 off 开关分屏对比"),
        ("water visual color", nameof(ColorParticles), "选择 speed、vertical、density 或 original 粒子着色"),
        ("water visual list", nameof(VisualList), "查看外观参数、当前值、默认值和范围"),
        ("water visual get", nameof(VisualGet), "查询外观参数"),
        ("water visual set", nameof(VisualSet), "设置外观参数，值可用 default"),
        ("water physics", nameof(PhysicsHelp), "物理：液体预设与物性"),
        ("water physics profile", nameof(Profile), "查看可用的液体预设，或按名称切换"),
        ("water physics list", nameof(PhysicsList), "查看液体和方块物性"),
        ("water physics get", nameof(PhysicsGet), "查询物性参数"),
        ("water physics set", nameof(PhysicsSet), "设置物性参数，值可用 default"),
        ("water scene", nameof(ChangeScene), "切换 fall 落水、basin 静水、drops 双滴、wall 挂壁试验，或 reset 重置"),
        ("water interact", nameof(InteractionHelp), "交互：搅水、加水和放置物体"),
        ("water interact stir", nameof(Stir), "关闭控制台并切换搅水工具"),
        ("water interact add", nameof(AddWater), "关闭控制台并切换水团放置工具"),
        ("water interact stream", nameof(WaterEmitter), "开启或关闭持续加水工具。开启后在水槽内按住左键注水，松开停止"),
        ("water interact place", nameof(PlaceBlock), "关闭控制台并切换方块放置工具"),
        ("water interact duck", nameof(PlaceDuck), "关闭控制台并切换橡胶鸭放置工具"),
        ("water interact ring", nameof(PlaceSwimRing), "关闭控制台并切换游泳圈放置工具"),
        ("water interact puffer", nameof(PlacePufferfish), "关闭控制台并切换河豚放置工具"),
        ("water interact starfish", nameof(PlaceStarfish), "关闭控制台并切换海星放置工具"),
        ("water interact coral", nameof(PlaceCoral), "关闭控制台并切换珊瑚放置工具"),
        ("water interact sailboat", nameof(PlaceSailboat), "关闭控制台并切换小帆船放置工具"),
        ("water interact throw", nameof(ThrowBlock), "投掷 foam、pine 或 steel 方块"),
        ("water debug", nameof(DebugHelp), "调试：播放控制、统计与求解参数"),
        ("water debug play", nameof(Play), "继续模拟"),
        ("water debug pause", nameof(Pause), "暂停模拟"),
        ("water debug step", nameof(Step), "暂停并推进一个固定步"),
        ("water debug status", nameof(Status), "查看运行状态、粒子数与步数"),
        ("water debug solver", nameof(Solver), "选择 pbf、dfsph 或 wcsph，并重播当前场景"),
        ("water debug list", nameof(DebugList), "查看求解参数"),
        ("water debug get", nameof(DebugGet), "查询求解参数"),
        ("water debug set", nameof(DebugSet), "设置求解参数，值可用 default"),
        ("water list", nameof(ListAll), "列出全部参数（兼容命令）"),
        ("water get", nameof(GetParameter), "查看指定参数的当前值与默认值"),
        ("water set", nameof(SetParameter), "设置参数，数值位置可输入 default 恢复该项"),
        ("water reset", nameof(ResetParameters), "恢复所有默认参数，分辨率改变时重新开局"),
        ("water preset", nameof(Preset), "按名称切换液体配置，light 和 original 只改五项流动参数")
    };
    private static readonly (string Alias, string Command)[] Aliases = {
        ("water help", "water"),
        ("water profile", "water physics profile"),
        ("water play", "water debug play"),
        ("water pause", "water debug pause"),
        ("water step", "water debug step"),
        ("water view", "water visual view"),
        ("water throw", "water interact throw")
    };
    private static readonly (string Name, string Label, Category? Parameters)[] Groups = {
        ("visual","视觉",Category.Visual), ("physics","物理",Category.Physics),
        ("scene","场景",null), ("interact","交互",null), ("debug","调试",Category.Debug)
    };
    private static readonly string[] ParticleColors = { "speed", "vertical", "density", "original" };

    public override void _Ready()
    {
        _scene=GetParent<DamBreak>();
        _limbo=GetNode("/root/LimboConsole");
        _limbo.Connect("toggled", new Callable(this,nameof(OnConsoleToggled)));
        _limbo.Connect("line_printed", new Callable(this,nameof(OnLinePrinted)));
        _limbo.Connect("output_cleared", new Callable(this,nameof(OnOutputCleared)));
        foreach(var (command,method,description) in Commands)
            _limbo.Call("register_command",new Callable(this,method),command,description);
        foreach(var (alias,command) in Aliases) _limbo.Call("add_alias",alias,command);
        var names=WaterSettings.Parameters.Select(p=>p.Name).ToArray();
        Complete("water get",names);
        Complete("water set",names);
        foreach (var (group,_,category) in Groups) {
            if (category == null) continue;
            var groupNames = ParametersIn(category).Select(p => p.Name).ToArray();
            Complete($"water {group} get",groupNames);
            Complete($"water {group} set",groupNames);
            CompleteAt($"water {group} set",1,"default");
        }
        CompleteAt("water set",1,"default");
        var profiles=_scene.Profiles.Select(p=>p.Id).ToArray();
        Complete("water physics profile",profiles);
        Complete("water preset",profiles.Concat(new[]{"light","original"}).ToArray());
        Complete("water scene","fall","basin","drops","wall","reset");
        Complete("water visual view","surface","particles");
        Complete("water visual compare","on","off");
        Complete("water visual color",ParticleColors);
        Complete("water interact throw","foam","pine","steel");
        Complete("water debug solver", Enum.GetValues<WaterSolver>().Where(WaterSettings.IsSolverEnabled)
            .Select(method => method.ToString().ToLowerInvariant()).ToArray());
    }

    private void Complete(string command,params string[] choices) => CompleteAt(command,0,choices);
    private void CompleteAt(string command,int argument,params string[] choices) =>
        _limbo.Call("add_argument_autocomplete_source",command,argument,Callable.From(()=>choices));

    public override void _ExitTree()
    {
        if (!IsInstanceValid(_limbo)) return;
        _limbo.Disconnect("toggled",new Callable(this,nameof(OnConsoleToggled)));
        _limbo.Disconnect("line_printed",new Callable(this,nameof(OnLinePrinted)));
        _limbo.Disconnect("output_cleared",new Callable(this,nameof(OnOutputCleared)));
        foreach(var (alias,_) in Aliases) _limbo.Call("remove_alias",alias);
        foreach(var entry in Commands) _limbo.Call("unregister_command",entry.Command);
    }

    private void Info(string text) => _limbo.Call("info",text);
    private void Error(string text) => _limbo.Call("error",text);
    private void Describe(WaterSettings.Parameter p) =>
        Info(FormattableString.Invariant($"{p.Name} = {Settings[p]}  (默认 {_scene.DefaultSettings[p]}，{p.Min}..{p.Max})  {p.Help}"));

    private void Help()
    {
        foreach (var (name,label,_) in Groups)
            Info($"water {name}  ·  {label}");
        Info("输入分组名称查看命令。按 Tab 补全命令和参数。");
    }

    private void VisualHelp() => GroupHelp("visual");
    private void PhysicsHelp() => GroupHelp("physics");
    private void InteractionHelp() => GroupHelp("interact");
    private void DebugHelp() => GroupHelp("debug");
    private void GroupHelp(string group)
    {
        string prefix = $"water {group} ";
        foreach (var (command,_,description) in Commands)
            if (command.StartsWith(prefix,StringComparison.Ordinal)) Info($"{command}  ·  {description}");
    }

    private static System.Collections.Generic.IEnumerable<WaterSettings.Parameter> ParametersIn(Category? group) =>
        group == null ? WaterSettings.Parameters : WaterSettings.Parameters.Where(p => p.Group == group);

    private WaterSettings.Parameter? FindParameter(string name, Category? group)
    {
        var p=ParametersIn(group).FirstOrDefault(p=>p.Name.Equals(name,StringComparison.OrdinalIgnoreCase));
        if (p==null) {
            string prefix = group == null ? "water" : "water " + Groups.First(g => g.Parameters == group).Name;
            Error($"此组没有参数 {name}。输入 {prefix} list 查看名称。");
        }
        return p;
    }

    private void ListAll() => ListParameters(null);
    private void VisualList() => ListParameters(Category.Visual);
    private void PhysicsList() => ListParameters(Category.Physics);
    private void DebugList() => ListParameters(Category.Debug);
    private void ListParameters(Category? group)
    {
        foreach(var p in ParametersIn(group)) Describe(p);
    }

    private void GetParameter(string name) => DescribeParameter(name,null);
    private void VisualGet(string name) => DescribeParameter(name,Category.Visual);
    private void PhysicsGet(string name) => DescribeParameter(name,Category.Physics);
    private void DebugGet(string name) => DescribeParameter(name,Category.Debug);
    private void DescribeParameter(string name,Category? group)
    {
        if (FindParameter(name,group) is {} p) Describe(p);
    }

    private void SetParameter(string name,string value) => UpdateParameter(name,value,null);
    private void VisualSet(string name,string value) => UpdateParameter(name,value,Category.Visual);
    private void PhysicsSet(string name,string value) => UpdateParameter(name,value,Category.Physics);
    private void DebugSet(string name,string value) => UpdateParameter(name,value,Category.Debug);
    private void UpdateParameter(string name,string value,Category? group)
    {
        var p=FindParameter(name,group);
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
        if (profile==null) { Error("未知液体配置。输入 water physics profile 查看可用名称。"); return; }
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
            case "fall": _scene.ResetWater(WaterStart.Fall); break;
            case "basin": _scene.ResetWater(WaterStart.Basin); break;
            case "drops": _scene.ResetWater(WaterStart.Drops); break;
            case "wall": _scene.ResetWater(WaterStart.WallDrops); break;
            case "reset": _scene.ResetCurrent(); break;
            case "": Info("water scene fall | basin | drops | wall | reset"); break;
            default: Error("可选场景为 fall、basin 和 drops。输入 reset 重置当前场景。"); break;
        }
    }

    private void Play() { if (!_scene.Running) _scene.Toggle(); }
    private void Pause() { if (_scene.Running) _scene.Toggle(); }
    private void Step() { Pause(); _scene.SingleStep(); }
    private void Status() => Info(FormattableString.Invariant(
        $"{Settings.Method.ToString().ToUpperInvariant()} · {(_scene.Running ? "运行中" : "已暂停")} · {_scene.ParticleCount:N0} 颗粒子 · 第 {_scene.StepCount} 步 · {_scene.StepCount * (double)ParticleSolver.Dt:F2} s"));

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
        _scene.SetWaterDisplay(mode=="surface");
    }

    private void Compare(string mode)
    {
        if (mode is not ("on" or "off")) { Error("输入 water visual compare on 或 off。"); return; }
        _scene.SetComparison(mode == "on");
    }

    private void ColorParticles(string mode)
    {
        int index = Array.IndexOf(ParticleColors,mode);
        if (index < 0) { Error("可选着色为 speed、vertical、density 和 original。"); return; }
        _scene.SetParticleColor(index);
    }

    private void Stir() { Close(); _scene.ToggleStir(); }
    private void AddWater() { Close(); _scene.ToggleWaterPlacement(); }
    private void WaterEmitter() { Close(); _scene.ToggleWaterEmitter(); }
    private void PlaceBlock() { Close(); _scene.TogglePlacement(); }
    private void PlaceDuck() { Close(); _scene.ToggleDuckPlacement(); }
    private void PlaceSwimRing() { Close(); _scene.ToggleSwimRingPlacement(); }
    private void PlacePufferfish() { Close(); _scene.TogglePufferfishPlacement(); }
    private void PlaceStarfish() { Close(); _scene.ToggleStarfishPlacement(); }
    private void PlaceCoral() { Close(); _scene.ToggleCoralPlacement(); }
    private void PlaceSailboat() { Close(); _scene.ToggleSailboatPlacement(); }
    private void Close()
    {
        if (IsOpen) _limbo.Call("close_console");
    }

    private void ThrowBlock(string material)
    {
        if (!Enum.TryParse<BlockMaterial>(material,true,out var kind) || !Enum.IsDefined(kind))
        { Error("可选材质为 foam、pine 和 steel。"); return; }
        _scene.SelectMaterial(kind);
        _scene.ThrowCube();
    }
}
