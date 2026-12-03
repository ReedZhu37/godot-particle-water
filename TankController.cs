using Godot;

internal enum TankTool { None, Block, Duck, Water, Stir }

// The UI gets first chance at new gestures and at motion for the water brush.
internal sealed class TankController
{
    private readonly TankView _view;
    private readonly ParticleSolver _solver;
    private readonly DamBreak _scene;
    private TankTool _tool;
    private bool _pulling, _orbiting, _stroking, _motionInWorld;
    private Vector2 _stirPixel, _stirMotion;
    internal bool PlacingWater => _tool == TankTool.Water;
    private bool Placing => _tool is TankTool.Block or TankTool.Duck or TankTool.Water;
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
        Input.SetDefaultCursorShape(Input.CursorShape.Cross);
        if (tool == TankTool.Water) _scene.WaterHint("点击水槽内的空处放入水团 · 可连续放置 · Esc 结束");
        if (tool == TankTool.Duck) _scene.WaterHint("点击水槽放置橡胶鸭 · Esc 取消");
        if (tool == TankTool.Stir) _scene.WaterHint("按住左键拖动搅水 · Esc 退出");
        UpdatePreview();
    }

    internal bool Cancel()
    {
        bool active = Active;
        if (_tool != TankTool.None) {
            _view.Preview(null);
            _scene.WaterHint("");
            Input.SetDefaultCursorShape(Input.CursorShape.Arrow);
        }
        if (_pulling) RenderingServer.CallOnRenderThread(Callable.From(_solver.ReleaseGrab));
        StopStroking();
        _tool = TankTool.None;
        _pulling = _orbiting = false;
        return active;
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
        var camera = _view.Camera;
        var origin = camera.ProjectRayOrigin(_stirPixel);
        var displacement = origin - camera.ProjectRayOrigin(_stirPixel - motion);
        var acceleration = (displacement * (7f / (steps * ParticleSolver.Dt))).LimitLength(45f);
        return new WaterStir(origin, camera.ProjectRayNormal(_stirPixel), acceleration);
    }

    internal void UpdatePreview()
    {
        if (!Placing) return;
        var viewport = _scene.GetViewport();
        var pixel = viewport.GetMousePosition();
        _view.Preview(viewport.GuiGetHoveredControl() == null && viewport.GetVisibleRect().HasPoint(pixel)
            ? _view.PlacementAt(pixel,_tool) : null,_tool);
    }

    internal bool CapturedInput(InputEvent ev)
    {
        if (ev is InputEventMouseButton { Pressed: false } release) {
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
        if (_stroking) _motionInWorld = false;
        if (!(_pulling || _orbiting)) return false;
        if (_orbiting) _view.Rotate(motion.Relative);
        if (_pulling) SendRay(motion.Position, false);
        return true;
    }

    internal bool WorldInput(InputEvent ev)
    {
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
                StopStroking();
                _orbiting = true;
                return true;
            case MouseButton.Left when _tool == TankTool.Stir:
                _stroking = _scene.Running && !_orbiting;
                return true;
            case MouseButton.Left when Placing:
                if (_view.PlacementAt(button.Position,_tool) is Vector3 point) {
                    if (PlacingWater) _scene.PlaceWater(point);
                    else {
                        bool duck = _tool == TankTool.Duck;
                        Cancel();
                        if (duck) _scene.PlaceDuck(point);
                        else _scene.PlaceCube(point);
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
        var origin = _view.Camera.ProjectRayOrigin(pixel);
        var direction = _view.Camera.ProjectRayNormal(pixel);
        RenderingServer.CallOnRenderThread(Callable.From(() => _solver.SetGrabRay(origin,direction,pick)));
    }
}
