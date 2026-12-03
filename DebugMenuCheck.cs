using Godot;
using System;
using System.Threading.Tasks;

internal static class DebugMenuCheck
{
    private static async Task Layout(DamBreak scene)
    {
        await scene.ToSignal(scene.GetTree(), SceneTree.SignalName.ProcessFrame);
        await scene.ToSignal(scene.GetTree(), SceneTree.SignalName.ProcessFrame);
    }

    private static void Pointer(DamBreak scene, Vector2 where, bool down)
    {
        using var ev = new InputEventMouseButton { Position = where, ButtonIndex = MouseButton.Left, Pressed = down,
            ButtonMask = down ? MouseButtonMask.Left : 0 };
        scene.GetViewport().PushInput(ev, true);
    }

    internal static async Task Click(DamBreak scene, string name)
    {
        var control = (Control)scene.FindChild(name, true, false);
        if (!control.IsVisibleInTree()) throw new InvalidOperationException($"菜单控件不可见 {name}");
        var center = control.GetGlobalRect().GetCenter();
        Pointer(scene, center, true);
        Pointer(scene, center, false);
        await Layout(scene);
    }

    internal static async Task CheckDrag(DamBreak scene)
    {
        var handle = (Control)scene.FindChild("DebugHome", true, false);
        var panel = (Control)scene.FindChild("DebugMenu", true, false);
        var viewport = scene.GetViewport();
        var start = handle.GetGlobalRect().GetCenter();
        var tank = viewport.GetCamera3D().UnprojectPosition(new Vector3(3.2f, 2f, 0.8f));
        void Drag(Vector2 to) {
            Vector2 from = handle.GetGlobalRect().GetCenter();
            Pointer(scene,from,true);
            using var move = new InputEventMouseMotion { Position = to, Relative = to-from, ButtonMask = MouseButtonMask.Left };
            viewport.PushInput(move,true);
            Pointer(scene,to,false);
        }
        if (panel.Visible) throw new InvalidOperationException("初始菜单应当收起");
        Drag(tank);
        if (panel.Visible || handle.GetGlobalRect().GetCenter().DistanceTo(tank)>2)
            throw new InvalidOperationException("拖放按钮失败");
        Drag(Vector2.Zero);
        await Click(scene,"DebugHome");
        if (!panel.Visible || !viewport.GetVisibleRect().Encloses(panel.GetGlobalRect()))
            throw new InvalidOperationException("边缘菜单越界");
        await Click(scene,"WaterVisualPage");
        Pointer(scene,tank,true);
        Pointer(scene,tank,false);
        if (panel.Visible || (await scene.ReadCube())[15] != 0)
            throw new InvalidOperationException("收起菜单时误触投掷");
        Drag(start);
        GD.Print("DEBUG_MENU_OK drag/place/open/navigate/dismiss/no_click_through");
    }
}
