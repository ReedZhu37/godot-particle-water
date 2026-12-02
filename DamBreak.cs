using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

public partial class DamBreak : Node3D
{
    [Export] public Godot.Collections.Array<LiquidProfile> LiquidProfiles { get; set; } = new();
    private readonly List<LiquidProfile> _profiles = new();
    internal IReadOnlyList<LiquidProfile> Profiles => _profiles;
    internal WaterSettings DefaultSettings { get; private set; } = WaterSettings.Defaults;
    private static WaterSettings? _sessionSettings;
    internal static WaterSettings SessionSettings => _sessionSettings ?? WaterSettings.Defaults;
    private ParticleSolver _solver = null!;
    internal ParticleGrid Grid => _solver.Grid;
    private readonly WaterConsole _console = new();
    private bool _reloadQueued;
    private TankView _view = null!;
    private SimulationPanel _panel = null!;
    private bool _ready, _closed = true, _running, _checking;
    private int _steps;
    private double _accumulator;
    internal bool SurfaceVisible { get; private set; } = true;
    private bool _surfaceAvailable = true;
    internal BlockMaterial NextMaterial { get; private set; } = BlockMaterial.Pine;
    internal bool VerificationControlsClock { get; set; }
    internal int StepCount => _steps;
    internal bool Closed => _closed;
    internal bool Running => _running;

    public override void _Ready()
    {
        foreach (var profile in LiquidProfiles)
        {
            if (profile==null) continue;
            if (profile.ResourcePath.Contains("::") || string.IsNullOrEmpty(profile.Id) || FindProfile(profile.Id)!=null)
            {
                GD.PushWarning($"液体配置需要独立文件和唯一文件名：{profile.ResourcePath}");
                continue;
            }
            try { profile.ApplyTo(WaterSettings.Defaults); }
            catch (ArgumentOutOfRangeException)
            {
                GD.PushWarning($"液体配置有参数超出范围：{profile.ResourcePath}");
                continue;
            }
            _profiles.Add(profile);
        }
        if (_profiles.Count>0) DefaultSettings=_profiles[0].ApplyTo(WaterSettings.Defaults);
        _sessionSettings ??= DefaultSettings;
        _solver=new ParticleSolver(SessionSettings);
        var args = OS.GetCmdlineUserArgs();
        _checking = args.Contains("--verify") || args.Contains("--verify-surface") || args.Contains("--verify-toon");
        VerificationControlsClock = _checking;
        _view = new TankView(this);
        _view.Water.Settings = SessionSettings;
        _panel = new SimulationPanel(this, _view.SetParticleColor, _console.Open);
        _view.Water.Failed = SurfaceFailed;
        AddChild(_console);
        _panel.UpdateSettings(SessionSettings);
        _view.ShowSurface(true);
        SelectMaterial(NextMaterial);
        var file = GD.Load<RDShaderFile>("res://Shaders/Fluid.glsl");
        if (file is null) { Fail("无法载入 Fluid.glsl，请先让 Godot 导入项目资源。"); return; }
        var spirv = file.GetSpirV();
        var surfaceSpirv = GD.Load<RDShaderFile>("res://Shaders/WaterSurface.glsl")?.GetSpirV();
        var volumeSpirv = GD.Load<RDShaderFile>("res://Shaders/WaterVolume.glsl")?.GetSpirV();
        var waveMask = GD.Load<Texture2D>("res://Shaders/T_WaterWaves_M.png");
        var mesh = _view.Instances.GetRid();
        var cube = _view.CubeInstance.GetRid();
        RenderingServer.CallOnRenderThread(Callable.From(() => {
            try {
                _solver.Initialize(spirv,mesh,cube);
                try {
                    if (surfaceSpirv == null || volumeSpirv == null) throw new InvalidOperationException("无法导入水面着色器");
                    if (waveMask == null) throw new InvalidOperationException("无法载入水纹贴图");
                    _view.Water.Initialize(surfaceSpirv,volumeSpirv,_solver,waveMask);
                } catch (Exception e) { Callable.From(() => SurfaceFailed(e.Message)).CallDeferred(); }
                Callable.From(OnInitialized).CallDeferred();
            } catch (Exception e) { Callable.From(() => Fail(e.Message)).CallDeferred(); }
        }));
    }

    private async void OnInitialized()
    {
        if (!IsInsideTree()) return;
        _ready = true;
        Refresh();
        if (_checking)
        {
            try {
                if (OS.GetCmdlineUserArgs().Contains("--verify-toon")) await SurfaceCheck.CompareStyles(this);
                if (OS.GetCmdlineUserArgs().Contains("--verify-surface")) await SurfaceCheck.Run(this);
                if (OS.GetCmdlineUserArgs().Contains("--verify")) await SolverCheck.Run(this);
                GetTree().Quit();
            }
            catch (Exception e) { Fail(e.ToString()); }
        }
    }
    private void Fail(string message)
    {
        _ready = _running = false;
        GD.PushError(message);
        _panel.Error("GPU 初始化或运行失败 · 详见输出");
        if (_checking) GetTree().Quit(1);
    }
    private void SurfaceFailed(string message)
    {
        _surfaceAvailable = SurfaceVisible = false;
        _view.ShowSurface(false);
        _panel.Display(false,false);
        GD.PushError("连续水面初始化失败，已切换到粒子显示。" + message);
    }
    internal void ToggleSurface()
    {
        if (!_surfaceAvailable) return;
        SurfaceVisible = !SurfaceVisible;
        _view.ShowSurface(SurfaceVisible);
        _panel.Display(SurfaceVisible,true);
    }
    internal void ToggleWaterStyle()
    {
        if (!SurfaceVisible) return;
        _view.Water.Toon = !_view.Water.Toon;
        _panel.ShowWaterStyle(_view.Water.Toon);
    }

    internal void Toggle()
    {
        if (!_ready) return;
        if (_closed) { _view.Gate(false); _closed = false; }
        _running = !_running;
        _accumulator = 0;
        Refresh();
    }
    internal void SingleStep()
    {
        if (!_ready || _running) return;
        if (_closed) { _closed = false; _view.Gate(false); }
        Advance(1);
    }
    internal void ResetTank() => ResetWater(WaterStart.Dam);
    private WaterStart _start;
    internal void ResetWater(WaterStart start)
    {
        if (!_ready) return;
        _start = start;
        _running = start == WaterStart.Basin; _closed = start == WaterStart.Dam; _steps = 0; _accumulator = 0;
        _view.Gate(_closed);
        _view.ShowCube(false);
        RenderingServer.CallOnRenderThread(Callable.From(() => _solver.Reset(start)));
        Refresh();
    }
    internal void ThrowCube(Vector2? aim = null)
    {
        if (!_ready) return;
        // Aim at the water column on the first throw and the basin once it has spread.
        Vector2 target = aim ?? new Vector2(_start == WaterStart.Dam && _steps < 50 ? 1.2f : ParticleSolver.Tank.X/2,
                                             ParticleSolver.Tank.Z/2);
        var kind = NextMaterial;
        RenderingServer.CallOnRenderThread(Callable.From(() => _solver.Throw(target,kind)));
        _view.SetMaterial(kind);
        _view.ShowCube(true);
        if (_closed) Toggle();
    }
    public override void _Process(double delta)
    {
        if (!_running || !_ready || VerificationControlsClock) return;
        _accumulator = Math.Min(_accumulator + delta, 4 * (double)ParticleSolver.Dt);
        int steps = (int)(_accumulator / ParticleSolver.Dt);
        if (steps < 1) return;
        _accumulator -= steps * (double)ParticleSolver.Dt;
        Advance(steps);
    }
    internal void Advance(int steps)
    {
        RenderingServer.CallOnRenderThread(Callable.From(() => _solver.Advance(steps)));
        _steps += steps;
        Refresh();
    }

    internal void ApplySettings(WaterSettings settings)
    {
        _sessionSettings=settings;
        if (Grid.Level != (int)settings[WaterSettings.Resolution])
        {
            if (!_reloadQueued)
            {
                _reloadQueued=true;
                Callable.From(ReloadResolution).CallDeferred();
            }
            return;
        }
        _panel.UpdateSettings(settings);
        RenderingServer.CallOnRenderThread(Callable.From(() => {
            _solver.ApplySettings(settings);
            _view.Water.Settings=settings;
        }));
    }

    internal LiquidProfile? FindProfile(string id) =>
        _profiles.FirstOrDefault(p=>p.Id.Equals(id,StringComparison.OrdinalIgnoreCase));

    private void ReloadResolution()
    {
        _reloadQueued=false;
        if (IsInsideTree() && Grid.Level != (int)SessionSettings[WaterSettings.Resolution])
            GetTree().ReloadCurrentScene();
    }
    private void Refresh()
    {
        _view.Water.SimulationTime = _steps * ParticleSolver.Dt;
        _panel.Update(_closed ? "闸门关闭" : _running ? "水流模拟中" : _start == WaterStart.Drops && _steps == 0 ? "双滴待释放" : "已暂停",
            _closed,_running,_steps);
    }

    internal Task<float[]> ReadParticles() => ReadGpu(_solver.Snapshot);
    internal Task<float[]> ReadCube() => ReadGpu(_solver.CubeSnapshot);
    internal Task<float[]> ReadDynamics() => ReadGpu(_solver.DynamicsSnapshot);
    internal void RestoreWaterForCheck(float[] water, int atStep)
    {
        RenderingServer.CallOnRenderThread(Callable.From(() => _solver.RestoreWaterForCheck(water)));
        _steps = atStep;
        Refresh();
    }
    internal void SelectMaterial(BlockMaterial kind)
    {
        NextMaterial = kind;
        _panel.SelectMaterial(kind);
    }
    private static Task<float[]> ReadGpu(Func<float[]> read)
    {
        var result = new TaskCompletionSource<float[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        RenderingServer.CallOnRenderThread(Callable.From(() => {
            try { result.SetResult(read()); }
            catch (Exception e) { result.SetException(e); }
        }));
        return result.Task;
    }
    public override void _UnhandledInput(InputEvent ev)
    {
        if (_console.IsOpen) return;
        if (ev is InputEventKey { Pressed: true, Echo: false } key)
        {
            switch (key.Keycode)
            {
                case Key.Escape when _panel.Back(): break;
                case Key.Space: Toggle(); break;
                case Key.N: SingleStep(); break;
                case Key.R: ResetTank(); break;
                case Key.B: ThrowCube(); break;
                case Key.T: ResetWater(WaterStart.Basin); break;
                case Key.C: ResetWater(WaterStart.Drops); break;
                case Key.G: ToggleWaterStyle(); break;
                case Key.V: ToggleSurface(); break;
                case Key.Key1: SelectMaterial(BlockMaterial.Foam); break;
                case Key.Key2: SelectMaterial(BlockMaterial.Pine); break;
                case Key.Key3: SelectMaterial(BlockMaterial.Steel); break;
                default: return;
            }
            GetViewport().SetInputAsHandled();
        }
        else if (ev is InputEventMouseMotion motion && motion.ButtonMask.HasFlag(MouseButtonMask.Right))
            _view.Rotate(motion.Relative);
        else if (ev is InputEventMouseButton { Pressed: true } button)
        {
            if (button.ButtonIndex == MouseButton.Left && _view.ThrowTarget(button.Position) is Vector2 target)
            {
                ThrowCube(target);
                GetViewport().SetInputAsHandled();
            }
            if (button.ButtonIndex == MouseButton.WheelUp) _view.Zoom(0.92f);
            if (button.ButtonIndex == MouseButton.WheelDown) _view.Zoom(1.08f);
        }
    }
    public override void _ExitTree()
    {
        _ready = _running = false;
        RenderingServer.CallOnRenderThread(Callable.From(() => {
            _view.Water.Release();
            _solver.Release();
        }));
    }
}
