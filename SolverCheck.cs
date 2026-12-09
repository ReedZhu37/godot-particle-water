using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

internal static class SolverCheck
{
    public static async Task CheckWallFriction(DamBreak scene)
    {
        var settings = DamBreak.SessionSettings;
        var failures = new List<string>();
        async Task CheckCase(string name, Func<Task> check)
        {
            try { await check(); }
            catch (InvalidOperationException e) {
                string message = $"{name}: {e.Message}";
                failures.Add(message);
                GD.Print($"WALL_CASE_FAILED {message}");
            }
        }

        foreach (var method in new[] { WaterSolver.Pbf, WaterSolver.Dfsph, WaterSolver.Wcsph })
        {
            var solverSettings = settings.With(WaterSettings.Solver, (int)method);
            await CheckCase($"{method} 擦墙与脱离", () => CheckGlancingSpray(scene, solverSettings));
            await CheckCase($"{method} 小滴停留与滑落", () => CheckWallDrops(scene, solverSettings));
        }
        await CheckCase("整缸落水撞墙", () => CheckWallSplash(scene, settings.With(WaterSettings.Solver, (int)WaterSolver.Pbf)));
        scene.ApplySettings(settings);
        scene.ResetWater(WaterStart.Fall, false);
        Require(failures.Count == 0, string.Join("\n", failures));
        GD.Print("WALL_FRICTION_OK");
    }

    private static async Task CheckWallDrops(DamBreak scene, WaterSettings settings)
    {
        async Task<(float[] Seed, float[] Early, float[] Late, float FeedGap)> Run(float friction)
        {
            scene.ApplySettings(settings.With(WaterSettings.GlassFriction, friction));
            scene.ResetWater(WaterStart.WallDrops);
            var seed = await scene.ReadParticles();
            Require(seed.Length == scene.ParticleCount*8 && !scene.Running, "挂壁场景初始状态有误");
            scene.Advance(18);
            var early = await scene.ReadParticles();
            float feedGap = float.PositiveInfinity;
            float[] sample = early;
            for (int step = 18; step < 96; step += 3)
            {
                scene.Advance(3);
                sample = await scene.ReadParticles();
                Vector3 fed = Position(sample,8);
                for (int i = 24; i < sample.Length; i += 8)
                    feedGap = Math.Min(feedGap, fed.DistanceTo(Position(sample,i)));
            }
            CheckBounds(scene, sample, seed.Length/8);
            return (seed, early, sample, feedGap);
        }

        var control = await Run(0);
        var trial = await Run(WaterSettings.GlassFrictionTrial);
        float beadFall = trial.Seed[1] - trial.Late[1];
        float fedFall = trial.Seed[9] - trial.Late[9];
        float baselineFall = control.Seed[1] - control.Late[1];
        GD.Print($"WALL_FRICTION {settings.Method} baseline_fall={baselineFall:F3} pinned_fall={beadFall:F3} " +
            $"fed_fall={fedFall:F3} closest_feed={trial.FeedGap:F3}");
        Require(control.Seed.SequenceEqual(trial.Seed), "摩擦对照的粒子初态不一致");
        Require(baselineFall > 0.5f && MathF.Abs(beadFall) < 0.02f &&
            MathF.Abs(trial.Seed[9] - trial.Early[9]) < 0.02f, "摩擦未能让贴墙的孤立小滴在入水前停留");
        Require(trial.FeedGap < 2*scene.Grid.Spacing && fedFall > 2*scene.Grid.Spacing,
            "上方水团未与墙上的小滴接触并带动它向下滑落");
        Require(MathF.Abs(control.Early[17] - trial.Early[17]) < 0.001f, "玻璃摩擦影响了远离墙面的飞滴");
    }

    private static async Task CheckGlancingSpray(DamBreak scene, WaterSettings settings)
    {
        float radius = scene.Grid.Radius, spacing = scene.Grid.Spacing;
        Vector3[] inward = { Vector3.Right, Vector3.Left, Vector3.Back, Vector3.Forward };
        Vector3[] contact = { new(radius, 4.2f, 2.1f), new(ParticleSolver.Tank.X-radius, 4.2f, 2.1f),
            new(2.1f, 4.2f, radius), new(2.1f, 4.2f, ParticleSolver.Tank.Z-radius) };
        var seed = new float[inward.Length*16];
        void Put(int offset, Vector3 p, Vector3 v)
        {
            seed[offset]=p.X; seed[offset+1]=p.Y; seed[offset+2]=p.Z; seed[offset+3]=1;
            seed[offset+4]=v.X; seed[offset+5]=v.Y; seed[offset+6]=v.Z;
        }
        for (int pane=0; pane<inward.Length; pane++)
        {
            var normal = inward[pane];
            Put(16*pane, contact[pane]+0.2f*spacing*normal, -0.55f*normal+2.4f*Vector3.Down);
            Put(16*pane+8, contact[pane]+1.55f*Vector3.Down, 1.65f*normal+0.7f*Vector3.Down);
        }

        async Task<(float[] Impact, float[] End)> Run(float friction)
        {
            scene.ApplySettings(settings.With(WaterSettings.GlassFriction, friction));
            scene.ResetWater(WaterStart.Fall, false);
            scene.RestoreWaterForCheck(seed, 0);
            scene.Advance(6);
            var impact = await scene.ReadParticles();
            CheckBounds(scene, impact, seed.Length/8);
            for (int pane=0; pane<inward.Length; pane++)
                Require(PaneGap(Position(impact, pane*16)) < radius+0.03f*spacing,
                    $"{settings.Method}: 擦墙飞滴未接触第 {pane+1} 面玻璃，系数 {friction}");
            scene.Advance(12);
            var end = await scene.ReadParticles();
            CheckBounds(scene, end, seed.Length/8);
            return (impact, end);
        }

        var control = await Run(0);
        var trial = await Run(WaterSettings.GlassFrictionTrial);
        float minSlide = float.PositiveInfinity, minRelease = float.PositiveInfinity;
        for (int pane=0; pane<inward.Length; pane++)
        {
            int i = pane*16;
            float slide = trial.Impact[i+1]-trial.End[i+1];
            float release = (Position(trial.End,i+8)-Position(seed,i+8)).Dot(inward[pane]);
            minSlide = Math.Min(minSlide,slide);
            minRelease = Math.Min(minRelease,release);
            float lag = trial.End[i+1]-control.End[i+1];
            Require(slide > spacing && trial.End[i+5] < 0 && lag > 0.02f,
                $"第 {pane+1} 面玻璃的擦墙飞滴未减速并继续滑行，撞后下滑 {slide:F3}，比对照少滑 {lag:F3}");
            Require(release > 0.12f && Position(trial.End,i+8).DistanceTo(Position(control.End,i+8)) < 0.001f,
                $"离开第 {pane+1} 面玻璃的粒子仍受摩擦，脱离距离 {release:F3}");
        }
        GD.Print($"WALL_GLANCE_OK method={settings.Method} panes={inward.Length} min_slide={minSlide:F3} min_release={minRelease:F3}");
    }

    private static async Task CheckWallSplash(DamBreak scene, WaterSettings settings)
    {
        string? folder = OS.GetCmdlineUserArgs().FirstOrDefault(s => s.StartsWith("--surface-frames="))?.Split('=', 2)[1];
        if (folder != null) Directory.CreateDirectory(folder);
        const float abovePool = 1.5f;
        float spacing = scene.Grid.Spacing, contactGap = scene.Grid.Radius+0.02f*spacing;

        async Task<(float[] Seed, int Peak, int Pinned, int Patches, float Returned)> Run(float friction, string label)
        {
            scene.ApplySettings(settings.With(WaterSettings.GlassFriction, friction));
            scene.ResetWater(WaterStart.Fall, false);
            var seed = await scene.ReadParticles();
            int peak = 0;
            float[] beforeSettled = Array.Empty<float>();
            float[] midway = Array.Empty<float>();
            float[] atSettled = Array.Empty<float>();
            foreach (int step in new[] { 30,60,90,120,150,180,210,240,270,300,450,720,765,810 })
            {
                scene.Advance(step-scene.StepCount);
                var sample = await scene.ReadParticles();
                CheckBounds(scene, sample);
                if (step <= 300)
                {
                    int highWall = 0;
                    for (int i=0; i<sample.Length; i+=8)
                        if (sample[i+1]>2f && PaneGap(Position(sample,i))<1.5f*spacing) highWall++;
                    peak = Math.Max(peak,highWall);
                }
                if (step == 720) beforeSettled = sample;
                if (step == 765) midway = sample;
                if (step == 810) atSettled = sample;
                if (folder != null && step is 150 or 240 or 450 or 810)
                {
                    await scene.ToSignal(scene.GetTree(), SceneTree.SignalName.ProcessFrame);
                    RenderingServer.ForceDraw(false);
                    using var image = scene.GetViewport().GetTexture().GetImage();
                    string path = Path.Combine(folder,$"wall-splash-{label}-{step:000}.png");
                    Require(image.SavePng(path)==Error.Ok,$"无法保存撞墙画面 {path}");
                }
            }

            // Count elevated particles that stay at the same wall position for a full second.
            int pinned = 0, returned = 0;
            var patches = new HashSet<(int Pane, int Across, int Height)>();
            for (int i=0; i<atSettled.Length; i+=8)
            {
                Vector3 p = Position(atSettled,i);
                if (p.Y<=abovePool) returned++;
                if (p.Y<=abovePool || PaneGap(p)>contactGap || Position(atSettled,i+4).Length()>0.05f ||
                    p.DistanceTo(Position(beforeSettled,i))>0.25f*spacing || p.DistanceTo(Position(midway,i))>0.25f*spacing)
                    continue;
                pinned++;
                float xGap = Math.Min(p.X,ParticleSolver.Tank.X-p.X);
                bool xPane = xGap < Math.Min(p.Z,ParticleSolver.Tank.Z-p.Z);
                int pane = xPane ? (p.X<ParticleSolver.Tank.X/2 ? 0 : 1) : (p.Z<ParticleSolver.Tank.Z/2 ? 2 : 3);
                float patchSize = 3*spacing;
                patches.Add((pane, (int)((xPane ? p.Z : p.X)/patchSize), (int)(p.Y/patchSize)));
            }
            return (seed, peak, pinned, patches.Count, (float)returned/(atSettled.Length/8));
        }

        var control = await Run(0,"off");
        var trial = await Run(WaterSettings.GlassFrictionTrial,"on");
        GD.Print($"WALL_SPLASH off peak={control.Peak} pinned={control.Pinned} patches={control.Patches} returned={control.Returned:P2}; " +
            $"on peak={trial.Peak} pinned={trial.Pinned} patches={trial.Patches} returned={trial.Returned:P2}");
        Require(control.Seed.SequenceEqual(trial.Seed), "开场落水的摩擦对照初态不一致");
        Require(control.Peak >= 30 && trial.Peak >= 30, "撞墙试验的高处近壁飞溅采样不足");
        int patchLimit = control.Patches+12;
        Require(trial.Returned >= 0.98f && trial.Patches <= patchLimit,
            $"回落 {trial.Returned:P2}（至少 98%），{trial.Pinned} 个悬停粒子占 {trial.Patches} 处侧壁格子（最多 {patchLimit} 处）");
        GD.Print("WALL_SPLASH_OK");
    }

    private static Vector3 Position(float[] state, int offset) => new(state[offset],state[offset+1],state[offset+2]);

    private static float PaneGap(Vector3 p) => Math.Min(Math.Min(p.X,ParticleSolver.Tank.X-p.X),
        Math.Min(p.Z,ParticleSolver.Tank.Z-p.Z));

    internal static async Task CheckSolvers(DamBreak scene)
    {
        var console = scene.GetNode("/root/LimboConsole");
        scene.SetWaterDisplay(false);
        scene.ResetWater(WaterStart.Fall, false);
        var initial = await scene.ReadParticles();
        var menu=scene.FindChild("WaterSolverPicker", true, false) as OptionButton;
        Require(menu != null && menu.IsItemDisabled(menu.GetItemIndex((int)WaterSolver.Apic)), "APIC 菜单项应处于暂缓状态");
        scene.SingleStep();
        var stepBeforeBlock=await scene.ReadParticles();
        foreach (var command in new[] { "water debug solver apic", "water debug set solver 3", "water set solver 3" })
        {
            console.Call("execute_command",command,true);
            Require(scene.StepCount == 1 && DamBreak.SessionSettings.Method == WaterSolver.Pbf &&
                stepBeforeBlock.SequenceEqual(await scene.ReadParticles()), $"暂缓的 APIC 仍能通过 {command} 切换");
        }
        scene.ResetCurrent();
        GD.Print("APIC_BLOCKED_OK menu/named_command/numeric_command");
        var impactStates = new System.Collections.Generic.List<float[]>();
        foreach (var method in Enum.GetValues<WaterSolver>().Where(WaterSettings.IsSolverEnabled))
        {
            console.Call("execute_command",$"water debug solver {method.ToString().ToLowerInvariant()}",true);
            Require(DamBreak.SessionSettings.Method == method, $"{method}: 控制台未切换求解器");
            Require(!scene.Running && scene.StepCount == 0, $"{method}: 切换后未复位");
            Require(initial.SequenceEqual(await scene.ReadParticles()), $"{method}: 落水初态不一致");
            scene.SingleStep();
            var step = await scene.ReadParticles();
            Require(scene.StepCount == 1 && step.Where((_,i) => i%8==5).Average() < -0.04f,
                $"{method}: 单步未产生预期下落");
            while (scene.StepCount < 125)
            {
                scene.Advance(Math.Min(4,125-scene.StepCount));
                await scene.ToSignal(scene.GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            var impact = await scene.ReadParticles();
            CheckBounds(scene,impact);
            Require(impact.Where((_,i) => i%8==1).Min() < 2*scene.Grid.Spacing, $"{method}: 水未到达槽底");
            Require(!impactStates.Any(state => state.SequenceEqual(impact)), $"{method}: 重复使用了另一个求解结果");
            impactStates.Add(impact);
            float peakSpeed = 0;
            for (int i=0; i<impact.Length; i+=8)
                peakSpeed=Math.Max(peakSpeed,new Vector3(impact[i+4],impact[i+5],impact[i+6]).Length());
            Require(peakSpeed < 35f, $"{method}: 撞底后速度异常 {peakSpeed:F2}");
            scene.ResetWater(WaterStart.Basin, false);
            for (int i=0; i<12; i++)
            {
                scene.Advance(4);
                await scene.ToSignal(scene.GetTree(), SceneTree.SignalName.ProcessFrame);
            }
            var basin = await scene.ReadParticles();
            CheckBounds(scene,basin);
            float basinTop = basin.Where((_,i) => i%8==1).Max();
            Require(basinTop < 2.1f, $"{method}: 静水异常飞溅，最高粒子 {basinTop:F2}");
            GD.Print($"SOLVER_OK method={method} particles={scene.Grid.Count} fall_steps=125 peak_speed={peakSpeed:F2} basin_steps=48 basin_top={basinTop:F2}");
            scene.ResetWater(WaterStart.Fall, false);
        }
        scene.SelectSolver(WaterSolver.Pbf);
        Require(initial.SequenceEqual(await scene.ReadParticles()), "切回 PBF 未恢复初态");
    }

    // Opt-in numerical check; the interactive path never reads back the particle buffer.
    public static async Task Run(DamBreak scene)
    {
        string? capture = OS.GetCmdlineUserArgs().FirstOrDefault(s => s.StartsWith("--snapshots="));
        string? folder = capture?.Substring("--snapshots=".Length);
        async Task Frame() => await scene.ToSignal(scene.GetTree(), SceneTree.SignalName.ProcessFrame);
        async Task Capture(string name)
        {
            if (folder == null) return;
            await Frame();
            RenderingServer.ForceDraw(false);
            using var image = scene.GetViewport().GetTexture().GetImage();
            Require(image.SavePng(Path.Combine(folder, name+".png")) == Error.Ok, "保存验证画面失败");
        }
        var initial = await scene.ReadParticles();
        CheckBounds(scene,initial);
        Require(initial.Where((_,i) => i%8==1).Min()>2f, "开场粒子未从水槽上部开始下落");
        await CheckWaterPlacement(scene);
        await CheckWaterEmitter(scene);
        await CheckStir(scene);
        await CheckConsoleFlow(scene);
        await CheckProfiles(scene);
        await CheckGlass(scene);
        await Capture("fall-000");
        scene.SingleStep();
        var afterOne = await scene.ReadParticles();
        int falling = 0;
        for (int i=5; i<afterOne.Length; i+=8) if (afterOne[i] < 0) falling++;
        Require(scene.StepCount == 1 && !scene.Running && falling > scene.Grid.Count/3,
            $"单步未产生预期下落，step={scene.StepCount}, falling={falling}");
        scene.VerificationControlsClock = false;
        scene.Toggle();
        for (int n=0; n<90 && scene.StepCount<=1; n++) await Frame();
        Require(scene.StepCount > 1, "实时调度失败");
        scene.Toggle();
        var paused = await scene.ReadParticles();
        await Frame();
        Require(!scene.Running && paused.SequenceEqual(await scene.ReadParticles()), "暂停后粒子发生变化");
        scene.VerificationControlsClock = true;
        scene.ResetCurrent();
        Require(scene.StepCount == 0 && !scene.Running && initial.SequenceEqual(await scene.ReadParticles()), "初态复位失败");
        scene.Toggle();
        bool reachedFloor = false, spreadAfterImpact = false;
        float initialMinZ = initial.Where((_,i) => i%8==2).Min();
        float initialMaxZ = initial.Where((_,i) => i%8==2).Max();
        double peakRms = 0, lastRms = 0;
        foreach (int target in new[] { 30, 60, 90, 120, 150, 180, 240, 300, 600, 900 })
        {
            while (scene.StepCount < target)
            {
                scene.Advance(Math.Min(4,target - scene.StepCount));
                await Frame();
            }
            var values = await scene.ReadParticles();
            CheckBounds(scene,values);
            float lowest = float.PositiveInfinity, highest = 0;
            int spread = 0;
            double speedSq = 0;
            for (int i=0; i<values.Length; i+=8)
            {
                lowest = Math.Min(lowest,values[i+1]);
                highest = Math.Max(highest,values[i+1]);
                if (values[i+2] < initialMinZ-0.2f || values[i+2] > initialMaxZ+0.2f) spread++;
                speedSq += values[i+4]*values[i+4] + values[i+5]*values[i+5] + values[i+6]*values[i+6];
            }
            lastRms = Math.Sqrt(speedSq/scene.Grid.Count);
            peakRms = Math.Max(peakRms,lastRms);
            GD.Print($"step={target} min_y={lowest:F3} max_y={highest:F3} rms_speed={lastRms:F3} lateral_spread={spread}");
            if (target == 60 || target == 90 || target == 120) await Capture("step-"+target);
            if (target <= 90 && lowest <= scene.Grid.Radius+0.1f) reachedFloor = true;
            if (reachedFloor && target <= 240 && spread > scene.Grid.Count/8) spreadAfterImpact = true;
        }
        Require(reachedFloor && spreadAfterImpact, "落水尚未撞底或撞底后未向两侧铺开");
        Require(lastRms < 0.7 * peakRms, "长时间运行后速度未衰减");
        await CheckMaterials(scene, Frame, folder == null ? null : Capture);
        using var still = new InputEventKey { Keycode=Key.T, Pressed=true };
        scene._UnhandledInput(still);
        var basin = await scene.ReadParticles();
        Require(scene.Running && scene.StepCount==0 && (await scene.ReadCube())[15]==0 &&
            basin.Where((value,i) => i%8==0).Max()>6.2f && basin.Where((value,i) => i%8==1).Max()<1.0f,
            "静水对比初态错误");
        scene.ResetWater(WaterStart.Fall, false);
        Require(initial.SequenceEqual(await scene.ReadParticles()), "运动后的复位失败");
        Require((await scene.ReadCube())[15] == 0, "复位后方块仍在参与求解");
        using var shortcut = new InputEventKey { Keycode=Key.B, Pressed=true };
        scene._UnhandledInput(shortcut);
        Require((await scene.ReadCube())[15] == 0 && !scene.Running, "放置预览提前生成了方块");
        var placementPixel = scene.GetViewport().GetCamera3D().UnprojectPosition(new Vector3(3.2f,2.6f,0.8f));
        Pointer(scene,placementPixel,true);
        Pointer(scene,placementPixel,false);
        Require(!scene.Running && (await scene.ReadCube())[15] > 0,
            "暂停时放置方块改变了播放状态或未添加方块");
        await CheckMultipleBlocks(scene);
        scene.ResetWater(WaterStart.Fall, false);
        GD.Print($"WATER_FALL_OK particles={scene.Grid.Count} steps=900 descent/impact/spread/pause/reset/bounds/damping");
    }

    private static async Task CheckWaterPlacement(DamBreak scene)
    {
        scene.ResetWater(WaterStart.Basin);
        scene.Toggle();
        var pool=await scene.ReadParticles();
        await DebugMenuCheck.Click(scene,"DebugHome");
        await DebugMenuCheck.Click(scene,"WaterInteractionPage");
        await DebugMenuCheck.Click(scene,"AddWater");
        var camera=scene.GetViewport().GetCamera3D();
        var target=camera.UnprojectPosition(new Vector3(3.2f,4.1f,3.2f));
        void Click(Vector2 at) { Pointer(scene,at,true); Pointer(scene,at,false); }
        Click(target);
        var added=await scene.ReadParticles();
        int increase=added.Length-pool.Length;
        Require(increase>8 && pool.SequenceEqual(added.Take(pool.Length)) && !scene.Running,
            "暂停加水时原池水或时钟发生变化");
        Vector3 center=Vector3.Zero;
        for(int i=pool.Length;i<added.Length;i+=8) center+=new Vector3(added[i],added[i+1],added[i+2]);
        center/=increase/8;
        Require(camera.UnprojectPosition(center).DistanceTo(target)<1,"水团未出现在预览位置");
        Click(target);
        Require((await scene.ReadParticles()).Length==added.Length,"同一位置生成了重叠水团");
        Click(camera.UnprojectPosition(new Vector3(1.0f,4.2f,3.2f)));
        Require((await scene.ReadParticles()).Length==added.Length+increase,"连续加水失败");
        scene.Advance(8);
        var falling=await scene.ReadParticles();
        Require(falling.All(float.IsFinite) && falling[pool.Length+1]<added[pool.Length+1],"新增的水团未下落");
        using var cancel=new InputEventKey {Keycode=Key.Escape,Pressed=true};
        scene._UnhandledInput(cancel);
        Click(camera.UnprojectPosition(new Vector3(5.5f,4.2f,3.2f)));
        Require((await scene.ReadParticles()).Length==falling.Length,"退出放置后仍在加水");
        scene.ResetCurrent();
        Require(!scene.Running && pool.SequenceEqual(await scene.ReadParticles()),"复位未恢复静水初态与暂停状态");
        GD.Print($"ADD_WATER_OK added_per_click={increase/8} repeat/overlap/pause/fall/reset");
    }

    public static async Task CheckWaterEmitter(DamBreak scene)
    {
        var viewport = scene.GetViewport();
        var camera = viewport.GetCamera3D();
        // Both rays traverse the tank from front to back, with their midpoints at z = 3.2.
        var nozzle = new Vector3(2.2f, 4.1f, 3.2f);
        var secondNozzle = new Vector3(4.2f, 2.4f, 3.2f);
        var target = camera.UnprojectPosition(nozzle);
        var secondTarget = camera.UnprojectPosition(secondNozzle);
        var outside = new Vector2(2, 2);
        void Click(Vector2 at) { Pointer(scene, at, true); Pointer(scene, at, false); }
        void Drag(Vector2 from, Vector2 to)
        {
            using var motion = new InputEventMouseMotion { Position = to, Relative = to - from, ButtonMask = MouseButtonMask.Left };
            viewport.PushInput(motion, true);
        }
        void KeyPress(Key key)
        {
            using var ev = new InputEventKey { Keycode = key, Pressed = true };
            scene._UnhandledInput(ev);
        }
        async Task Frame() => await scene.ToSignal(scene.GetTree(), SceneTree.SignalName.ProcessFrame);

        async Task ToggleFromPanel(bool wasEnabled)
        {
            await DebugMenuCheck.Click(scene, "DebugHome");
            await DebugMenuCheck.Click(scene, "WaterInteractionPage");
            var button = (Button)scene.FindChild("WaterEmitter", true, false);
            Require(button.ToggleMode && button.ButtonPressed == wasEnabled, "持续加水按钮未显示当前工具状态");
            await DebugMenuCheck.Click(scene, "WaterEmitter");
        }
        async Task ToggleFromConsole()
        {
            var console = scene.GetNode("/root/LimboConsole");
            console.Call("open_console");
            await Frame();
            await Frame();
            Require(console.Call("is_open").AsBool(), "输入持续加水命令前控制台未打开");
            console.Call("execute_command", "water interact stream", true);
            var overlay = (Control)console.Get("_control_block").AsGodotObject();
            for (int frame = 0; frame < 90 && overlay.IsVisibleInTree(); frame++) await Frame();
            Require(!overlay.IsVisibleInTree(), "执行持续加水命令后控制台仍拦截水槽输入");
        }

        scene.ResetWater(WaterStart.WallDrops, false);
        var initial = await scene.ReadParticles();
        scene.SetComparison(true);
        await ToggleFromPanel(false);
        await ToggleFromPanel(true);
        Pointer(scene, target, true);
        scene.Advance(8);
        Pointer(scene, target, false);
        Require((await scene.ReadParticles()).Length == initial.Length, "再次点击持续加水按钮后仍能注水");
        await ToggleFromPanel(false);
        Click(target);
        scene.SingleStep();
        Require((await scene.ReadParticles()).Length == initial.Length, "松手后才开始注水");

        Pointer(scene, target, true);
        var paused = await scene.ReadParticles();
        await Frame();
        await Frame();
        Require(!scene.Running && paused.Length == initial.Length && paused.SequenceEqual(await scene.ReadParticles()),
            "暂停期间持续出水");
        scene.SingleStep();
        var first = await scene.ReadParticles();
        Require(first.Length > initial.Length && first[initial.Length + 5] < 0f, "首个注水步未产生向下的水流");
        var firstCenter = Vector3.Zero;
        for (int i = initial.Length; i < first.Length; i += 8) firstCenter += Position(first, i);
        firstCenter /= (first.Length - initial.Length) / 8;
        Require(firstCenter.DistanceTo(nozzle) < 0.12f, $"注水起点偏离鼠标射线在水槽内的中点 {firstCenter}");
        scene.Advance(23);
        var stream = await scene.ReadParticles();
        Require(stream.Length > first.Length && stream[initial.Length + 1] < first[initial.Length + 1],
            "出水口未持续加水或水流未下落");
        CheckBounds(scene, stream, stream.Length / 8);

        Drag(target, secondTarget);
        scene.Advance(8);
        var moved = await scene.ReadParticles();
        Require(moved.Length > stream.Length, "移动出水口后水流中断");
        for (int i = stream.Length; i < moved.Length; i += 8)
            Require(moved[i] > secondNozzle.X - 0.5f && moved[i] < secondNozzle.X + 0.5f &&
                moved[i + 1] < secondNozzle.Y + 0.12f && moved[i + 1] > secondNozzle.Y - 0.65f,
                "拖动后的新水流未跟随鼠标的横向和纵向位移");
        await Frame();
        Require(scene.ParticleCount == moved.Length / 8, "粒子显示数量未同步到出水后的实际数量");
        Drag(secondTarget, outside);
        scene.Advance(8);
        Require((await scene.ReadParticles()).Length == moved.Length, "鼠标移出水槽后继续注水");
        var divider = (Control)scene.FindChild("WaterComparisonDivider", true, false);
        var grip = divider.GetGlobalRect().GetCenter();
        Drag(outside, grip);
        scene.Advance(8);
        Require((await scene.ReadParticles()).Length == moved.Length, "鼠标经过分屏控件时继续注水");
        Drag(grip, secondTarget);
        scene.Advance(8);
        var resumed = await scene.ReadParticles();
        Require(resumed.Length > moved.Length, "按住鼠标回到水槽时未恢复注水");
        Pointer(scene, secondTarget, false);
        scene.Advance(8);
        Require((await scene.ReadParticles()).Length == resumed.Length, "松手后水流没有停止");
        Pointer(scene, target, true);
        scene.Advance(8);
        var restarted = await scene.ReadParticles();
        Require(restarted.Length > resumed.Length, "松手后无法再次按住注水");
        KeyPress(Key.Escape);
        scene.Advance(8);
        Require((await scene.ReadParticles()).Length == restarted.Length, "Esc 退出后继续注水");
        Pointer(scene, target, false);
        scene.SetComparison(false);

        scene.ResetCurrent();
        await ToggleFromConsole();
        Pointer(scene, target, true);
        for (int step = 0; step < 24; step++) scene.SingleStep();
        Require((await scene.ReadParticles()).Length == stream.Length, "相同模拟时间的注水量受步进批次影响");
        scene.VerificationControlsClock = false;
        KeyPress(Key.Space);
        for (int frame = 0; frame < 90 && scene.StepCount < 32; frame++) await Frame();
        KeyPress(Key.Space);
        var stopped = await scene.ReadParticles();
        await Frame();
        await Frame();
        Require(!scene.Running && stopped.Length > stream.Length && stopped.SequenceEqual(await scene.ReadParticles()),
            "播放和暂停没有同步启停水流");
        scene.VerificationControlsClock = true;
        Pointer(scene, target, false);
        await ToggleFromConsole();
        Pointer(scene, target, true);
        scene.Advance(8);
        Pointer(scene, target, false);
        Require((await scene.ReadParticles()).Length == stopped.Length, "再次执行持续加水命令后仍能注水");
        await ToggleFromPanel(false);
        Pointer(scene, target, true);
        scene.Advance(8);
        scene.ResetCurrent();
        Pointer(scene, target, false);
        scene.Advance(4);
        var reset = await scene.ReadParticles();
        await Frame();
        Require(reset.Length == initial.Length && scene.ParticleCount == initial.Length / 8,
            "重置后仍在注水或粒子显示受旧的注水回调影响");

        // Leave a single buffer slot to exercise a partial final layer and another step at capacity.
        int width = scene.Grid.Slices;
        var almostFull = new float[(scene.Grid.Capacity - 1) * 8];
        for (int n = 0; n < almostFull.Length / 8; n++) {
            almostFull[8*n] = (n % width + 0.5f) * scene.Grid.Spacing;
            almostFull[8*n + 1] = (n / (width*width) + 0.5f) * scene.Grid.Spacing;
            almostFull[8*n + 2] = ((n / width) % width + 0.5f) * scene.Grid.Spacing;
            almostFull[8*n + 3] = 1f;
        }
        scene.RestoreWaterForCheck(almostFull, 0);
        await ToggleFromPanel(false);
        Pointer(scene, target, true);
        scene.Advance(2);
        var full = await scene.ReadParticles();
        Pointer(scene, target, false);
        Require(full.Length / 8 == scene.Grid.Capacity, "容量末尾的注水粒子数错误");
        CheckBounds(scene, full, scene.Grid.Capacity);
        scene.ResetWater(WaterStart.Fall, false);
        GD.Print($"WATER_EMITTER_OK added_24_steps={(stream.Length - initial.Length) / 8} capacity={scene.Grid.Capacity} menu/hold/drag/depth/occlusion/release/pause/step/reset");
    }

    private static async Task CheckConsoleFlow(DamBreak scene)
    {
        var console=scene.GetNode("/root/LimboConsole");
        void Run(string command) => console.Call("execute_command",command,true);
        var entry = (TextEdit)console.Get("_entry").AsGodotObject();
        entry.Text = "water physics set vis";
        console.Call("_clear_autocomplete");
        console.Call("_update_autocomplete");
        entry.EmitSignal("autocomplete_requested");
        Require(entry.Text == "water physics set viscosity","物理组的 Tab 补全失败");
        entry.Clear();
        console.Call("_clear_autocomplete");
        Run("water scene basin");
        Run("water debug pause");
        var pair=await scene.ReadParticles();
        for(int i=0;i<2;i++) {
            pair[8*i]=3+i*scene.Grid.Spacing; pair[8*i+1]=2.5f; pair[8*i+2]=0.8f;
            pair[8*i+6]=i==0 ? 1f : -1f;
        }
        Run("water");
        Run("water visual");
        Run("water physics set gravity 0");
        Run("water visual set gravity 9");
        Require(DamBreak.SessionSettings[WaterSettings.Gravity]==0,"视觉组允许修改物理参数");
        Run("water physics set cohesion 0");
        Run("water debug set repulsion 0");
        async Task<float> RelativeSpeed(string viscosity)
        {
            Run("water physics set viscosity "+viscosity);
            scene.RestoreWaterForCheck(pair,0);
            Run("water debug step");
            var result=await scene.ReadParticles();
            return result[6]-result[14];
        }
        float free=await RelativeSpeed("0"), viscous=await RelativeSpeed("0.2");
        Run("water set viscosity -1");
        Require(viscous<free-0.01f && DamBreak.SessionSettings[WaterSettings.Viscosity]==0.2f,
            "控制台黏性参数未传入 GPU 或范围检查失败");
        Run("water preset light");
        Require(DamBreak.SessionSettings[WaterSettings.Viscosity]==0.006f &&
            DamBreak.SessionSettings[WaterSettings.Gravity]==0, "预设改写了无关参数");
        Run("water reset");
        Run("water scene fall");
        Run("water pause");
        Require(!scene.Running && scene.StepCount==0,"旧暂停命令未指向调试组");
        GD.Print($"CONSOLE_FLOW_OK pair_speed_difference free={free:F3} viscous={viscous:F3}");
    }

    private static async Task CheckStir(DamBreak scene)
    {
        var viewport = scene.GetViewport();
        var camera = viewport.GetCamera3D();
        var startTransform = camera.GlobalTransform;
        var startSettings = DamBreak.SessionSettings;
        bool surface = scene.SurfaceVisible;
        void Move(Vector2 from, Vector2 to) {
            using var motion = new InputEventMouseMotion { Position=to, Relative=to-from, ButtonMask=MouseButtonMask.Left };
            viewport.PushInput(motion,true);
        }
        foreach (string id in new[]{"water","honey"}) {
            if (id=="honey") {
                camera.Position += new Vector3(3,0,-3);
                camera.LookAt(ParticleSolver.Tank*0.5f);
                scene.SetWaterDisplay(false);
            }
            scene.ApplySettings(scene.FindProfile(id)!.ApplyTo(startSettings));
            scene.ResetWater(WaterStart.Basin);
            var seed = await scene.ReadParticles();
            scene.Advance(1);
            var control = await scene.ReadParticles();

            scene.ResetCurrent();
            scene.SetComparison(id=="water");
            await DebugMenuCheck.Click(scene,"DebugHome");
            await DebugMenuCheck.Click(scene,"WaterInteractionPage");
            await DebugMenuCheck.Click(scene,"StirWater");
            if (id=="water") {
                var divider = (Control)scene.FindChild("WaterComparisonDivider",true,false);
                var grip = divider.GetGlobalRect().GetCenter();
                Pointer(scene,grip,true);
                Move(grip,grip+new Vector2(50,0));
                scene.Advance(1);
                Pointer(scene,grip+new Vector2(50,0),false);
                Require(divider.GetGlobalRect().GetCenter().X>grip.X+40,"搅水工具拦截了分屏滑块");
                scene.RestoreWaterForCheck(seed,0);
            }
            Vector2 target = camera.UnprojectPosition(new Vector3(2f,0.45f,2.7f));
            Vector2 from = target-new Vector2(40,0);
            Pointer(scene,from,true);
            Move(from,target);
            scene.Advance(1);
            var stirred = await scene.ReadParticles();
            Pointer(scene,target,false);
            scene.Advance(1);
            var released = await scene.ReadParticles();
            scene.RestoreWaterForCheck(stirred,1);
            scene.Advance(1);
            var reference = await scene.ReadParticles();
            var right = camera.GlobalBasis.X;
            float WeightedDelta(float[] first,float[] second,bool near)
            {
                float total=0;
                int count=0;
                float pixelsPerUnit = viewport.GetVisibleRect().Size.Y / camera.Size;
                for (int i=0;i<seed.Length;i+=8) {
                    var world = new Vector3(seed[i],seed[i+1],seed[i+2]);
                    float distance = camera.UnprojectPosition(world).DistanceTo(target)/pixelsPerUnit;
                    if (near ? distance>0.28f : distance<1.25f) continue;
                    var delta = new Vector3(first[i+4]-second[i+4],first[i+5]-second[i+5],first[i+6]-second[i+6]);
                    total += delta.Dot(right);
                    count++;
                }
                Require(count>10,"搅水验证的空间样本不足");
                return total/count;
            }
            float local=WeightedDelta(stirred,control,true), remote=WeightedDelta(stirred,control,false);
            float residual=WeightedDelta(released,reference,true);
            Require(local>0.06f && Mathf.Abs(remote)<0.015f && Mathf.Abs(residual)<0.025f,
                $"搅水的方向、范围或松手状态错误 {id} local={local:F3} remote={remote:F3} release={residual:F3}");
            GD.Print($"STIR_OK profile={id} local={local:F3} remote={remote:F3} release={residual:F3}");
        }
        camera.GlobalTransform = startTransform;
        scene.ApplySettings(startSettings);
        scene.SetWaterDisplay(surface);
        scene.ResetWater(WaterStart.Fall,false);
    }

    private static async Task CheckProfiles(DamBreak scene)
    {
        var console=scene.GetNode("/root/LimboConsole");
        var picker=(OptionButton)scene.FindChild("LiquidPicker",true,false);
        void Run(string command) => console.Call("execute_command",command,true);
        Run("water visual set iso 0.5");
        float previousSpread=float.PositiveInfinity;
        foreach (string id in new[]{"light_water","water","syrup","honey"})
        {
            var before=await scene.ReadParticles();
            int atStep=scene.StepCount;
            Run("water physics profile "+id);
            var profile=scene.FindProfile(id);
            Require(profile!=null && profile.Matches(DamBreak.SessionSettings) &&
                picker.GetItemText(picker.Selected)==profile.Label && DamBreak.SessionSettings[WaterSettings.Iso]==0.5f &&
                scene.StepCount==atStep && before.SequenceEqual(await scene.ReadParticles()),"液体切换错误："+id);
            scene.ResetWater(WaterStart.Fall, false);
            scene.Advance(90);
            var particles=await scene.ReadParticles();
            CheckBounds(scene,particles);
            var depth=particles.Where((_,i)=>i%8==2).Order().ToArray();
            float spread=depth[(int)(depth.Length*0.90)]-depth[(int)(depth.Length*0.10)];
            GD.Print($"PROFILE {id} step=90 depth_p90_p10={spread:F3}");
            Require(spread<previousSpread,"液体撞底后的铺展顺序错误："+id);
            previousSpread=spread;
        }
        Run("water set viscosity 0.13");
        Require(picker.GetItemText(picker.Selected)=="自定义","微调后没有显示自定义液体");
        Run("water preset original");
        Require(DamBreak.SessionSettings[WaterSettings.BlockLinearDrag]==scene.FindProfile("honey")!.BlockDrag,
            "旧预设覆盖了方块阻力");
        Run("water reset");
        scene.ResetWater(WaterStart.Fall, false);
        GD.Print("PROFILES_OK");
    }

    private static async Task CheckGlass(DamBreak scene)
    {
        using var still = new InputEventKey { Keycode=Key.T, Pressed=true };
        scene._UnhandledInput(still);
        var seed = await scene.ReadParticles();
        float gap=scene.Grid.Spacing;
        float[] x={gap, ParticleSolver.Tank.X-gap, ParticleSolver.Tank.X/2};
        for (int i=0; i<x.Length; i++)
        {
            seed[8*i]=x[i]; seed[8*i+1]=2.5f; seed[8*i+2]=0.6f;
            seed[8*i+6]=0.8f;
        }
        scene.RestoreWaterForCheck(seed,0);
        scene.Advance(9);
        var state=await scene.ReadParticles();
        float left=x[0]-state[0], right=state[8]-x[1];
        Require(left>0.005f && right>0.005f && Math.Abs(left-right)<0.001f &&
            Math.Abs(state[16]-x[2])<0.0001f && state[6]>0 && state[14]>0 &&
            Math.Max(state[6],state[14])<0.95f*state[22],
            $"玻璃壁的短程吸引或切向阻尼错误，左右位移 {left:F4}, {right:F4}");
        GD.Print($"GLASS_OK inward={left:F4}/{right:F4} tangential_speed={state[6]:F3} free_speed={state[22]:F3}");
        scene.ResetWater(WaterStart.Basin);
        for (int batch=0; batch<45; batch++)
        {
            scene.Advance(8);
            await scene.ToSignal(scene.GetTree(),SceneTree.SignalName.ProcessFrame);
        }
        var basin=await scene.ReadParticles();
        CheckBounds(scene,basin);
        // Median local surface height along each long pane, excluding the tank corners.
        float spacing=scene.Grid.Spacing;
        foreach (bool front in new[]{true,false})
        {
            int columns=(int)(ParticleSolver.Tank.X/(2*spacing));
            float[][] tops={new float[columns],new float[columns],new float[columns]};
            for (int i=0; i<basin.Length; i+=8)
            {
                float xPos=basin[i], depth=front ? basin[i+2] : ParticleSolver.Tank.Z-basin[i+2];
                if (xPos<0.8f || xPos>ParticleSolver.Tank.X-0.8f) continue;
                int band=depth<spacing ? 0 : depth<2*spacing ? 1 : 2;
                if (band==2 && (depth<ParticleSolver.Tank.Z/2-spacing || depth>ParticleSolver.Tank.Z/2)) continue;
                int column=(int)(xPos/(2*spacing));
                tops[band][column]=Math.Max(tops[band][column],basin[i+1]);
            }
            var heights=tops.Select(row=>row.Where(y=>y>0).Order().ToArray()).ToArray();
            Require(heights.All(row=>row.Length>=columns/2),"静水贴壁采样不足");
            var y=heights.Select(row=>row[row.Length/2]).ToArray();
            Require(y[0]>y[1]+0.08f*spacing && y[1]>y[2]+0.025f*spacing,
                $"玻璃处粒子水线未向缸内回落，wall={y[0]:F4} shoulder={y[1]:F4} center={y[2]:F4}");
            GD.Print($"MENISCUS_OK front={front} wall={y[0]:F4} shoulder={y[1]:F4} center={y[2]:F4}");
        }
        scene.ResetWater(WaterStart.Fall, false);
    }

    private static async Task CheckMaterials(DamBreak scene, Func<Task> frame, Func<string,Task>? capture)
    {
        float[] calm = await scene.ReadParticles();
        int startStep = scene.StepCount;
        float foamWet = 0;
        foreach (BlockMaterial kind in Enum.GetValues<BlockMaterial>())
        {
            scene.ResetWater(WaterStart.Basin);
            scene.RestoreWaterForCheck(calm,startStep);
            using var key = new InputEventKey { Keycode=kind switch {
                BlockMaterial.Foam => Key.Key1, BlockMaterial.Pine => Key.Key2, _ => Key.Key3
            }, Pressed=true };
            scene._UnhandledInput(key);
            Require(scene.NextMaterial == kind, "材质快捷键失败");
            scene.ThrowCube(new Vector2(3.2f,0.8f));
            var spawn = await scene.ReadCube();
            Require(spawn[7] > ParticleSolver.Tank.Y && spawn[15] == ParticleSolver.CubeHalf, "投掷初态错误");
            if (capture!=null) await capture($"{kind}-000");
            int contacts=0, samples=0;
            float splash=0, minY=float.PositiveInfinity, rebound=0, turned=0, wetSum=0, floorSum=0;
            float maxLateFloor=0, exposure=0,lateSpeed=0;
            for (int step=3; step<=540; step+=3)
            {
                scene.Advance(3);
                await frame();
                if (capture!=null && (step<=174 ? step%6==0 : step%18==0 || step==540))
                    await capture($"{kind}-{step:000}");
                if (step%6!=0) continue;
                float[] cube=await scene.ReadCube(), body=await scene.ReadDynamics();
                float[] water=await scene.ReadParticles();
                CheckBounds(scene,water);
                var pose=new Basis(cube[0],cube[1],cube[2],cube[4],cube[5],cube[6],cube[8],cube[9],cube[10]);
                var center=new Vector3(cube[3],cube[7],cube[11]);
                var ext=(pose.X.Abs()+pose.Y.Abs()+pose.Z.Abs())*ParticleSolver.CubeHalf;
                Require(cube.All(float.IsFinite) && body.All(float.IsFinite) &&
                    Mathf.Abs(pose.Determinant()-1)<0.002 && Mathf.Abs(body[3]-kind.Density()) < 0.0001 &&
                    center.Y>=ext.Y-0.001 && center.X>=ext.X-0.001 && center.Z>=ext.Z-0.001 &&
                    center.X<=ParticleSolver.Tank.X-ext.X+0.001 && center.Z<=ParticleSolver.Tank.Z-ext.Z+0.001,
                    $"{kind} 方块姿态或箱壁碰撞无效，step={step}");
                turned=Math.Max(turned,(pose.X-new Vector3(spawn[0],spawn[4],spawn[8])).Length());
                if (body[4]>0.01f) minY=Math.Min(minY,center.Y);
                if (float.IsFinite(minY)) rebound=Math.Max(rebound,center.Y-minY);
                for(int i=0; i<water.Length; i+=8)
                {
                    var p=new Vector3(water[i],water[i+1],water[i+2]);
                    var local=pose.Transposed()*(p-center);
                    var d=(local.Abs()-Vector3.One*ParticleSolver.CubeHalf).Max(Vector3.Zero).Length();
                    Require(d>=scene.Grid.Radius-0.0006f,$"{kind} 旋转碰撞体穿透，step={step} d={d}");
                    if (d<scene.Grid.Radius+0.006f) contacts++;
                    if (step>36 && step<120 && Math.Abs(p.X-center.X)<1.4f) splash=Math.Max(splash,water[i+5]);
                }
                if (step>450) {
                    wetSum+=body[4]; floorSum+=center.Y-ext.Y; exposure+=center.Y+ext.Y-body[5];
                    lateSpeed+=new Vector3(cube[12],cube[13],cube[14]).Length();
                    maxLateFloor=Math.Max(maxLateFloor,center.Y-ext.Y); samples++;
                }
            }
            float wet=wetSum/samples, floor=floorSum/samples;
            GD.Print($"MATERIAL {kind} density={kind.Density():F2} immersion={wet:F3} floor_gap={floor:F3} max_floor={maxLateFloor:F3} top_above_water={exposure/samples:F3} rebound={rebound:F3} speed={lateSpeed/samples:F3} rotation={turned:F3} contacts={contacts} splash={splash:F3}");
            Require(turned>0.35f && contacts>0 && splash>0.6f,$"{kind} 缺少转动或入水碰撞");
            switch(kind) {
                case BlockMaterial.Foam:
                    foamWet=wet;
                    Require(wet>0.02f && wet<0.38f && floor>0.12f && rebound>0.12f, "泡沫未回浮至水面"); break;
                case BlockMaterial.Pine:
                    Require(wet>foamWet+0.18f && wet<0.82f && floor>0.04f && rebound>0.10f, "松木未形成较深的浮态"); break;
                case BlockMaterial.Steel:
                    Require(maxLateFloor<0.025f && wet>0.76f && lateSpeed/samples<0.4f, "钢块未稳定沉底"); break;
            }
        }
        scene.Toggle();
        var frozen=await scene.ReadCube();
        await frame();
        Require(!scene.Running && frozen.SequenceEqual(await scene.ReadCube()),"暂停时方块仍在运动");
        using var openMenu = new InputEventKey { Keycode=Key.Home, Pressed=true };
        scene._UnhandledInput(openMenu);
        await frame();
        await DebugMenuCheck.Click(scene,"WaterInteractionPage");
        await DebugMenuCheck.Click(scene,"MaterialPine");
        await DebugMenuCheck.Click(scene,"DebugHome");
        Require(scene.NextMaterial==BlockMaterial.Pine,"材质按钮选择失败");
        Require(Mathf.IsEqualApprox((await scene.ReadDynamics())[3],BlockMaterial.Steel.Density()),"选择下一材质改变了已有方块");
        await CheckPointer(scene);
        GD.Print("MATERIALS_OK rotate/contacts/foam_float/pine_float/steel_floor/pause/reset=pass");
    }

    private static void Pointer(DamBreak scene, Vector2 pixel, bool down)
    {
        using var ev = new InputEventMouseButton { ButtonIndex=MouseButton.Left, Pressed=down, Position=pixel,
            ButtonMask=down ? MouseButtonMask.Left : 0 };
        scene.GetViewport().PushInput(ev,true);
    }

    private static async Task CheckPointer(DamBreak scene)
    {
        var viewport = scene.GetViewport();
        var camera = viewport.GetCamera3D();
        var pixel = camera.UnprojectPosition(new Vector3(3.8f,2.6f,0.8f));
        var before = await scene.ReadCube();
        void Click(Vector2 p) { Pointer(scene,p,true); Pointer(scene,p,false); }
        void Move(Vector2 from, Vector2 to) {
            using var ev = new InputEventMouseMotion { Position=to, Relative=to-from, ButtonMask=MouseButtonMask.Left };
            viewport.PushInput(ev,true);
        }
        Click(pixel);
        scene.TogglePlacement();
        using var esc = new InputEventKey { Keycode=Key.Escape, Pressed=true };
        scene._UnhandledInput(esc);
        Click(pixel);
        Require(before.SequenceEqual(await scene.ReadCube()), "空点或取消后误放置方块");
        scene.TogglePlacement();
        Click(new Vector2(5,5));
        Require(before.SequenceEqual(await scene.ReadCube()), "无效射线替换了方块");
        Click(pixel);
        var placed = await scene.ReadCube();
        var center = new Vector3(placed[3],placed[7],placed[11]);
        Require(!scene.Running && camera.UnprojectPosition(center).DistanceTo(pixel)<1 &&
            new Vector3(placed[12],placed[13],placed[14])==Vector3.Zero &&
            Mathf.IsEqualApprox((await scene.ReadDynamics())[3],BlockMaterial.Pine.Density()), "方块未在鼠标处静止放置");
        Vector2 miss = pixel + new Vector2(130,0);
        Pointer(scene,miss,true);
        Move(miss,pixel);
        scene.SingleStep();
        Pointer(scene,pixel,false);
        var missed = await scene.ReadCube();
        Require(Mathf.Abs(missed[12])+Mathf.Abs(missed[14])<1e-5f && missed[7]<placed[7],
            "未命中物体时施加了拖拽力");
        var grip = camera.UnprojectPosition(center+new Vector3(0.19f,0.22f,ParticleSolver.CubeHalf));
        var target = grip + new Vector2(90,-25);
        Pointer(scene,grip,true);
        Move(grip,target);
        Require(missed.SequenceEqual(await scene.ReadCube()), "暂停时拖拽改变了方块位姿");
        scene.Advance(4);
        var pulled = await scene.ReadCube();
        var spin = await scene.ReadDynamics();
        Require(pulled[12]>0.15f && new Vector3(spin[0],spin[1],spin[2]).Length()>0.15f,
            $"偏心拖拽未产生平移和转动 vx={pulled[12]:F3}, spin={spin[0]:F3},{spin[1]:F3},{spin[2]:F3}");
        Pointer(scene,target,false);
        scene.SingleStep();
        var released = await scene.ReadCube();
        Require(Mathf.Abs(released[12]-pulled[12])<0.015f && released[3]>pulled[3],
            "释放后仍有拉力或水平惯性丢失");
        GD.Print($"CONTROLLER_OK placement_error_px={camera.UnprojectPosition(center).DistanceTo(pixel):F3} off_center_vx={pulled[12]:F3} release_vx={released[12]:F3}");
    }

    internal static async Task CheckMultipleBlocks(DamBreak scene)
    {
        void Place(BlockMaterial kind, Vector3 center) {
            scene.SelectMaterial(kind);
            scene.PlaceCube(center);
        }
        async Task Steps(int count) {
            while (count>0) {
                int batch=Math.Min(4,count);
                scene.Advance(batch);
                await scene.ToSignal(scene.GetTree(),SceneTree.SignalName.ProcessFrame);
                count-=batch;
            }
        }
        var camera=scene.GetViewport().GetCamera3D();
        var original=camera.GlobalTransform;
        void Pull(Vector3 from, Vector3 to) {
            var start=camera.UnprojectPosition(from);
            var end=camera.UnprojectPosition(to);
            Pointer(scene,start,true);
            using var move=new InputEventMouseMotion { Position=end,Relative=end-start,ButtonMask=MouseButtonMask.Left };
            scene.GetViewport().PushInput(move,true);
        }
        scene.ResetWater(WaterStart.Basin);
        Place(BlockMaterial.Foam,new Vector3(1.1f,1.4f,0.8f));
        Place(BlockMaterial.Pine,new Vector3(3.2f,1.4f,0.8f));
        Place(BlockMaterial.Steel,new Vector3(5.3f,1.4f,0.8f));
        await Steps(270);
        var foam=await scene.ReadCube(0);
        var pine=await scene.ReadCube(1);
        var steel=await scene.ReadCube(2);
        Require(foam[7]>pine[7]+0.10f && pine[7]>steel[7]+0.08f, "同时入水的不同材质沉浮异常");
        var folder=OS.GetCmdlineUserArgs().FirstOrDefault(s=>s.StartsWith("--snapshots="))?.Split('=',2)[1];
        if(folder!=null) {
            RenderingServer.ForceDraw(false);
            using var image=scene.GetViewport().GetTexture().GetImage();
            Require(image.SavePng(Path.Combine(folder,"multi-blocks.png"))==Error.Ok,"无法保存多材质画面");
        }

        // Two older blocks share a camera ray. Append across the allocation boundary, then pick
        // from opposite ends of the tank to verify depth selection independently of insertion order.
        scene.ResetWater(WaterStart.Basin);
        var front=new Vector3(4.9f,2.9f,0.8f);
        var back=new Vector3(1.2f,2.9f,0.8f);
        Place(BlockMaterial.Foam,front);
        Place(BlockMaterial.Steel,back);
        var first=await scene.ReadCube(0);
        scene.PlaceSwimRing(new Vector3(1.5f,1.2f,0.8f));
        var firstRing=await scene.ReadCube(2);
        scene.PlaceDuck(new Vector3(3,1.2f,0.8f));
        Place(BlockMaterial.Pine,new Vector3(4.5f,1.2f,0.8f));
        Require(first.SequenceEqual(await scene.ReadCube(0)) &&
            firstRing.SequenceEqual(await scene.ReadCube(2)) &&
            Mathf.IsEqualApprox((await scene.ReadDynamics(0))[3],BlockMaterial.Foam.Density()) &&
            Mathf.IsEqualApprox((await scene.ReadDynamics(1))[3],BlockMaterial.Steel.Density()) &&
            (await scene.ReadCube(4))[15]>0,"扩容后已有方块的状态或材质丢失");
        try {
            for(int side=0;side<2;side++) {
                var center=side==0 ? front : back;
                camera.GlobalPosition=new Vector3(side==0 ? 14f : -8f,2.9f,0.8f);
                camera.LookAt(center,Vector3.Up);
                Vector3 target=center+Vector3.Up*0.8f;
                var old=await scene.ReadCube(side);
                var other=await scene.ReadCube(1-side);
                Pull(center,target);
                scene.Advance(2);
                Pointer(scene,camera.UnprojectPosition(target),false);
                float dv=(await scene.ReadCube(side))[13]-old[13];
                float otherDv=(await scene.ReadCube(1-side))[13]-other[13];
                float freeFall=-2*ParticleSolver.Dt*DamBreak.SessionSettings[WaterSettings.Gravity];
                Require(dv>freeFall+0.15f && Math.Abs(otherDv-freeFall)<0.015f,
                    $"拖拽未只选中最近方块 side={side}, dv={dv:F3}, other={otherDv:F3}, free={freeFall:F3}");
            }
            scene.ResetWater(WaterStart.Basin);
            var left=new Vector3(2.6f,2.8f,0.8f);
            Place(BlockMaterial.Steel,left);
            Place(BlockMaterial.Foam,left+Vector3.Right*0.92f);
            camera.GlobalPosition=left+Vector3.Back*10;
            camera.LookAt(left,Vector3.Up);
            Pull(left,left+Vector3.Right*1.6f);
            await Steps(12);
            var pushed=await scene.ReadCube(1);
            Require(pushed[12]>0.5f && pushed[3]>left.X+1.0f,"被撞方块未收到水平冲量");
            Pointer(scene,camera.UnprojectPosition(left+Vector3.Right*1.6f),false);
            scene.ResetWater(WaterStart.Basin);
            Place(BlockMaterial.Steel,new Vector3(3.2f,0.43f,0.8f));
            Place(BlockMaterial.Steel,new Vector3(3.2f,1.48f,0.8f));
            await Steps(120);
            var low=await scene.ReadCube(0);
            var high=await scene.ReadCube(1);
            Require(high[7]-low[7]>0.82f && high[7]-low[7]<1.02f, "堆叠方块出现穿透或未落稳");
            GD.Print($"MULTI_BLOCK_OK float_heights={foam[7]:F2}/{pine[7]:F2}/{steel[7]:F2} growth=5 nearest_pick=both_sides impact_vx={pushed[12]:F2} stack_gap={high[7]-low[7]:F3}");

            var duck = new Vector3(3.2f,2.8f,3.2f);
            scene.ResetWater(WaterStart.Basin);
            scene.PlaceDuck(duck);
            camera.GlobalPosition=duck+Vector3.Back*10;
            camera.LookAt(duck,Vector3.Up);
            var air=duck+new Vector3(0.34f,0.13f,0);
            Pull(air,air+Vector3.Right*0.8f);
            scene.Advance(3);
            Pointer(scene,camera.UnprojectPosition(air+Vector3.Right*0.8f),false);
            Require(Mathf.Abs((await scene.ReadCube(0))[12])<0.01f,"点击鸭子旁的空处时误抓住了鸭子");
            var head=duck+new Vector3(0,0.52f,0.08f);
            Pull(head,head+Vector3.Right*0.8f);
            scene.Advance(3);
            Pointer(scene,camera.UnprojectPosition(head+Vector3.Right*0.8f),false);
            Require((await scene.ReadCube(0))[12]>0.10f,"鸭头未能拾取");

            async Task<float> DuckAndCube(float separation) {
                scene.ResetWater(WaterStart.Basin);
                scene.PlaceDuck(duck);
                Place(BlockMaterial.Pine,duck+new Vector3(separation,0.10f,0));
                scene.Advance(1);
                return (await scene.ReadCube(1))[3]-(await scene.ReadCube(0))[3];
            }
            Require(Mathf.Abs(await DuckAndCube(0.78f)-0.78f)<0.001f && await DuckAndCube(0.67f)>0.70f,
                "鸭侧应保留可见间隙，碰到躯干时应分离");

            scene.ResetWater(WaterStart.Basin);
            scene.PlaceDuck(duck);
            var particles=await scene.ReadParticles();
            particles[0]=duck.X-0.36f; particles[1]=duck.Y+0.13f; particles[2]=duck.Z;
            particles[8]=duck.X+0.275f; particles[9]=duck.Y+0.13f; particles[10]=duck.Z;
            scene.RestoreWaterForCheck(particles,0);
            scene.Advance(1);
            var after=await scene.ReadParticles();
            Require(Mathf.Abs(after[0]-particles[0])<0.002f && after[8]>particles[8]+0.02f,
                $"鸭侧粒子接触范围错误 dx={after[0]-particles[0]:F3}/{after[8]-particles[8]:F3}");

            scene.ResetWater(WaterStart.Basin);
            scene.PlaceDuck(new Vector3(0.15f,0.03f,3.2f));
            scene.Advance(1);
            var wall=await scene.ReadCube(0);
            Require(wall[3] is >0.28f and <0.32f && wall[7] is >0.059f and <0.09f,
                $"鸭子没有贴住槽壁和池底 x={wall[3]:F3} y={wall[7]:F3}");

            scene.ResetWater(WaterStart.Basin);
            scene.PlaceDuck(duck);
            await Steps(240);
            var floating=await scene.ReadCube(0);
            var submersion=(await scene.ReadDynamics(0))[4];
            Require(floating[5]>0.85f && floating[7] is >0.65f and <1.30f && submersion is >0.05f and <0.40f,
                $"鸭子未正立漂浮 up={floating[5]:F2} y={floating[7]:F2} wet={submersion:F2}");
            GD.Print($"DUCK_COLLISION_OK pick/cube/particles/tank/float y={floating[7]:F3} wet={submersion:F3}");

            scene.ResetWater(WaterStart.Basin, false);
            var ring = new Vector3(3.2f,2.8f,3.2f);
            camera.GlobalPosition=ring+Vector3.Up*10;
            camera.LookAt(ring,Vector3.Forward);
            var hole=camera.UnprojectPosition(ring);
            using var ringKey=new InputEventKey { Keycode=Key.S, Pressed=true };
            scene._UnhandledInput(ringKey);
            Pointer(scene,hole,true);
            Pointer(scene,hole,false);
            var placedRing=await scene.ReadCube(0);
            ring=new Vector3(placedRing[3],placedRing[7],placedRing[11]);
            Require(ring.Y>1.6f && camera.UnprojectPosition(ring).DistanceTo(hole)<1,
                "游泳圈未通过快捷键和鼠标放置");
            var pullOffset=Vector3.Right*0.8f;
            Pull(ring,ring+pullOffset);
            scene.Advance(3);
            Pointer(scene,camera.UnprojectPosition(ring+pullOffset),false);
            Require(Mathf.Abs((await scene.ReadCube(0))[12])<0.01f,"点击圈孔时误抓住游泳圈");
            var rim=ring+Vector3.Right*0.47f;
            Pull(rim,rim+pullOffset);
            scene.Advance(3);
            Pointer(scene,camera.UnprojectPosition(rim+pullOffset),false);
            Require((await scene.ReadCube(0))[12]>0.10f,"游泳圈圈沿未能拾取和拖动");

            scene.ResetWater(WaterStart.Basin, false);
            camera.GlobalTransform=original;
            scene.PlaceSwimRing(new Vector3(3.2f,1.4f,3.2f));
            await Steps(180);
            var floatingRing=await scene.ReadCube(0);
            var ringSubmersion=(await scene.ReadDynamics(0))[4];
            Require(Mathf.Abs(floatingRing[5])>0.85f && floatingRing[7] is >0.65f and <1.30f &&
                ringSubmersion is >0.05f and <0.40f,
                $"游泳圈未漂浮 up={floatingRing[5]:F2} y={floatingRing[7]:F2} wet={ringSubmersion:F2}");
            if(folder!=null) {
                RenderingServer.ForceDraw(false);
                using var image=scene.GetViewport().GetTexture().GetImage();
                Require(image.SavePng(Path.Combine(folder,"swim-ring.png"))==Error.Ok,"无法保存游泳圈画面");
            }
            var rings=scene.GetNode<MultiMeshInstance3D>("TankFrame/SwimRings");
            scene.ResetCurrent();
            Require(!rings.Visible && rings.Multimesh.VisibleInstanceCount==0 && (await scene.ReadCube())[15]==0,
                "复位后游泳圈仍在场景中");
            GD.Print($"SWIM_RING_OK placement/growth/pick/float/reset y={floatingRing[7]:F3} wet={ringSubmersion:F3}");

            var puffer = scene.GetNode<MultiMeshInstance3D>("TankFrame/Pufferfish");
            var placePuffer = scene.FindChild("PlacePufferfish", true, false) as Button;
            Require(placePuffer != null && puffer.Multimesh.Mesh.GetSurfaceCount() == 6,
                "河豚放置按钮或原模型材质未加载");
            var pufferAim = new Vector3(3.2f, 2.3f, 3.2f);
            var pufferPixel = camera.UnprojectPosition(pufferAim);
            placePuffer!.EmitSignal(Button.SignalName.Pressed);
            Pointer(scene,pufferPixel,true);
            Pointer(scene,pufferPixel,false);
            var placedPuffer = await scene.ReadCube(0);
            var pufferCenter = new Vector3(placedPuffer[3],placedPuffer[7],placedPuffer[11]);
            Require(puffer.Visible && puffer.Multimesh.VisibleInstanceCount == 1 &&
                camera.UnprojectPosition(pufferCenter).DistanceTo(pufferPixel)<1, "河豚未通过菜单和鼠标放置");
            Pull(pufferCenter,pufferCenter+pullOffset);
            scene.Advance(3);
            Pointer(scene,camera.UnprojectPosition(pufferCenter+pullOffset),false);
            Require((await scene.ReadCube(0))[12]>0.10f,"河豚未能拾取和拖动");

            scene.ResetWater(WaterStart.Basin, false);
            scene.PlaceBody(new Vector3(3.2f,1.4f,3.2f), BodyShape.Pufferfish);
            await Steps(240);
            var floatingPuffer=await scene.ReadCube(0);
            var pufferSubmersion=(await scene.ReadDynamics(0))[4];
            Require(floatingPuffer[7] is >0.65f and <1.45f && pufferSubmersion is >0.05f and <0.40f,
                $"河豚未漂浮 y={floatingPuffer[7]:F2} wet={pufferSubmersion:F2}");
            if(folder!=null) {
                RenderingServer.ForceDraw(false);
                using var image=scene.GetViewport().GetTexture().GetImage();
                Require(image.SavePng(Path.Combine(folder,"pufferfish.png"))==Error.Ok,"无法保存河豚画面");
            }
            scene.ResetCurrent();
            Require(!puffer.Visible && puffer.Multimesh.VisibleInstanceCount==0 && (await scene.ReadCube())[15]==0,
                "复位后河豚仍在场景中");
            GD.Print($"PUFFERFISH_OK placement/pick/float/reset y={floatingPuffer[7]:F3} wet={pufferSubmersion:F3}");

            var oceanProps = new[] {
                (Shape: BodyShape.Starfish, Menu: "PlaceStarfish", Node: "Starfish", Position: new Vector3(1.4f,2.4f,4.7f)),
                (Shape: BodyShape.Coral, Menu: "PlaceCoral", Node: "Coral", Position: new Vector3(3.4f,2.4f,3.9f)),
                (Shape: BodyShape.Sailboat, Menu: "PlaceSailboat", Node: "Sailboats", Position: new Vector3(5.0f,2.4f,2.6f))
            };
            for (int i=0; i<oceanProps.Length; i++) {
                var prop = oceanProps[i];
                var instance = scene.GetNode<MultiMeshInstance3D>($"TankFrame/{prop.Node}");
                Require(instance.Multimesh.Mesh.SurfaceGetMaterial(0) is StandardMaterial3D { AlbedoTexture: not null },
                    $"{prop.Node} 原模型贴图未加载");
                await DebugMenuCheck.Click(scene,"DebugHome");
                await DebugMenuCheck.Click(scene,"WaterInteractionPage");
                await DebugMenuCheck.Click(scene,prop.Menu);
                var pixel = camera.UnprojectPosition(prop.Position);
                Pointer(scene,pixel,true);
                Pointer(scene,pixel,false);
                var pose = await scene.ReadCube(i);
                var center = new Vector3(pose[3],pose[7],pose[11]);
                Require(instance.Visible && instance.Multimesh.VisibleInstanceCount == 1 &&
                    camera.UnprojectPosition(center).DistanceTo(pixel)<1, $"{prop.Node} 未通过菜单和鼠标放置");
                Pull(center,center+pullOffset);
                scene.Advance(3);
                Pointer(scene,camera.UnprojectPosition(center+pullOffset),false);
                Require((await scene.ReadCube(i))[12]>0.10f, $"{prop.Node} 未能拾取和拖动");
            }
            if(folder!=null) {
                await scene.ToSignal(scene.GetTree(),SceneTree.SignalName.ProcessFrame);
                RenderingServer.ForceDraw(false);
                using var image=scene.GetViewport().GetTexture().GetImage();
                Require(image.SavePng(Path.Combine(folder,"ocean-props-placed.png"))==Error.Ok,"无法保存海洋物件放置画面");
            }

            scene.ResetWater(WaterStart.Basin, false);
            foreach (var prop in oceanProps) scene.PlaceBody(prop.Position,prop.Shape);
            await Steps(300);
            var star = await scene.ReadDynamics(0);
            var coral = await scene.ReadDynamics(1);
            var boat = await scene.ReadCube(2);
            var boatHydro = await scene.ReadDynamics(2);
            Require(star[6]<0.01f && coral[6]<0.02f && star[4]>0.90f && coral[4]>0.85f,
                $"海星或珊瑚未沉底 star={star[6]:F3}/{star[4]:F3} coral={coral[6]:F3}/{coral[4]:F3}");
            Require(boat[5]>0.84f && boat[7] is >0.55f and <1.35f && boatHydro[4] is >0.30f and <0.90f,
                $"帆船未正立漂浮 up={boat[5]:F3} y={boat[7]:F3} wet={boatHydro[4]:F3}");
            if(folder!=null) {
                RenderingServer.ForceDraw(false);
                using var image=scene.GetViewport().GetTexture().GetImage();
                Require(image.SavePng(Path.Combine(folder,"ocean-props.png"))==Error.Ok,"无法保存海洋物件沉浮画面");
            }
            scene.ResetCurrent();
            foreach (var prop in oceanProps) {
                var instance = scene.GetNode<MultiMeshInstance3D>($"TankFrame/{prop.Node}");
                Require(!instance.Visible && instance.Multimesh.VisibleInstanceCount==0, $"复位后 {prop.Node} 仍在场景中");
            }
            Require((await scene.ReadCube())[15]==0,"海洋物件的物理状态未清除");
            GD.Print($"OCEAN_PROPS_OK placement/pick/sink/float/reset boat_y={boat[7]:F3} boat_up={boat[5]:F3}");
        } finally {
            camera.GlobalTransform=original;
            scene.CancelInteraction();
        }
    }

    private static void CheckBounds(DamBreak scene,float[] states,int? count=null)
    {
        Require(states.Length == (count ?? scene.Grid.Count)*8, "粒子数不符");
        float r=scene.Grid.Radius-0.0001f;
        for (int i=0; i<states.Length; i+=8)
        {
            for (int k=0; k<8; k++) Require(float.IsFinite(states[i+k]), "状态含非有限数值");
            Require(states[i] >= r && states[i+1] >= r && states[i+2] >= r &&
                states[i] <= ParticleSolver.Tank.X-r && states[i+1] <= ParticleSolver.Tank.Y-r &&
                states[i+2] <= ParticleSolver.Tank.Z-r, "粒子越出水箱");
        }
    }
    private static void Require(bool passed,string message)
    {
        if (!passed) throw new InvalidOperationException(message);
    }
}
