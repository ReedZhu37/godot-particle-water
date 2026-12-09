using Godot;

internal enum TankTool { None, Block, Duck, SwimRing, Water, Stir, Rotate, Pufferfish, Starfish, Coral, Sailboat, WaterEmitter }

internal static class TankTools
{
    internal static BodyShape? PlacementShape(this TankTool tool) => tool switch {
        TankTool.Block => BodyShape.Cube,
        TankTool.Duck => BodyShape.Duck,
        TankTool.SwimRing => BodyShape.SwimRing,
        TankTool.Pufferfish => BodyShape.Pufferfish,
        TankTool.Starfish => BodyShape.Starfish,
        TankTool.Coral => BodyShape.Coral,
        TankTool.Sailboat => BodyShape.Sailboat,
        _ => null
    };
}

// The UI gets first chance at new gestures and at motion for the water brush.
internal sealed class TankController
{
    private readonly TankView _view;
    private readonly ParticleSolver _solver;
    private readonly DamBreak _scene;
    private TankTool _tool;
    private bool _pulling, _orbiting, _rotating, _stroking, _motionInWorld;
    private Vector2 _stirPixel, _stirMotion;
    private bool _pouring;
    private Vector2? _pourPixel;
    internal bool PlacingWater => _tool == TankTool.Water;
    internal Vector3? EmitterPosition => _pourPixel is Vector2 pixel ? PlacementAt(pixel) : null;
    private bool Placing => PlacingWater || _tool == TankTool.WaterEmitter || _tool.PlacementShape().HasValue;
    internal bool Active => _tool != TankTool.None || _pulling || _orbiting;

    internal TankController(DamBreak scene, TankView view, ParticleSolver solver)
    {
        _scene = scene;
        _view = view;
        _solver = solver;
    }

    internal void ToggleTool(TankTool tool)
    {
        bool enable = _tool != tool;
        Cancel();
        if (!enable) return;
        _tool = tool;
        if (tool == TankTool.WaterEmitter) _scene.ShowWaterEmitterSelected(true);
        Input.SetDefaultCursorShape(tool == TankTool.Rotate ? Input.CursorShape.Drag : Input.CursorShape.Cross);
        _scene.WaterHint(tool switch {
            TankTool.Water => "点击水槽内的空处放入水团 · 可连续放置 · Esc 结束",
            TankTool.WaterEmitter => "按住左键注水 · 拖动移动水流 · 松开停止",
            TankTool.Duck => "点击水槽放置橡胶鸭 · Esc 取消",
            TankTool.SwimRing => "点击水槽放置游泳圈 · Esc 取消",
            TankTool.Pufferfish => "点击水槽放置河豚 · Esc 取消",
            TankTool.Starfish => "点击水槽放置海星 · Esc 取消",
            TankTool.Coral => "点击水槽放置珊瑚 · Esc 取消",
            TankTool.Sailboat => "点击水槽放置小帆船 · Esc 取消",
            TankTool.Stir => "按住左键拖动搅水 · Esc 退出",
            TankTool.Rotate => "左键拖动倾斜玻璃缸 · Shift + 左键横向转动 · Esc 退出",
            _ => ""
        });
        UpdatePreview();
    }

    internal bool Cancel()
    {
        bool active = Active;
        if (_tool != TankTool.None) {
            if (_tool == TankTool.WaterEmitter) _scene.ShowWaterEmitterSelected(false);
            _view.Preview(null);
            _scene.WaterHint("");
            Input.SetDefaultCursorShape(Input.CursorShape.Arrow);
        }
        if (_pulling) RenderingServer.CallOnRenderThread(Callable.From(_solver.ReleaseGrab));
        StopStroking();
        StopPouring();
        _tool = TankTool.None;
        _pulling = _orbiting = _rotating = false;
        return active;
    }

    private void StopPouring()
    {
        _pouring = false;
        _pourPixel = null;
    }

    internal void ControlsOpened()
    {
        if (_tool == TankTool.WaterEmitter) {
            StopPouring();
            _orbiting = false;
            _view.Preview(null);
        } else Cancel();
    }

    internal void PointerExited() => _pourPixel = null;

    internal void EmitterAtCapacity()
    {
        if (_tool != TankTool.WaterEmitter) return;
        StopPouring();
        _scene.WaterHint("已达到粒子容量，注水已停止 · R 复位 · Esc 退出");
    }

    internal void StopStroking()
    {
        _stroking = _motionInWorld = false;
        _stirMotion = Vector2.Zero;
    }

    internal WaterStir ConsumeStir(int steps)
    {
        var motion = _stirMotion;
        _stirMotion = Vector2.Zero;
        if (!_stroking || !_motionInWorld || motion == Vector2.Zero) return default;
        var (origin, direction) = _view.RayAt(_stirPixel);
        var displacement = origin - _view.RayAt(_stirPixel - motion).Origin;
        var acceleration = (displacement * (7f / (steps * ParticleSolver.Dt))).LimitLength(45f);
        return new WaterStir(origin, direction, acceleration);
    }

    private Vector3? PlacementAt(Vector2 pixel)
    {
        var viewport = _scene.GetViewport();
        return viewport.GuiGetHoveredControl() == null && viewport.GetVisibleRect().HasPoint(pixel)
            ? _view.PlacementAt(pixel, _tool) : null;
    }

    internal void UpdatePreview()
    {
        if (!Placing) return;
        _view.Preview(_pouring ? EmitterPosition : PlacementAt(_scene.GetViewport().GetMousePosition()), _tool);
    }

    internal bool CapturedInput(InputEvent ev)
    {
        if (ev is InputEventMouseButton { Pressed: false } release) {
            if (_pouring && release.ButtonIndex == MouseButton.Left) {
                StopPouring();
                return true;
            }
            if (_rotating && release.ButtonIndex == MouseButton.Left) {
                _rotating = false;
                return true;
            }
            if (_stroking && release.ButtonIndex == MouseButton.Left) {
                StopStroking();
                return true;
            }
            if (_pulling && release.ButtonIndex == MouseButton.Left) {
                _pulling = false;
                RenderingServer.CallOnRenderThread(Callable.From(_solver.ReleaseGrab));
                return true;
            }
            if (_orbiting && release.ButtonIndex == MouseButton.Right) {
                _orbiting = false;
                return true;
            }
        }
        if (ev is not InputEventMouseMotion motion) return false;
        // Only world motion that survives GUI handling can re-arm the source for the next step.
        if (_pouring) _pourPixel = null;
        if (_rotating) {
            _scene.RotateTank(motion.Relative, motion.ShiftPressed);
            return true;
        }
        if (_stroking) _motionInWorld = false;
        if (!(_pulling || _orbiting)) return false;
        if (_orbiting) _view.Orbit(motion.Relative);
        if (_pulling) SendRay(motion.Position, false);
        return true;
    }

    internal bool WorldInput(InputEvent ev)
    {
        if (_pouring && ev is InputEventMouseMotion pourMotion) {
            _pourPixel = pourMotion.Position;
            return true;
        }
        if (_stroking && ev is InputEventMouseMotion motion) {
            _motionInWorld = _scene.GetViewport().GetVisibleRect().HasPoint(motion.Position);
            if (_motionInWorld) {
                _stirPixel = motion.Position;
                _stirMotion += motion.Relative;
            }
            return _motionInWorld;
        }
        if (ev is not InputEventMouseButton { Pressed: true } button) return false;
        switch (button.ButtonIndex) {
            case MouseButton.WheelUp:
            case MouseButton.WheelDown:
                float factor = button.Factor > 0 ? button.Factor : 1f;
                _view.Zoom(Mathf.Pow(0.92f, button.ButtonIndex == MouseButton.WheelUp ? factor : -factor));
                if (_pulling) SendRay(button.Position,false);
                return true;
            case MouseButton.Right:
                if (_rotating) return true;
                StopStroking();
                StopPouring();
                _orbiting = true;
                return true;
            case MouseButton.Left when _tool == TankTool.Rotate:
                _rotating = !_orbiting;
                return true;
            case MouseButton.Left when _tool == TankTool.Stir:
                _stroking = _scene.Running && !_orbiting;
                return true;
            case MouseButton.Left when _tool == TankTool.WaterEmitter:
                if (_scene.ParticleCount >= _solver.Grid.Capacity) EmitterAtCapacity();
                else if (!_orbiting && PlacementAt(button.Position).HasValue) {
                    _pouring = true;
                    _pourPixel = button.Position;
                }
                return true;
            case MouseButton.Left when Placing:
                if (_view.PlacementAt(button.Position,_tool) is Vector3 point) {
                    if (PlacingWater) _scene.PlaceWater(point);
                    else if (_tool.PlacementShape() is BodyShape shape) {
                        Cancel();
                        _scene.PlaceBody(point, shape);
                    }
                }
                return true;
            case MouseButton.Left when _view.HasBlock:
                _pulling = true;
                SendRay(button.Position,true);
                return true;
            default:
                return false;
        }
    }

    private void SendRay(Vector2 pixel, bool pick)
    {
        var (origin, direction) = _view.RayAt(pixel);
        RenderingServer.CallOnRenderThread(Callable.From(() => _solver.SetGrabRay(origin,direction,pick)));
    }
}
