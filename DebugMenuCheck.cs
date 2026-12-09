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
        await CheckHomeConsole(scene);
        GD.Print("DEBUG_MENU_OK drag/place/open/navigate/dismiss/no_click_through");
    }

    private static async Task CheckHomeConsole(DamBreak scene)
    {
        var viewport = scene.GetViewport();
        void Tap(Key key)
        {
            using var input = new InputEventKey { Keycode = key, Pressed = true };
            viewport.PushInput(input, true);
            input.Pressed = false;
            viewport.PushInput(input, true);
        }
        await Click(scene, "DebugHome");
        var grid = (GridContainer)scene.FindChild("HomeCategories", true, false);
        var tile = (Button)scene.FindChild("WaterCommandPage", true, false);
        if (grid.Columns != 2 || grid.GetChildCount() != 6 || grid.GetChild(5) != tile)
            throw new InvalidOperationException("命令入口没有集成在首页第六格");
        var bounds = tile.GetGlobalRect();
        using var motion = new InputEventMouseMotion { Position = bounds.GetCenter() };
        viewport.PushInput(motion, true);
        await scene.ToSignal(scene.GetTree().CreateTimer(0.25), SceneTreeTimer.SignalName.Timeout);
        if (!tile.GetGlobalRect().IsEqualApprox(bounds))
            throw new InvalidOperationException("悬停移动了分类的点击区域");
        if (!Mathf.IsEqualApprox(tile.GetNode<Control>("Face").Position.Y, -3f))
            throw new InvalidOperationException("指针进入时分类卡片没有上浮");
        await Click(scene, "WaterCommandPage");
        var entry = (LineEdit)scene.FindChild("WaterCommandInput", true, false);
        var output = (RichTextLabel)scene.FindChild("WaterCommandOutput", true, false);
        if (!entry.IsVisibleInTree() || !entry.HasFocus())
            throw new InvalidOperationException("命令页打开后未聚焦内嵌输入框");
        entry.Text = "water debug status";
        entry.CaretColumn = entry.Text.Length;
        Tap(Key.Home);
        if (!entry.IsVisibleInTree() || entry.CaretColumn != 0)
            throw new InvalidOperationException("编辑命令时 Home 没有移到行首");
        Tap(Key.Enter);
        await Layout(scene);
        if (!output.GetParsedText().Contains(FormattableString.Invariant($"{scene.ParticleCount:N0} 颗粒子"), StringComparison.Ordinal)
            || !string.IsNullOrEmpty(entry.Text))
            throw new InvalidOperationException("内嵌命令没有返回实时粒子状态");
        Tap(Key.Up);
        if (entry.Text != "water debug status")
            throw new InvalidOperationException("内嵌命令无法调出历史");
        Tap(Key.Escape);
        await Layout(scene);
        if (!tile.IsVisibleInTree() || entry.IsVisibleInTree())
            throw new InvalidOperationException("Esc 没有返回 Home 首页");
        await Click(scene, "DebugHome");
        GD.Print("HOME_CONSOLE_OK six_tiles/stable_hit_region/focus/caret/live_status/history/back");
    }
}
