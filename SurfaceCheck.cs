using Godot;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

internal static class SurfaceCheck
{
    internal static async Task CheckTankRotation(DamBreak scene)
    {
        var viewport = scene.GetViewport();
        var camera = viewport.GetCamera3D();
        var cameraPose = camera.GlobalTransform;
        var tank = scene.GetNode<Node3D>("TankFrame");
        var center = ParticleSolver.Tank * 0.5f;
        var initial = await scene.ReadParticles();
        var screenCenter = camera.UnprojectPosition(center);
        var glass = camera.Compositor.CompositorEffects.OfType<TankGlass>().Last();
        string? frames = OS.GetCmdlineUserArgs().FirstOrDefault(s => s.StartsWith("--surface-frames="))?.Split('=', 2)[1];

        void KeyPress(Key key) {
            using var ev = new InputEventKey { Pressed = true, Keycode = key };
            viewport.PushInput(ev, true);
        }
        void Pointer(Vector2 pixel, bool pressed) {
            using var ev = new InputEventMouseButton { Position = pixel, Pressed = pressed,
                ButtonIndex = MouseButton.Left, ButtonMask = pressed ? MouseButtonMask.Left : 0 };
            viewport.PushInput(ev, true);
        }
        void Drag(Vector2 delta, bool spin = false) {
            Pointer(screenCenter, true);
            using var ev = new InputEventMouseMotion { Position = screenCenter + delta, Relative = delta,
                ButtonMask = MouseButtonMask.Left, ShiftPressed = spin };
            viewport.PushInput(ev, true);
            Pointer(ev.Position, false);
        }
        async Task<Image> Shot() {
            await scene.ToSignal(scene.GetTree(), SceneTree.SignalName.ProcessFrame);
            RenderingServer.ForceDraw(false);
            return viewport.GetTexture().GetImage();
        }
        Vector2I At(Image image, Vector3 point) =>
            (Vector2I)(camera.UnprojectPosition(point) / viewport.GetVisibleRect().Size * image.GetSize()).Round();

        using var glazed = await Shot();
        glass.Enabled = false;
        using var clear = await Shot();
        glass.Enabled = true;
        scene.SetWaterDisplay(false);
        using var glazedBeads = await Shot();
        glass.Enabled = false;
        using var clearBeads = await Shot();
        glass.Enabled = true;
        scene.SetWaterDisplay(true);
        var rim = At(glazed, new Vector3(center.X, ParticleSolver.Tank.Y, ParticleSolver.Tank.Z + 0.07f));
        var opening = At(glazed, new Vector3(0.5f, 1f, 0.5f) * ParticleSolver.Tank);
        float surfaceGlass = Difference(glazed, clear, rim, 2);
        float particleGlass = Difference(glazedBeads, clearBeads, rim, 2);
        float openTop = Difference(glazed, clear, opening, 2);
        if (surfaceGlass < 0.08f || particleGlass < 0.08f || openTop > 0.005f)
            throw new InvalidOperationException($"玻璃渲染异常 surface={surfaceGlass:F3} particles={particleGlass:F3} opening={openTop:F3}");
        GD.Print($"TANK_GLASS_OK surface={surfaceGlass:F3} particles={particleGlass:F3} opening={openTop:F3}");
        await DebugMenuCheck.Click(scene, "DebugHome");
        await DebugMenuCheck.Click(scene, "WaterInteractionPage");
        await DebugMenuCheck.Click(scene, "RotateTank");
        Drag(new Vector2(90, 0), spin: true);
        if (tank.Basis.IsEqualApprox(Basis.Identity) || !tank.Basis.Y.IsEqualApprox(Vector3.Up))
            throw new InvalidOperationException("Shift 拖动未使玻璃缸绕竖轴转动");
        Drag(new Vector2(110, 0));
        var tilted = tank.GlobalTransform;
        var down = tilted.Basis.Inverse() * Vector3.Down;
        var downhill = new Vector3(down.X, 0, down.Z);
        if (downhill.Length() < 0.5f || !(tilted * center).IsEqualApprox(center) ||
            !camera.GlobalTransform.IsEqualApprox(cameraPose) || !initial.SequenceEqual(await scene.ReadParticles()))
            throw new InvalidOperationException("倾斜没有保持旋转中心、相机和暂停时的局部粒子状态");

        using var wet = await Shot();
        var effect = camera.Compositor.CompositorEffects.OfType<WaterSurface>().Single();
        effect.Enabled = false;
        using var dry = await Shot();
        effect.Enabled = true;
        var waterCenter = camera.UnprojectPosition(tilted * new Vector3(2.75f, 4.22f, 3.2f));
        var waterPixel = (Vector2I)(waterCenter / viewport.GetVisibleRect().Size * wet.GetSize()).Round();
        if (Difference(wet, dry, waterPixel) < 0.06f)
            throw new InvalidOperationException("连续水面未跟随玻璃缸旋转");

        KeyPress(Key.Escape);
        KeyPress(Key.B);
        var placementPixel = camera.UnprojectPosition(tilted * new Vector3(1.4f, 5.6f, 1.4f));
        Pointer(placementPixel, true);
        Pointer(placementPixel, false);
        var placed = await scene.ReadCube();
        var blockCenter = new Vector3(placed[3], placed[7], placed[11]);
        if (placed[15] <= 0 || camera.UnprojectPosition(tilted * blockCenter).DistanceTo(placementPixel) > 1f)
            throw new InvalidOperationException("旋转后方块未沿鼠标射线放置");

        scene.PlaceCube(new Vector3(5.6f, 5.6f, 5.6f));
        scene.SingleStep();
        var falling = await scene.ReadParticles();
        var cube = await scene.ReadCube();
        var blockVelocity = new Vector3(cube[12], cube[13], cube[14]);
        float vx = falling.Where((_, i) => i % 8 == 4).Average();
        float vz = falling.Where((_, i) => i % 8 == 6).Average();
        if (downhill.Dot(new Vector3(vx, 0, vz)) < 0.02f || downhill.Dot(blockVelocity) < 0.02f)
            throw new InvalidOperationException("倾斜后水和方块未沿下坡方向运动");

        await DebugMenuCheck.Click(scene, "DebugHome");
        await DebugMenuCheck.Click(scene, "WaterInteractionPage");
        await DebugMenuCheck.Click(scene, "ResetTankRotation");
        if (!tank.Transform.IsEqualApprox(Transform3D.Identity) || scene.StepCount != 1 ||
            !falling.SequenceEqual(await scene.ReadParticles()))
            throw new InvalidOperationException("摆正玻璃缸改变了模拟进度或未恢复角度");
        scene.CancelInteraction();
        KeyPress(Key.Escape);
        KeyPress(Key.Escape);
        KeyPress(Key.F);
        Drag(new Vector2(1500, 0));
        float tilt = Mathf.RadToDeg(Vector3.Up.AngleTo(tank.Basis.Y));
        if (!Mathf.IsEqualApprox(tilt, 75f)) throw new InvalidOperationException($"倾斜范围错误 {tilt:F2}°");
        KeyPress(Key.R);
        if (!tank.Transform.IsEqualApprox(Transform3D.Identity) || !initial.SequenceEqual(await scene.ReadParticles()))
            throw new InvalidOperationException("场景重置未恢复玻璃缸及水体初态");
        GD.Print("TANK_ROTATION_OK menu/shortcut/spin/tilt/pivot/surface/placement/gravity/reset");

        camera.LookAtFromPosition(center + new Vector3(0.1f, -1f, 0.28f).Normalized() * 11f, center);
        camera.ForceUpdateTransform();
        using var wetBase = await Shot();
        effect.Enabled = false;
        using var dryBase = await Shot();
        glass.Enabled = false;
        using var background = await Shot();
        glass.Enabled = effect.Enabled = true;
        float baseGlass = Difference(dryBase, background, At(dryBase, new Vector3(center.X, 0, center.Z)), 2);
        float throughBase = Difference(wetBase, dryBase, At(wetBase, new Vector3(2.75f, 4.22f, 3.2f)), 2);
        camera.GlobalTransform = cameraPose;
        camera.ForceUpdateTransform();
        if (baseGlass < 0.005f || throughBase < 0.06f)
            throw new InvalidOperationException($"缸底玻璃异常 glass={baseGlass:F3} water_through_base={throughBase:F3}");
        GD.Print($"TANK_GLASS_BASE_OK glass={baseGlass:F3} water_through_base={throughBase:F3}");
        if (frames != null) await CaptureGlass(scene, camera, effect, Shot, frames);
    }

    private static async Task CaptureGlass(DamBreak scene, Camera3D camera, WaterSurface water,
        Func<Task<Image>> shot, string frames)
    {
        Directory.CreateDirectory(frames);
        var layers = scene.GetChildren().OfType<CanvasLayer>().Where(layer => layer.Visible).ToArray();
        var initialPose = camera.GlobalTransform;
        float initialSize = camera.Size;
        var settings = water.Settings;
        var center = ParticleSolver.Tank * 0.5f;
        using var checkerImage = Image.CreateEmpty(32, 20, false, Image.Format.Rgb8);
        var dark = new Color("3b403f");
        var light = new Color("494b49");
        for (int y = 0; y < checkerImage.GetHeight(); y++)
        for (int x = 0; x < checkerImage.GetWidth(); x++)
            checkerImage.SetPixel(x, y, (x + y) % 2 == 0 ? dark : light);
        var checkerMesh = new QuadMesh {
            Material = new StandardMaterial3D {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                AlbedoTexture = ImageTexture.CreateFromImage(checkerImage),
                TextureFilter = BaseMaterial3D.TextureFilterEnum.Nearest
            }
        };
        var checker = new MeshInstance3D { Mesh = checkerMesh, Visible = false,
            Position = new Vector3(0f, 0f, -24f), CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
        camera.AddChild(checker);
        (string Name, Vector3 View, float Size)[] views = {
            ("front", new Vector3(0.08f, 0.22f, 1f), initialSize),
            ("three-quarter", new Vector3(0.50f, 0.43f, 1f), initialSize),
            ("reference", new Vector3(-0.795f, 1.55f, 1f), initialSize * 1.12f),
            ("high", new Vector3(-0.70f, 1.65f, 1f), initialSize * 1.15f),
            ("underside", new Vector3(0.35f, -1f, 0.5f), initialSize * 1.15f)
        };

        async Task Gallery(string state)
        {
            foreach (var (name, view, size) in views)
            {
                camera.LookAtFromPosition(center + view.Normalized() * 11f, center);
                if (name == "reference") camera.RotateObjectLocal(Vector3.Back, Mathf.DegToRad(9.5f));
                camera.Size = size;
                camera.ForceUpdateTransform();
                var viewportSize = camera.GetViewport().GetVisibleRect().Size;
                checkerMesh.Size = new Vector2(size * viewportSize.X / viewportSize.Y, size) * 1.005f;
                using var image = await shot();
                string path = Path.Combine(frames, $"{state}-{name}.png");
                if (image.SavePng(path) != Error.Ok) throw new IOException(path);
            }
        }

        try
        {
            foreach (var layer in layers) layer.Hide();
            water.Enabled = false;
            await Gallery("empty");
            checker.Show();
            await Gallery("checker");
            checker.Hide();

            // Fill to half the physical height at the solver's regular rest spacing.
            var grid = scene.Grid;
            int height = Mathf.RoundToInt(center.Y / grid.Spacing);
            var particles = new float[grid.BasinColumns * grid.Slices * height * 8];
            int i = 0;
            for (int y = 0; y < height; y++)
            for (int z = 0; z < grid.Slices; z++)
            for (int x = 0; x < grid.BasinColumns; x++, i += 8)
            {
                particles[i] = (x + 0.5f) * grid.Spacing;
                particles[i + 1] = (y + 0.5f) * grid.Spacing;
                particles[i + 2] = (z + 0.5f) * grid.Spacing;
                particles[i + 3] = 1f;
            }
            RenderingServer.CallOnRenderThread(Callable.From(() => { water.Settings = settings.With(WaterSettings.Refraction, 0f); }));
            scene.RestoreWaterForCheck(particles, 0);
            water.Enabled = true;
            await Gallery("half-full");
            GD.Print($"TANK_GLASS_CAPTURE_OK views={views.Length} water_height={height * grid.Spacing:F2} frames={frames}");
        }
        finally
        {
            checker.Free();
            RenderingServer.CallOnRenderThread(Callable.From(() => { water.Settings = settings; }));
            scene.ResetWater(WaterStart.Fall, false);
            camera.GlobalTransform = initialPose;
            camera.Size = initialSize;
            foreach (var layer in layers) layer.Show();
        }
    }

    // Exercise the actual camera, compositor and input, and compare rendered pixels at fixed poses.
    public static async Task Run(DamBreak scene)
    {
        string? dir=OS.GetCmdlineUserArgs().FirstOrDefault(s=>s.StartsWith("--surface-frames="))?.Split('=',2)[1];
        var viewport=scene.GetViewport();
        var camera=viewport.GetCamera3D();
        var effect=camera.Compositor.CompositorEffects.OfType<WaterSurface>().Single();
        async Task Frame() => await scene.ToSignal(scene.GetTree(),SceneTree.SignalName.ProcessFrame);
        async Task<Image> Shot(string? name=null)
        {
            await Frame();
            RenderingServer.ForceDraw(false);
            var image=viewport.GetTexture().GetImage();
            if (name!=null && dir!=null && image.SavePng(Path.Combine(dir,name+".png"))!=Error.Ok)
                throw new IOException(name);
            return image;
        }
        void KeyPress(Key key) {
            using var input=new InputEventKey{Pressed=true,Keycode=key};
            scene._UnhandledInput(input);
        }
        Vector2I At(Image img, Vector3 world)
        {
            Vector2 uv=camera.UnprojectPosition(world) / viewport.GetVisibleRect().Size;
            return (Vector2I)(uv*img.GetSize()).Round();
        }
        async Task Movie(string action,int last)
        {
            for(int n=0; n<=last; n+=3) {
                if(n>0) scene.Advance(3);
                if(dir!=null) {
                    using var image=await Shot($"{action}-{n:000}");
                    KeyPress(Key.V);
                    using var particles=await Shot($"{action}-particles-{n:000}");
                    KeyPress(Key.V);
                }
            }
        }
        if (!scene.SurfaceVisible) throw new InvalidOperationException("水面视图未启用");
        var initial=await scene.ReadParticles();
        using var surface=await Shot("fall-surface");
        effect.Enabled=false;
        using var dry=await Shot("fall-dry");
        effect.Enabled=true;
        var wetPoint=At(surface,new Vector3(3.1f,4.2f,2.4f));
        var emptyPoint=At(surface,new Vector3(3.1f,0.7f,3.0f));
        float wet=Difference(surface,dry,wetPoint), empty=Difference(surface,dry,emptyPoint);
        KeyPress(Key.V);
        using var beads=await Shot("fall-particles");
        float modeDelta=Difference(surface,beads,wetPoint);
        if(scene.SurfaceVisible || wet<0.06f || empty>0.01f || modeDelta<0.07f)
            throw new InvalidOperationException($"水面或空区像素验证失败，wet={wet:F4}, empty={empty:F4}, modes={modeDelta:F4}");
        await CheckParticleColors(scene, initial, Shot, At);
        await DebugMenuCheck.CheckDrag(scene);
        await DebugMenuCheck.Click(scene,"DebugHome");
        await DebugMenuCheck.Click(scene,"WaterVisualPage");
        await DebugMenuCheck.Click(scene,"WaterDisplay");
        await DebugMenuCheck.Click(scene,"DebugHome");
        if(!scene.SurfaceVisible || scene.StepCount!=0 || !initial.SequenceEqual(await scene.ReadParticles()))
            throw new InvalidOperationException("视图切换影响了求解器");
        await CheckComparison(scene, Shot, surface, beads, At(surface,new Vector3(2.1f,4.2f,3.8f)), wetPoint);
        if(scene.StepCount!=0 || !initial.SequenceEqual(await scene.ReadParticles()))
            throw new InvalidOperationException("分屏对比影响了求解器");
        await CheckDrops(scene,Shot);
        // One layer of particles, stretched in-plane at a stationary wave rim.
        KeyPress(Key.T);
        var sheet=await scene.ReadParticles();
        const int columns=8, rows=5;
        float pitch=1.65f*scene.Grid.Spacing;
        var corner=new Vector3(2.4f,2.3f,0.8f);
        for(int y=0;y<rows;y++)
        for(int x=0;x<columns;x++) {
            int i=8*(y*columns+x);
            sheet[i]=corner.X+x*pitch; sheet[i+1]=corner.Y+y*pitch; sheet[i+2]=corner.Z;
        }
        scene.RestoreWaterForCheck(sheet,0);
        effect.Enabled=false;
        using var sheetDry=await Shot();
        effect.Enabled=true;
        using var rim=await Shot("stretched-sheet");
        float minWet=1f;
        for(int x=1;x<columns-2;x++) {
            var gap=corner+new Vector3(x+0.5f,rows-1.5f,0)*pitch;
            minWet=Math.Min(minWet,Difference(rim,sheetDry,At(rim,gap),1));
        }
        float outside=Difference(rim,sheetDry,At(rim,corner+new Vector3(3,rows,0)*pitch),1);
        if(minWet<0.015f || outside>0.01f)
            throw new InvalidOperationException($"水片边缘间隙异常，片内 {minWet:F3}，片外 {outside:F3}");
        GD.Print($"SHEET_OK between_particles={minWet:F3} outside={outside:F3}");
        KeyPress(Key.C);
        var dropletState=await scene.ReadParticles();
        var dropIndices=Enumerable.Range(0,scene.Grid.Count).Where(i=>dropletState[8*i+1]>2).ToArray();
        if(dropIndices.Length!=514 || scene.Running)
            throw new InvalidOperationException("双滴场景初态错误");
        Vector3 Center(float[] s) {
            var sum=Vector3.Zero;
            foreach(int i in dropIndices) sum+=new Vector3(s[8*i],s[8*i+1],s[8*i+2]);
            return sum/dropIndices.Length;
        }
        effect.Enabled=false;
        using var clear=await Shot();
        effect.Enabled=true;
        using var separate=await Shot("merge-000");
        float gapBefore=Difference(separate,clear,At(separate,Center(dropletState)),1);
        scene.Toggle();
        float bridge=0;
        for(int n=1;n<=60;n++) {
            scene.Advance(1);
            if(dir!=null || n==30) {
                using var img=await Shot($"merge-{n:000}");
                if(n==30) bridge=Difference(img,clear,At(img,Center(await scene.ReadParticles())),1);
            }
        }
        if(gapBefore>0.015f || bridge<0.025f)
            throw new InvalidOperationException($"双滴接近后的液桥未显示，前={gapBefore:F3}，后={bridge:F3}");
        GD.Print($"MERGE_OK points={dropIndices.Length} gap_before={gapBefore:F3} neck_at_step30={bridge:F3}");
        scene.ResetWater(WaterStart.Fall);
        await Movie("fall",150);
        KeyPress(Key.T);
        scene.SelectMaterial(BlockMaterial.Pine);
        scene.ThrowCube();
        using var air=await Shot("block-air");
        effect.Enabled=false;
        using var airDry=await Shot();
        effect.Enabled=true;
        var c=await scene.ReadCube();
        float airDelta=Difference(air,airDry,At(air,new Vector3(c[3],c[7],c[11])));
        if(airDelta>0.018f) throw new InvalidOperationException($"空中方块遮挡错误 {airDelta:F4}");
        await Movie("pine",180);
        KeyPress(Key.T);
        scene.SelectMaterial(BlockMaterial.Steel);
        scene.ThrowCube();
        for(int i=0;i<80;i++) scene.Advance(3);
        using var steel=await Shot("steel-surface");
        effect.Enabled=false;
        using var steelDry=await Shot("steel-dry");
        effect.Enabled=true;
        c=await scene.ReadCube();
        float underwater=Difference(steel,steelDry,At(steel,new Vector3(c[3],c[7],c[11])));
        if(underwater<0.015f) throw new InvalidOperationException($"水下方块未获得水色 {underwater:F4}");
        // Render after camera orbit, zoom and viewport reallocation.
        using var press=new InputEventMouseButton{Pressed=true,ButtonIndex=MouseButton.Right};
        scene._UnhandledInput(press);
        using var orbit=new InputEventMouseMotion{Relative=new Vector2(110,45),ButtonMask=MouseButtonMask.Right};
        scene._Input(orbit);
        using var release=new InputEventMouseButton{ButtonIndex=MouseButton.Right};
        scene._Input(release);
        using var zoom=new InputEventMouseButton{Pressed=true,ButtonIndex=MouseButton.WheelUp};
        scene._UnhandledInput(zoom);
        var window=scene.GetWindow();
        Vector2I original=window.Size;
        window.Size=new Vector2I(917,639);
        await Frame(); await Frame();
        using var resized=await Shot("orbit-resized");
        effect.Enabled=false;
        using var resizedDry=await Shot();
        effect.Enabled=true;
        float rotated=Difference(resized,resizedDry,At(resized,new Vector3(1.5f,0.5f,0.8f)));
        if(resized.GetSize()==steel.GetSize() || rotated<0.035f)
            throw new InvalidOperationException($"窗口缩放或旋转后的水面无效，size={resized.GetSize()}, delta={rotated:F4}");
        window.Size=original;
        scene.ResetWater(WaterStart.Fall, false);
        GD.Print($"SURFACE_OK wet={wet:F3} dry={empty:F3} toggle={modeDelta:F3} airborne={airDelta:F3} underwater={underwater:F3} resized={rotated:F3}");
    }

    internal static async Task CompareStyles(DamBreak scene, bool entryStudy = false)
    {
        var viewport = scene.GetViewport();
        var dir = OS.GetCmdlineUserArgs().FirstOrDefault(s => s.StartsWith("--surface-frames="))?.Split('=', 2)[1];
        if (dir != null) Directory.CreateDirectory(dir);

        async Task<Image> Capture(string? name)
        {
            await scene.ToSignal(scene.GetTree(), SceneTree.SignalName.ProcessFrame);
            RenderingServer.ForceDraw(false);
            var image = viewport.GetTexture().GetImage();
            if (dir != null && name != null && image.SavePng(Path.Combine(dir, name + ".png")) != Error.Ok)
                throw new IOException(name);
            return image;
        }

        void SwitchStyle()
        {
            using var key = new InputEventKey { Keycode = Key.H, Pressed = true };
            scene._UnhandledInput(key);
        }

        async Task<float> StrokeDifference(Vector3 surfacePoint)
        {
            var camera = viewport.GetCamera3D();
            var effect = camera.Compositor.CompositorEffects.OfType<WaterSurface>().Single();
            var original = effect.Settings;
            using var painted = await Capture(null);
            try
            {
                RenderingServer.CallOnRenderThread(Callable.From(() => {
                    effect.Settings = original.With(WaterSettings.SurfaceStrokes, 0f);
                }));
                using var plain = await Capture(null);
                var uv = camera.UnprojectPosition(surfacePoint) / viewport.GetVisibleRect().Size;
                return Difference(painted, plain, (Vector2I)(uv * painted.GetSize()), painted.GetHeight() / 22);
            }
            finally
            {
                RenderingServer.CallOnRenderThread(Callable.From(() => { effect.Settings = original; }));
            }
        }

        async Task Pair(string name, bool checkState = false)
        {
            var before = checkState ? await scene.ReadParticles() : null;
            using var toon = await Capture(name + "-toon");
            SwitchStyle();
            using var natural = await Capture(name + "-natural");
            SwitchStyle();
            if (before == null) return;
            using var restored = await Capture(name + "-restored");
            // The airborne upper face differs by body shading and highlights alone.
            var wet = viewport.GetCamera3D().UnprojectPosition(new Vector3(2.75f, 5.45f, 3.2f));
            var air = viewport.GetCamera3D().UnprojectPosition(new Vector3(3.1f, 0.7f, 3.0f));
            Vector2 scale = (Vector2)natural.GetSize() / viewport.GetVisibleRect().Size;
            int wetRadius = Mathf.Max(4, natural.GetHeight() / 22);
            float waterDelta = Difference(natural, toon, (Vector2I)(wet * scale), wetRadius);
            float airDelta = Difference(natural, toon, (Vector2I)(air * scale));
            if (waterDelta < 0.03f || airDelta > 0.01f || Difference(toon, restored, (Vector2I)(wet * scale), wetRadius) > 0.01f
                || !before.SequenceEqual(await scene.ReadParticles()))
                throw new InvalidOperationException($"动画水面切换异常 wet={waterDelta:F3} air={airDelta:F3}");
            GD.Print($"TOON_SWITCH_OK wet={waterDelta:F3} air={airDelta:F3} particles={before.Length / 8}");
        }

        if (!scene.SurfaceVisible || !scene.ToonWater)
            throw new InvalidOperationException("启动时应显示动画水面");
        if (entryStudy)
        {
            await StudyPineEntry(scene, Capture);
            if (OS.GetCmdlineUserArgs().Contains("--entry-slowmo"))
            {
                var camera = viewport.GetCamera3D();
                var originalPose = camera.GlobalTransform;
                float originalSize = camera.Size;
                var original = DamBreak.SessionSettings;
                try
                {
                    // Frame all three drop pairs closely enough to resolve their air gaps.
                    var center = new Vector3(2.85f, 2.65f, 0.8f);
                    camera.LookAtFromPosition(center + originalPose.Basis.Z * 10f, center);
                    camera.Size = 3.9f;
                    camera.ForceUpdateTransform();
                    scene.ApplySettings(original.With(WaterSettings.SheetContinuity, 1));
                    await CheckDrops(scene, Capture);
                }
                finally
                {
                    scene.ApplySettings(original);
                    camera.GlobalTransform = originalPose;
                    camera.Size = originalSize;
                }
            }
            return;
        }
        await Pair("fall", true);
        float ballStrokes = await StrokeDifference(new Vector3(2.75f, 5.6f, 3.2f));
        scene.Toggle();
        for (int step = 96; step <= 156; step += 3)
        {
            scene.Advance(step == 96 ? 96 : 3);
            await Pair($"fall-{step:000}");
        }
        scene.ResetWater(WaterStart.Basin);
        float poolStrokes = await StrokeDifference(new Vector3(3.2f, scene.Grid.BasinLayers * scene.Grid.Spacing, 3.2f));
        if (ballStrokes > 0.001f || poolStrokes < 0.005f)
            throw new InvalidOperationException($"水纹覆盖异常，悬空水球 {ballStrokes:F4}，池面 {poolStrokes:F4}");
        GD.Print($"SURFACE_STROKES_OK ball={ballStrokes:F4} pool={poolStrokes:F4}");
        scene.SelectMaterial(BlockMaterial.Pine);
        scene.ThrowCube();
        for (int step = 0; step <= 120; step += 3)
        {
            if (step > 0) scene.Advance(3);
            await Pair($"block-{step:000}");
            if (step == 72 && dir != null)
            {
                var water = viewport.GetCamera3D().Compositor.CompositorEffects.OfType<WaterSurface>().Single();
                var original = water.Settings;
                RenderingServer.CallOnRenderThread(Callable.From(() => {
                    water.Settings = original.With(WaterSettings.SurfaceStrokes, 0f);
                }));
                using var before = await Capture("block-072-before-strokes");
                RenderingServer.CallOnRenderThread(Callable.From(() => { water.Settings = original; }));
                using var after = await Capture("block-072-after-strokes");
            }
        }
        scene.ResetWater(WaterStart.Fall, false);
        GD.Print("TOON_OK paired fall and pine impact");
    }

    private static async Task CheckComparison(DamBreak scene, Func<string?,Task<Image>> shot,
        Image surface, Image particles, Vector2I left, Vector2I right)
    {
        var viewport = scene.GetViewport();
        var divider = (Control)scene.FindChild("WaterComparisonDivider", true, false);
        void KeyPress(Key key)
        {
            using var ev = new InputEventKey { Keycode = key, Pressed = true };
            viewport.PushInput(ev, true);
        }
        void Drag(float fraction)
        {
            Vector2 from = divider.GetGlobalRect().GetCenter();
            Vector2 to = new(viewport.GetVisibleRect().Size.X * fraction, from.Y);
            using var press = new InputEventMouseButton { Position = from, ButtonIndex = MouseButton.Left,
                Pressed = true, ButtonMask = MouseButtonMask.Left };
            using var move = new InputEventMouseMotion { Position = to, Relative = to-from, ButtonMask = MouseButtonMask.Left };
            using var release = new InputEventMouseButton { Position = to, ButtonIndex = MouseButton.Left };
            viewport.PushInput(press, true);
            viewport.PushInput(move, true);
            viewport.PushInput(release, true);
            if (Mathf.Abs(divider.GetGlobalRect().GetCenter().X-to.X)>1)
                throw new InvalidOperationException("分割线未跟随拖动");
        }

        KeyPress(Key.Home);
        await DebugMenuCheck.Click(scene,"WaterVisualPage");
        await DebugMenuCheck.Click(scene,"WaterComparison");
        if (!divider.IsVisibleInTree()) throw new InvalidOperationException("Home 菜单未开启分屏");
        Drag((left.X + right.X) / (2f * surface.GetWidth()));
        using var split = await shot("water-comparison");
        float leftMatch = Difference(split,particles,left), rightMatch = Difference(split,surface,right);
        if (leftMatch>0.025f || rightMatch>0.025f || Difference(split,surface,left)<0.05f || Difference(split,particles,right)<0.05f)
            throw new InvalidOperationException($"分屏渲染不匹配，left={leftMatch:F3}, right={rightMatch:F3}");
        Drag(0.65f);
        using var moved = await shot("water-comparison-moved");
        if (Difference(moved,particles,right)>0.025f) throw new InvalidOperationException("着色区域未跟随分割线");
        KeyPress(Key.Escape);
        using var restored = await shot(null);
        if (divider.IsVisibleInTree() || Difference(restored,surface,right)>0.025f)
            throw new InvalidOperationException("退出分屏后未恢复水面视图");
        GD.Print($"WATER_COMPARISON_OK left={leftMatch:F3} right={rightMatch:F3}");
    }

    private static async Task StudyPineEntry(DamBreak scene, Func<string, Task<Image>> capture)
    {
        scene.ResetWater(WaterStart.Basin);
        scene.SelectMaterial(BlockMaterial.Pine);
        scene.ThrowCube();
        var water = scene.GetViewport().GetCamera3D().Compositor.CompositorEffects.OfType<WaterSurface>().Single();
        var full = water.Settings;
        var plain = full.With(WaterSettings.SurfaceStrokes, 0f).With(WaterSettings.Glint, 0f);
        void SetAppearance(WaterSettings settings) =>
            RenderingServer.CallOnRenderThread(Callable.From(() => { water.Settings = settings; }));
        try
        {
            if (OS.GetCmdlineUserArgs().Contains("--crest-compare"))
            {
                var camera = scene.GetViewport().GetCamera3D();
                var target = new Vector3(ParticleSolver.Tank.X * 0.58f, 1.45f, ParticleSolver.Tank.Z * 0.5f);
                camera.Size = 2.65f;
                camera.LookAtFromPosition(target + new Vector3(0.8f, 2.1f, 9f), target);
                foreach (var layer in scene.GetChildren().OfType<CanvasLayer>()) layer.Hide();
                var off = full.With(WaterSettings.CrestDetail, 0f);
                for (int step = 0; step <= 160; step += 2)
                {
                    if (step != 0) scene.Advance(2);
                    if (step > 0 && step < 84) continue;
                    var particles = await scene.ReadParticles();
                    var body = await scene.ReadCube();
                    SetAppearance(off);
                    using var before = await capture($"crest-{step:D3}-off");
                    SetAppearance(full);
                    using var after = await capture($"crest-{step:D3}-on");
                    if (!particles.SequenceEqual(await scene.ReadParticles()) || !body.SequenceEqual(await scene.ReadCube()))
                        throw new InvalidOperationException($"浪尖细节开关改变了第 {step} 步的物理状态");
                }
                GD.Print($"CREST_COMPARE_OK count={scene.Grid.Count}");
                return;
            }
            if (OS.GetCmdlineUserArgs().Contains("--entry-slowmo"))
            {
                await PineEntryMovie.Capture(scene, capture);
                return;
            }
            foreach (int step in new[] { 60, 72, 78, 84, 90, 96, 108, 120, 144, 180 })
            {
                scene.Advance(step - scene.StepCount);
                var particles = await scene.ReadParticles();
                var cube = await scene.ReadCube();
                var dynamics = await scene.ReadDynamics();
                string prefix = $"pine-{step:000}";
                scene.ToggleSurface();
                using var beads = await capture(prefix + "-particles");
                scene.ToggleSurface();
                SetAppearance(plain);
                using var body = await capture(prefix + "-body");
                SetAppearance(full);
                using var styled = await capture(prefix + "-styled");
                if (!particles.SequenceEqual(await scene.ReadParticles()) || !cube.SequenceEqual(await scene.ReadCube()))
                    throw new InvalidOperationException($"采样时入水状态发生变化，步数 {step}");
                GD.Print($"PINE_ENTRY step={step} center_y={cube[7]:F3} vy={cube[13]:F3} submerged={dynamics[4]:F3}");
            }
        }
        finally
        {
            SetAppearance(full);
            if (!scene.SurfaceVisible) scene.ToggleSurface();
            scene.ResetWater(WaterStart.Fall, false);
        }
    }

    private static async Task CheckDrops(DamBreak scene,Func<string?,Task<Image>> shot)
    {
        using var still=new InputEventKey{Keycode=Key.T,Pressed=true};
        scene._UnhandledInput(still);
        var prime=await scene.ReadParticles();
        var camera=scene.GetViewport().GetCamera3D();
        var effect=camera.Compositor.CompositorEffects.OfType<WaterSurface>().Single();
        // Three pairs above the pool: within attraction range, beyond range, and pulling apart.
        float[] centers={1.30f,3.15f,5.05f};
        float spacing=scene.Grid.Spacing;
        float[] distances={1.66f*spacing,4.25f*spacing,1.06f*spacing};
        for(int pair=0;pair<3;pair++)
        for(int side=0;side<2;side++) {
            int i=(pair*2+side)*8;
            int sign=side*2-1;
            prime[i]=centers[pair]+sign*0.5f*distances[pair];
            prime[i+1]=2.95f; prime[i+2]=0.8f;
            prime[i+4]=pair==2 ? sign*0.68f : 0;
        }
        scene.RestoreWaterForCheck(prime,0);
        effect.Enabled=false;
        using var dry=await shot(null);
        effect.Enabled=true;
        async Task<(float[] Gap,float[] Center,float[] End)> Measure(string name)
        {
            var state=await scene.ReadParticles();
            using var water=await shot(name);
            float[] gap=new float[3],middle=new float[3],ends=new float[3];
            float Pixel(Vector3 pos)
            {
                var uv=camera.UnprojectPosition(pos)/scene.GetViewport().GetVisibleRect().Size;
                // The initial air gap projects to just a few pixels at the finer resolution.
                Vector2I at=(Vector2I)(uv*water.GetSize()).Floor();
                return Difference(water,dry,at,0);
            }
            for(int pair=0;pair<3;pair++) {
                int i=pair*16;
                var a=new Vector3(state[i],state[i+1],state[i+2]);
                var b=new Vector3(state[i+8],state[i+9],state[i+10]);
                gap[pair]=a.DistanceTo(b);
                middle[pair]=Pixel((a+b)*0.5f);
                ends[pair]=Math.Min(Pixel(a),Pixel(b));
            }
            return (gap,middle,ends);
        }
        var before=await Measure("drops-000");
        scene.Advance(20);
        var after=await Measure("drops-020");
        GD.Print($"DROP_SAMPLE gaps={after.Gap[0]:F3},{after.Gap[1]:F3},{after.Gap[2]:F3} " +
            $"before_middle={before.Center[0]:F3},{before.Center[1]:F3},{before.Center[2]:F3} " +
            $"after_middle={after.Center[0]:F3},{after.Center[1]:F3},{after.Center[2]:F3} ends={string.Join(",",after.End.Select(f=>f.ToString("F3")))}");
        if(after.Gap[0]>=distances[0]-0.15f*spacing || Math.Abs(after.Gap[1]-distances[1])>0.003f || after.Gap[2]<2.75f*spacing)
            throw new InvalidOperationException("水粒子的吸引范围或拉开后的运动不正确");
        if(before.Center[0]>0.02f || before.Center[2]<0.025f || after.Center[0]<0.025f ||
           after.Center[1]>0.01f || after.Center[2]>0.01f || after.End.Min()<0.018f)
            throw new InvalidOperationException("水桥、独立飞滴或断开后的空气间隙未正确显示");
        // A drop spans only a few native pixels. The display filter repeats a single
        // sample across 2.5-pixel blocks, which quantizes the measured diameter.
        var appearance = DamBreak.SessionSettings;
        try {
            scene.ApplySettings(appearance.With(WaterSettings.Pixelation, 0));
            effect.Enabled = false;
            using var nativeDry = await shot(null);
            effect.Enabled = true;
            await CheckSpray(scene,shot,nativeDry);
        } finally {
            effect.Enabled = true;
            scene.ApplySettings(appearance);
        }
        scene.ResetWater(WaterStart.Fall, false);
        GD.Print("DROPS_OK attraction/beyond_range/neck_formation/neck_rupture/isolated_drops");
    }

    // Track the two separated drops from CheckDrops as they fall across the density lattice.
    private static async Task CheckSpray(DamBreak scene,Func<string?,Task<Image>> shot,Image dry)
    {
        var settings=DamBreak.SessionSettings;
        var camera=scene.GetViewport().GetCamera3D();
        var viewportSize=scene.GetViewport().GetVisibleRect().Size;
        int Diameter(Image image,float[] state,int particle)
        {
            int i=particle*8;
            var p=new Vector3(state[i],state[i+1],state[i+2]);
            Vector2 project(Vector3 point) => camera.UnprojectPosition(point)/viewportSize*image.GetSize();
            var center=(Vector2I)project(p).Floor();
            int reach=Mathf.CeilToInt(project(p).DistanceTo(project(p+camera.GlobalBasis.X*scene.Grid.Spacing)));
            int left=reach+1,right=-reach-1;
            for(int y=-reach;y<=reach;y++)
            for(int x=-reach;x<=reach;x++) {
                if(Difference(image,dry,center+new Vector2I(x,y),0)<0.012f) continue;
                left=Math.Min(left,x); right=Math.Max(right,x);
            }
            return Math.Max(0,right-left+1);
        }
        scene.ApplySettings(settings.With(WaterSettings.SprayScale,1));
        var state=await scene.ReadParticles();
        using var original=await shot(null);
        int[] baseline={Diameter(original,state,2),Diameter(original,state,3)};
        scene.ApplySettings(settings);
        int[] previous=new int[2];
        int min=int.MaxValue,max=0,jump=0;
        for(int frame=0;frame<16;frame++) {
            if(frame>0) { scene.Advance(1); state=await scene.ReadParticles(); }
            using var image=await shot(null);
            for(int drop=0;drop<2;drop++) {
                int width=Diameter(image,state,drop+2);
                if(frame==0 && (width>=baseline[drop] || width<0.4f*baseline[drop]))
                    throw new InvalidOperationException($"孤立飞滴的尺寸异常，原宽 {baseline[drop]} px，当前 {width} px");
                if(frame>0) jump=Math.Max(jump,Math.Abs(width-previous[drop]));
                previous[drop]=width;
                min=Math.Min(min,width); max=Math.Max(max,width);
            }
        }
        if(min<2 || jump>Math.Max(2,Mathf.CeilToInt(baseline.Max()*0.22f)))
            throw new InvalidOperationException($"飞滴运动时轮廓消失或突变，宽 {min}–{max} px，最大跳变 {jump} px");
        GD.Print($"SPRAY_OK frames=16 baseline_px={string.Join(",",baseline)} spray_px={min}..{max} max_change_px={jump}");
    }

    private static async Task CheckParticleColors(DamBreak scene, float[] initial,
        Func<string?,Task<Image>> shot, Func<Image,Vector3,Vector2I> at)
    {
        var picker = (OptionButton)scene.FindChild("ParticleColorPicker", true, false);
        var probe = (float[])initial.Clone();
        var lone = new Vector3(2.6f, 2.2f, 5.65f);
        var cluster = new Vector3(4.4f, 2.2f, 5.65f);
        // One fast falling bead and a dense group with zero velocity, suspended in empty space.
        for (int i = 0; i < 16; i++) {
            Vector3 p = i == 0 ? lone : cluster + Vector3.Right * (i * 0.001f);
            probe[8*i] = p.X; probe[8*i+1] = p.Y; probe[8*i+2] = p.Z;
            probe[8*i+5] = i == 0 ? -6 : 0;
        }
        scene.RestoreWaterForCheck(probe, 0);
        async Task<(Color Lone, Color Cluster)> Sample(int mode)
        {
            picker.Select(mode);
            picker.EmitSignal(OptionButton.SignalName.ItemSelected, mode);
            using var image = await shot(null);
            return (image.GetPixelv(at(image,lone)), image.GetPixelv(at(image,cluster)));
        }
        var speed = await Sample(0);
        var vertical = await Sample(1);
        var density = await Sample(2);
        if (speed.Lone.R < speed.Lone.B+0.25f || speed.Cluster.B < speed.Cluster.R+0.2f ||
            vertical.Lone.B < vertical.Lone.R+0.25f || vertical.Cluster.R < 0.7f ||
            density.Lone.B < density.Lone.R+0.25f || density.Cluster.R < density.Cluster.B+0.25f ||
            scene.StepCount != 0 || !probe.SequenceEqual(await scene.ReadParticles()))
            throw new InvalidOperationException($"粒子着色或暂停状态异常，speed={speed}, vertical={vertical}, density={density}");
        picker.Select(0);
        picker.EmitSignal(OptionButton.SignalName.ItemSelected, 0);
        scene.ResetWater(WaterStart.Fall, false);
        GD.Print("PARTICLE_COLOR_OK speed/vertical_velocity/relative_density/paused");
    }

    private static float Difference(Image a,Image b,Vector2I pixel,int radius=4)
    {
        float sum=0;
        for(int dy=-radius;dy<=radius;dy++)
        for(int dx=-radius;dx<=radius;dx++) {
            var d=a.GetPixel(pixel.X+dx,pixel.Y+dy)-b.GetPixel(pixel.X+dx,pixel.Y+dy);
            sum+=Mathf.Abs(d.R)+Mathf.Abs(d.G)+Mathf.Abs(d.B);
        }
        int width=2*radius+1;
        return sum/(width*width*3);
    }
}
