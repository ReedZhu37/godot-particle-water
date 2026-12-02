using Godot;

// New gestures start in the 3D viewport. An active drag owns motion and release even over the HUD.
internal sealed class TankController
{
    private readonly TankView _view;
    private readonly ParticleSolver _solver;
    private readonly DamBreak _scene;
    private bool _placing, _water, _pulling, _orbiting;
    internal bool PlacingWater => _placing && _water;
    internal bool Active => _placing || _pulling || _orbiting;

    internal TankController(DamBreak scene, TankView view, ParticleSolver solver)
    {
        _scene = scene;
        _view = view;
        _solver = solver;
    }

    internal void TogglePlacement(bool water=false)
    {
        bool enable = !_placing || water!=_water;
        Cancel();
        _placing = enable;
        _water = water;
        if (enable) {
            Input.SetDefaultCursorShape(Input.CursorShape.Cross);
            if (water) _scene.WaterHint("点击水槽内的空处放入水团 · 可连续放置 · Esc 结束");
            UpdatePreview();
        }
    }

    internal bool Cancel()
    {
        bool active = Active;
        if (_placing) {
            _view.Preview(null);
            if (_water) _scene.WaterHint("");
            Input.SetDefaultCursorShape(Input.CursorShape.Arrow);
        }
        if (_pulling) RenderingServer.CallOnRenderThread(Callable.From(_solver.ReleaseGrab));
        _placing = _pulling = _orbiting = false;
        return active;
    }

    internal void UpdatePreview()
    {
        if (!_placing) return;
        var viewport = _scene.GetViewport();
        var pixel = viewport.GetMousePosition();
        _view.Preview(viewport.GuiGetHoveredControl() == null && viewport.GetVisibleRect().HasPoint(pixel)
            ? _view.PlacementAt(pixel,_water) : null,_water);
    }

    internal bool CapturedInput(InputEvent ev)
    {
        if (ev is InputEventMouseButton { Pressed: false } release) {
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
        if (ev is not InputEventMouseMotion motion || !(_pulling || _orbiting)) return false;
        if (_orbiting) _view.Rotate(motion.Relative);
        if (_pulling) SendRay(motion.Position, false);
        return true;
    }

    internal bool BeginInput(InputEvent ev)
    {
        if (ev is not InputEventMouseButton { Pressed: true } button) return false;
        switch (button.ButtonIndex) {
            case MouseButton.WheelUp:
            case MouseButton.WheelDown:
                float factor = button.Factor > 0 ? button.Factor : 1f;
                _view.Zoom(Mathf.Pow(0.92f, button.ButtonIndex == MouseButton.WheelUp ? factor : -factor));
                if (_pulling) SendRay(button.Position,false);
                return true;
            case MouseButton.Right:
                _orbiting = true;
                return true;
            case MouseButton.Left when _placing:
                if (_view.PlacementAt(button.Position,_water) is Vector3 point) {
                    if (_water) _scene.PlaceWater(point);
                    else { Cancel(); _scene.PlaceCube(point); }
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
