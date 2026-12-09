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
    private TankController _controller = null!;
    private TankAudio? _audio;
    private SimulationPanel _panel = null!;
    private ColorRect _pixelDisplay = null!;
    private bool _ready, _running, _checking;
    private WaterStart _start = WaterStart.Fall;
    private int _steps;
    private int _waterGeneration;
    private double _accumulator;
    internal bool SurfaceVisible { get; private set; } = true;
    internal bool ToonWater => _view.Water.Toon;
    private bool _surfaceAvailable = true;
    private bool _comparingWater;
    internal BlockMaterial NextMaterial { get; private set; } = BlockMaterial.Pine;
    internal bool VerificationControlsClock { get; set; }
    internal int StepCount => _steps;
    internal bool Running => _running;
    internal int ParticleCount => _view.Instances.VisibleInstanceCount;

    public override void _Ready()
    {
        GetWindow().Title = "粒子水 · 水流实验";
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
        var args = OS.GetCmdlineUserArgs();
        bool angleStudy=args.Contains("--verify-contact-angle");
        bool solverStudy=args.Contains("--verify-solvers");
        bool wallFrictionStudy=args.Contains("--verify-wall-friction");
        if (solverStudy && args.Contains("--quick"))
            _sessionSettings=SessionSettings.With(WaterSettings.Resolution, 1);
        bool dropStudy=angleStudy && !args.Contains("--basin");
        float sampleSpacing=dropStudy ? (args.Contains("--fine") ? 0.04f : 0.08f) : 0;
        float[]? seed = dropStudy ? ContactAngleCheck.SphericalCap(sampleSpacing,90) : null;
        if (DensityStudy.Enabled)
        {
            sampleSpacing = ParticleSolver.Tank.X / (args.Contains("--baseline") ? 80 : 425);
            seed = DensityStudy.Seed(sampleSpacing);
        }
        _solver=new ParticleSolver(SessionSettings, seed, sampleSpacing, DensityStudy.Enabled && args.Contains("--short-step") ? 5 : 1);
        _checking = DensityStudy.Enabled || args.Contains("--measure-density") || args.Contains("--measure-motion") || angleStudy || wallFrictionStudy || args.Contains("--verify") || args.Contains("--verify-surface") ||
            args.Contains("--verify-blocks") || solverStudy || args.Contains("--verify-toon") ||
            args.Contains("--study-water-entry") || args.Contains("--verify-tank") || args.Contains("--verify-water-emitter");
        VerificationControlsClock = _checking;
        _view = new TankView(this);
        _controller = new TankController(this, _view, _solver);
        if (!_checking) _audio = new TankAudio(this);
        GetWindow().FocusExited += CancelInteraction;
        GetWindow().MouseExited += _controller.PointerExited;
        _view.Water.Settings = SessionSettings;
        _panel = new SimulationPanel(this, _view.SetParticleColor, _view.SetComparisonSplit, _console);
        _view.Water.Failed = SurfaceFailed;
        AddChild(_console);
        _pixelDisplay = GetNode<ColorRect>("PixelDisplay");
        _pixelDisplay.Visible = SessionSettings[WaterSettings.Pixelation] != 0f;
        _panel.UpdateSettings(SessionSettings);
        UpdateWaterDisplay();
        SelectMaterial(NextMaterial);
        var file = GD.Load<RDShaderFile>("res://Shaders/Fluid.glsl");
        if (file is null) { Fail("无法载入 Fluid.glsl，请先让 Godot 导入项目资源。"); return; }
        var spirv = file.GetSpirV();
        var apicSpirv = WaterSettings.IsSolverEnabled(WaterSolver.Apic)
            ? GD.Load<RDShaderFile>("res://Shaders/Apic.glsl")?.GetSpirV() : null;
        var surfaceSpirv = GD.Load<RDShaderFile>("res://Shaders/WaterSurface.glsl")?.GetSpirV();
        var volumeSpirv = GD.Load<RDShaderFile>("res://Shaders/WaterVolume.glsl")?.GetSpirV();
        var glassSpirv = GD.Load<RDShaderFile>("res://Shaders/TankGlass.glsl")?.GetSpirV();
        var focusSpirv = GD.Load<RDShaderFile>("res://Shaders/CameraDepthOfField.glsl")?.GetSpirV();
        var waveMask = GD.Load<Texture2D>("res://Shaders/T_WaterWaves_M.png");
        var sparkleMask = GD.Load<Texture2D>("res://Shaders/T_SparkleMask_M.png");
        var shimmer = GD.Load<Curve>("res://Shaders/WaterShimmer.tres");
        var mesh = _view.Instances.GetRid();
        var bodyMeshes = _view.BodyMeshRids();
        RenderingServer.CallOnRenderThread(Callable.From(() => {
            try {
                _solver.Initialize(spirv,mesh,bodyMeshes,apicSpirv);
                try { _view.Glass.Initialize(glassSpirv); }
                catch (Exception e) { GD.PushWarning($"玻璃材质初始化失败：{e.Message}"); }
                try {
                    _view.DepthOfField.Initialize(focusSpirv);
                    _view.DepthOfField.Strength = SessionSettings[WaterSettings.DepthOfField];
                } catch (Exception e) {
                    GD.PushWarning($"相机景深初始化失败：{e.Message}");
                    Callable.From(_panel.DepthOfFieldUnavailable).CallDeferred();
                }
                try {
                    if (surfaceSpirv == null || volumeSpirv == null) throw new InvalidOperationException("无法导入水面着色器");
                    if (!angleStudy)
                    {
                        if (waveMask == null || sparkleMask == null || shimmer == null)
                            throw new InvalidOperationException("无法载入水纹、闪光遮罩或水面动画曲线");
                        _view.Water.Initialize(surfaceSpirv,volumeSpirv,_solver,waveMask,sparkleMask,shimmer);
                    }
                } catch (Exception e) { Callable.From(() => SurfaceFailed(e.Message)).CallDeferred(); }
                Callable.From(OnInitialized).CallDeferred();
            } catch (Exception e) { Callable.From(() => Fail(e.Message)).CallDeferred(); }
        }));
    }

    private async void OnInitialized()
    {
        if (!IsInsideTree()) return;
        _ready = true;
        _running = !_checking;
        Refresh();
        if (_checking)
        {
            try {
                if (OS.GetCmdlineUserArgs().Contains("--measure-motion"))
                {
                    await RuntimeMotionCheck.Run(this, rotation =>
                    {
                        if (_view.SetTankRotation(rotation)) PublishTankTransform();
                    });
                    GetTree().Quit();
                    return;
                }
                if (DensityStudy.Enabled || OS.GetCmdlineUserArgs().Contains("--measure-density"))
                {
                    await DensityStudy.Run(this);
                    GetTree().Quit();
                    return;
                }
                if (OS.GetCmdlineUserArgs().Contains("--verify-contact-angle"))
                {
                    if (OS.GetCmdlineUserArgs().Contains("--basin")) await ContactAngleCheck.RunBasin(this);
                    else await ContactAngleCheck.Run(this);
                    GetTree().Quit();
                    return;
                }
                if (OS.GetCmdlineUserArgs().Contains("--study-water-entry")) await SurfaceCheck.CompareStyles(this, entryStudy: true);
                if (OS.GetCmdlineUserArgs().Contains("--verify-toon")) await SurfaceCheck.CompareStyles(this);
                if (OS.GetCmdlineUserArgs().Contains("--verify-tank")) await SurfaceCheck.CheckTankRotation(this);
                if (OS.GetCmdlineUserArgs().Contains("--verify-wall-friction")) await SolverCheck.CheckWallFriction(this);
                if (OS.GetCmdlineUserArgs().Contains("--verify-surface")) await SurfaceCheck.Run(this);
                if (OS.GetCmdlineUserArgs().Contains("--verify-solvers")) await SolverCheck.CheckSolvers(this);
                if (OS.GetCmdlineUserArgs().Contains("--verify-water-emitter") && !OS.GetCmdlineUserArgs().Contains("--verify"))
                    await SolverCheck.CheckWaterEmitter(this);
                if (OS.GetCmdlineUserArgs().Contains("--verify")) await SolverCheck.Run(this);
                else if (OS.GetCmdlineUserArgs().Contains("--verify-blocks")) await SolverCheck.CheckMultipleBlocks(this);
                GetTree().Quit();
            }
            catch (Exception e) { Fail(e.ToString()); }
        }
    }
    private void Fail(string message)
    {
        _ready = _running = false;
        _audio?.Silence(_view.TankTransform.Basis.Inverse() * Vector3.Down);
        GD.PushError(message);
        _panel.Error("GPU 初始化或运行失败 · 详见输出");
        if (_checking) GetTree().Quit(1);
    }
    private void SurfaceFailed(string message)
    {
        _surfaceAvailable = SurfaceVisible = _comparingWater = false;
        UpdateWaterDisplay();
        GD.PushError("连续水面初始化失败，已切换到粒子显示。" + message);
    }
    internal void ToggleSurface() => SetWaterDisplay(!SurfaceVisible);
    internal void SetParticleColor(int index) => _panel.SetParticleColor(index);
    internal void SetWaterDisplay(bool surface)
    {
        if (!_surfaceAvailable) return;
        SurfaceVisible = surface;
        _comparingWater = false;
        UpdateWaterDisplay();
    }
    internal void ToggleComparison() => SetComparison(!_comparingWater);
    internal void SetComparison(bool enabled)
    {
        if (!_surfaceAvailable) return;
        _comparingWater = enabled;
        CancelInteraction();
        _panel.Close();
        UpdateWaterDisplay();
    }
    private void UpdateWaterDisplay()
    {
        _view.ShowSurface(SurfaceVisible, _comparingWater ? _panel.ComparisonSplit : null);
        _panel.Display(SurfaceVisible, _surfaceAvailable, _comparingWater);
    }
    internal void ToggleWaterStyle()
    {
        if ((!SurfaceVisible && !_comparingWater) || !_surfaceAvailable) return;
        _view.Water.Toon = !_view.Water.Toon;
        _panel.ShowWaterStyle(_view.Water.Toon);
    }

    internal void ToggleDepthOfField() => ApplySettings(SessionSettings.With(WaterSettings.DepthOfField,
        SessionSettings[WaterSettings.DepthOfField] > 0f ? 0f : WaterSettings.DepthOfFieldPreset));

    internal void TogglePixelation() => ApplySettings(SessionSettings.With(WaterSettings.Pixelation,
        SessionSettings[WaterSettings.Pixelation] == 0f ? 1f : 0f));

    internal void Toggle()
    {
        if (!_ready) return;
        _running = !_running;
        _audio?.Silence(_view.TankTransform.Basis.Inverse() * Vector3.Down);
        if (!_running) _controller.StopStroking();
        _accumulator = 0;
        Refresh();
    }
    internal void SingleStep()
    {
        if (!_ready || _running) return;
        Advance(1);
    }
    internal void ResetCurrent() => ResetWater(_start, _running);
    internal void ResetWater(WaterStart start, bool? play = null)
    {
        if (!_ready) return;
        _start = start;
        CancelInteraction();
        ResetTankRotation();
        _audio?.Silence(Vector3.Down, clearBodies: true);
        _running = play ?? start is WaterStart.Fall or WaterStart.Basin;
        _steps = 0;
        _accumulator = 0;
        _view.ClearBlocks();
        _waterGeneration++;
        int count = _solver.StartCount(start);
        ShowWaterCount(count);
        RenderingServer.CallOnRenderThread(Callable.From(() => _solver.Reset(start)));
        Refresh();
    }
    internal void ThrowCube(Vector2? aim = null)
    {
        if (!_ready) return;
        Vector2 target = aim ?? new Vector2(ParticleSolver.Tank.X/2, ParticleSolver.Tank.Z/2);
        var kind = NextMaterial;
        CancelInteraction();
        int slot = _view.AppendBlock(_solver);
        RenderingServer.CallOnRenderThread(Callable.From(() => _solver.Throw(target,kind,slot)));
    }
    internal void PlaceCube(Vector3 point) => PlaceBody(point, BodyShape.Cube);
    internal void PlaceDuck(Vector3 point) => PlaceBody(point, BodyShape.Duck);
    internal void PlaceSwimRing(Vector3 point) => PlaceBody(point, BodyShape.SwimRing);

    internal void PlaceBody(Vector3 point, BodyShape shape)
    {
        if (!_ready) return;
        var kind = shape switch {
            BodyShape.Cube => NextMaterial,
            BodyShape.Sailboat => BlockMaterial.Pine,
            _ => BlockMaterial.Foam
        };
        int slot = _view.AppendBlock(_solver, shape);
        RenderingServer.CallOnRenderThread(Callable.From(() => _solver.PlaceBody(point,kind,shape,slot)));
    }

    internal void PlaceWater(Vector3 point)
    {
        if (!_ready) return;
        int generation=_waterGeneration;
        RenderingServer.CallOnRenderThread(Callable.From(() => {
            var result=_solver.AddWater(point);
            Callable.From(() => {
                if (!_ready || generation!=_waterGeneration) return;
                if (result.Error.Length==0) ShowWaterCount(result.Count);
                if (_controller.PlacingWater)
                    WaterHint(result.Error.Length==0 ? "已加入水团 · 点击可继续放置 · Esc 结束" : result.Error+" · Esc 结束");
            }).CallDeferred();
        }));
    }
    private void ShowWaterCount(int count)
    {
        _view.Instances.VisibleInstanceCount = count;
        _panel.WaterCount(count);
        if (count == Grid.Capacity) _controller.EmitterAtCapacity();
    }

    internal void WaterHint(string message) => _panel.WaterHint(message);
    internal void ShowWaterEmitterSelected(bool selected) => _panel.ShowWaterEmitterSelected(selected);
    internal void InteractionControlsOpened() => _controller.ControlsOpened();
    public override void _Process(double delta)
    {
        if (_controller.Active && !_panel.IsOpen && !_console.IsOpen) _controller.UpdatePreview();
        if (!_running || !_ready || VerificationControlsClock) return;
        _accumulator = Math.Min(_accumulator + delta, 4 * (double)ParticleSolver.Dt);
        int steps = (int)(_accumulator / ParticleSolver.Dt);
        if (steps < 1) return;
        _accumulator -= steps * (double)ParticleSolver.Dt;
        Advance(steps);
    }
    internal void Advance(int steps)
    {
        WaterStir stir = steps > 0 ? _controller.ConsumeStir(steps) : default;
        Vector3? emitter = _controller.EmitterPosition;
        int generation = _waterGeneration;
        bool audible = _audio != null && _running && steps > 0;
        if (audible) _audio!.Advance(stir, _view.TankTransform.Basis.Inverse() * Vector3.Down, steps * ParticleSolver.Dt);
        bool sampleContacts = audible && _view.HasBlock && (_steps + steps) / 4 != _steps / 4;
        int audioGeneration = _audio?.Generation ?? 0;
        RenderingServer.CallOnRenderThread(Callable.From(() => {
            int previousCount = _solver.Count;
            _solver.Advance(steps, stir, emitter);
            if (sampleContacts) _solver.ReadBodyWaterContacts(contacts => Callable.From(() => {
                if (_ready && _running && _audio?.Generation == audioGeneration) _audio.OnWaterContacts(contacts);
            }).CallDeferred());
            int count = _solver.Count;
            if (count != previousCount) Callable.From(() => {
                if (!_ready || generation != _waterGeneration) return;
                ShowWaterCount(count);
            }).CallDeferred();
        }));
        _steps += steps;
        Refresh();
    }

    internal void ApplySettings(WaterSettings settings)
    {
        bool solverChanged = settings.Method != SessionSettings.Method;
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
        _pixelDisplay.Visible = settings[WaterSettings.Pixelation] != 0f;
        _panel.UpdateSettings(settings);
        RenderingServer.CallOnRenderThread(Callable.From(() => {
            try {
                _solver.ApplySettings(settings);
                _view.Water.Settings=settings;
                _view.DepthOfField.Strength=settings[WaterSettings.DepthOfField];
            } catch (Exception e) { Callable.From(() => Fail(e.Message)).CallDeferred(); }
        }));
        if (solverChanged) ResetCurrent();
    }

    internal void SelectSolver(WaterSolver method)
    {
        if (WaterSettings.IsSolverEnabled(method))
            ApplySettings(SessionSettings.With(WaterSettings.Solver, (int)method));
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
        _panel.Update(_running, _steps);
    }

    internal Task<float[]> ReadParticles() => ReadGpu(_solver.Snapshot);
    internal Task<float[]> ReadCube(int index = -1) => ReadGpu(() => _solver.CubeSnapshot(index));
    internal Task<float[]> ReadDynamics(int index = -1) => ReadGpu(() => _solver.DynamicsSnapshot(index));
    internal Task<Vector2I> ReadSurfaceSize() => ReadGpu(() => _view.Water.RenderSize);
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
    private static Task<T> ReadGpu<T>(Func<T> read)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        RenderingServer.CallOnRenderThread(Callable.From(() => {
            try { result.SetResult(read()); }
            catch (Exception e) { result.SetException(e); }
        }));
        return result.Task;
    }
    internal void TogglePlacement() => ToggleInteraction(TankTool.Block);
    internal void ToggleDuckPlacement() => ToggleInteraction(TankTool.Duck);
    internal void ToggleSwimRingPlacement() => ToggleInteraction(TankTool.SwimRing);
    internal void TogglePufferfishPlacement() => ToggleInteraction(TankTool.Pufferfish);
    internal void ToggleStarfishPlacement() => ToggleInteraction(TankTool.Starfish);
    internal void ToggleCoralPlacement() => ToggleInteraction(TankTool.Coral);
    internal void ToggleSailboatPlacement() => ToggleInteraction(TankTool.Sailboat);
    internal void ToggleWaterPlacement() => ToggleInteraction(TankTool.Water);
    internal void ToggleWaterEmitter() => ToggleInteraction(TankTool.WaterEmitter);
    internal void ToggleStir() => ToggleInteraction(TankTool.Stir);
    internal void ToggleTankRotation() => ToggleInteraction(TankTool.Rotate);

    internal void RotateTank(Vector2 delta, bool spin)
    {
        if (_view.RotateTank(delta, spin)) PublishTankTransform();
    }

    internal void ResetTankRotation()
    {
        if (_ready && _view.ResetTankRotation()) PublishTankTransform();
    }

    private void PublishTankTransform()
    {
        var transform = _view.TankTransform;
        var down = transform.Basis.Inverse() * Vector3.Down;
        RenderingServer.CallOnRenderThread(Callable.From(() => {
            _solver.SetGravityDirection(down);
            _view.Water.SetTankTransform(transform);
            _view.Glass.SetTankTransform(transform);
        }));
    }

    private void ToggleInteraction(TankTool tool)
    {
        if (!_ready) return;
        _panel.Close();
        _controller.ToggleTool(tool);
    }
    internal void CancelInteraction() => _controller.Cancel();
    public override void _Input(InputEvent ev)
    {
        if (_ready && _controller.Active && !_console.IsOpen && !_panel.IsCommandPage && _controller.CapturedInput(ev)) GetViewport().SetInputAsHandled();
    }
    public override void _UnhandledInput(InputEvent ev)
    {
        if (_console.IsOpen) return;
        if (_panel.IsCommandPage) {
            if (ev is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape }) {
                _panel.Back();
                GetViewport().SetInputAsHandled();
            }
            return;
        }
        if (ev is InputEventKey { Pressed: true, Echo: false } key)
        {
            switch (key.Keycode)
            {
                case Key.Escape when _panel.Back(): break;
                case Key.Escape when _controller.Cancel(): break;
                case Key.Escape when _comparingWater: ToggleComparison(); break;
                case Key.Home: _panel.ToggleMenu(); break;
                case Key.Space: Toggle(); break;
                case Key.N: SingleStep(); break;
                case Key.R: ResetCurrent(); break;
                case Key.B: TogglePlacement(); break;
                case Key.D: ToggleDuckPlacement(); break;
                case Key.S: ToggleSwimRingPlacement(); break;
                case Key.G: ToggleWaterPlacement(); break;
                case Key.F: ToggleTankRotation(); break;
                case Key.T: ResetWater(WaterStart.Basin); break;
                case Key.C: ResetWater(WaterStart.Drops); break;
                case Key.H: ToggleWaterStyle(); break;
                case Key.V: ToggleSurface(); break;
                case Key.Key1: SelectMaterial(BlockMaterial.Foam); break;
                case Key.Key2: SelectMaterial(BlockMaterial.Pine); break;
                case Key.Key3: SelectMaterial(BlockMaterial.Steel); break;
                default: return;
            }
            GetViewport().SetInputAsHandled();
        }
        else if (_ready && _controller.WorldInput(ev)) GetViewport().SetInputAsHandled();
    }
    public override void _ExitTree()
    {
        _ready = _running = false;
        GetWindow().FocusExited -= CancelInteraction;
        GetWindow().MouseExited -= _controller.PointerExited;
        CancelInteraction();
        RenderingServer.CallOnRenderThread(Callable.From(() => {
            _view.Glass.Release();
            _view.Water.Release();
            _view.DepthOfField.Release();
            _solver.Release();
        }));
    }
}
