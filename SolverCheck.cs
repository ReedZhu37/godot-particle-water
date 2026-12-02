using Godot;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

internal static class SolverCheck
{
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
        await CheckConsoleFlow(scene);
        await CheckProfiles(scene);
        await CheckGlass(scene);
        await Capture("closed");
        scene.SingleStep();
        var afterOne = await scene.ReadParticles();
        int falling = 0;
        for (int i=5; i<afterOne.Length; i+=8) if (afterOne[i] < 0) falling++;
        Require(scene.StepCount == 1 && !scene.Closed && !scene.Running && falling > scene.Grid.Count/3,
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
        scene.ResetTank();
        Require(scene.StepCount == 0 && scene.Closed && initial.SequenceEqual(await scene.ReadParticles()), "初态复位失败");
        scene.Toggle();
        bool hitWall = false, hasReturnFlow = false;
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
            float front = 0, highest = 0;
            int pastGate = 0, returning = 0;
            double speedSq = 0;
            for (int i=0; i<values.Length; i+=8)
            {
                front = Math.Max(front,values[i]); highest = Math.Max(highest,values[i+1]);
                if (values[i] > ParticleSolver.GateX+0.2f) pastGate++;
                if (values[i] > ParticleSolver.Tank.X*0.6f && values[i+4] < -0.3f) returning++;
                speedSq += values[i+4]*values[i+4] + values[i+5]*values[i+5] + values[i+6]*values[i+6];
            }
            lastRms = Math.Sqrt(speedSq/scene.Grid.Count);
            peakRms = Math.Max(peakRms,lastRms);
            GD.Print($"step={target} front={front:F3} height={highest:F3} rms_speed={lastRms:F3} past_gate={pastGate} returning={returning}");
            if (target == 60 || target == 90 || target == 120) await Capture("step-"+target);
            if (target == 90) Require(pastGate > scene.Grid.Count/5, "开闸后水体未能铺开");
            if (front >= ParticleSolver.Tank.X-scene.Grid.Radius-0.025f) hitWall = true;
            if (hitWall && returning > 20) hasReturnFlow = true;
        }
        Require(hitWall && hasReturnFlow, "未检测到撞击右壁后的回流");
        Require(lastRms < 0.7 * peakRms, "长时间运行后速度未衰减");
        await CheckMaterials(scene, Frame, folder == null ? null : Capture);
        using var still = new InputEventKey { Keycode=Key.T, Pressed=true };
        scene._UnhandledInput(still);
        var basin = await scene.ReadParticles();
        Require(!scene.Closed && scene.Running && scene.StepCount==0 && (await scene.ReadCube())[15]==0 &&
            basin.Where((value,i) => i%8==0).Max()>6.2f && basin.Where((value,i) => i%8==1).Max()<1.0f,
            "静水对比初态错误");
        scene.ResetTank();
        Require(initial.SequenceEqual(await scene.ReadParticles()), "运动后的复位失败");
        Require((await scene.ReadCube())[15] == 0, "复位后方块仍在参与求解");
        using var shortcut = new InputEventKey { Keycode=Key.B, Pressed=true };
        scene._UnhandledInput(shortcut);
        Require(scene.Running && !scene.Closed && (await scene.ReadCube())[15] > 0,
            "关闸时按 B 未开始投掷");
        scene.ResetTank();
        GD.Print($"DAM_BREAK_OK particles={scene.Grid.Count} steps=900 live/single_step/pause/reset/bounds/outflow/return/damping=pass");
    }

    private static async Task CheckConsoleFlow(DamBreak scene)
    {
        var console=scene.GetNode("/root/LimboConsole");
        void Run(string command) => console.Call("execute_command",command,true);
        Run("water scene basin");
        Run("water pause");
        var pair=await scene.ReadParticles();
        for(int i=0;i<2;i++) {
            pair[8*i]=3+i*scene.Grid.Spacing; pair[8*i+1]=2.5f; pair[8*i+2]=0.8f;
            pair[8*i+6]=i==0 ? 1f : -1f;
        }
        Run("water set gravity 0");
        Run("water set cohesion 0");
        Run("water set repulsion 0");
        async Task<float> RelativeSpeed(string viscosity)
        {
            Run("water set viscosity "+viscosity);
            scene.RestoreWaterForCheck(pair,0);
            Run("water step");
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
        Run("water scene dam");
        GD.Print($"CONSOLE_FLOW_OK pair_speed_difference free={free:F3} viscous={viscous:F3}");
    }

    private static async Task CheckProfiles(DamBreak scene)
    {
        var console=scene.GetNode("/root/LimboConsole");
        var picker=(OptionButton)scene.FindChild("LiquidPicker",true,false);
        void Run(string command) => console.Call("execute_command",command,true);
        Run("water set iso 0.5");
        float previousFront=float.PositiveInfinity;
        foreach (string id in new[]{"light_water","water","syrup","honey"})
        {
            var before=await scene.ReadParticles();
            int atStep=scene.StepCount;
            Run("water profile "+id);
            var profile=scene.FindProfile(id);
            Require(profile!=null && profile.Matches(DamBreak.SessionSettings) &&
                picker.GetItemText(picker.Selected)==profile.Label && DamBreak.SessionSettings[WaterSettings.Iso]==0.5f &&
                scene.StepCount==atStep && before.SequenceEqual(await scene.ReadParticles()),"液体切换错误："+id);
            scene.ResetTank();
            scene.SingleStep();
            scene.Advance(59);
            var particles=await scene.ReadParticles();
            CheckBounds(scene,particles);
            var xs=particles.Where((_,i)=>i%8==0).Order().ToArray();
            float front=xs[(int)(xs.Length*0.95)];
            GD.Print($"PROFILE {id} step=60 front_x_p95={front:F3}");
            Require(front<previousFront,"溃坝后液体的流动性顺序错误："+id);
            previousFront=front;
        }
        Run("water set viscosity 0.13");
        Require(picker.GetItemText(picker.Selected)=="自定义","微调后没有显示自定义液体");
        Run("water preset original");
        Require(DamBreak.SessionSettings[WaterSettings.BlockLinearDrag]==scene.FindProfile("honey")!.BlockDrag,
            "旧预设覆盖了方块阻力");
        Run("water reset");
        scene.ResetTank();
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
        scene.ResetTank();
    }

    private static async Task CheckMaterials(DamBreak scene, Func<Task> frame, Func<string,Task>? capture)
    {
        float[] calm = await scene.ReadParticles();
        int startStep = scene.StepCount;
        float foamWet = 0;
        foreach (BlockMaterial kind in Enum.GetValues<BlockMaterial>())
        {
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
        await DebugMenuCheck.Click(scene,"DebugHome");
        await DebugMenuCheck.Click(scene,"DebugBlocks");
        await DebugMenuCheck.Click(scene,"MaterialPine");
        await DebugMenuCheck.Click(scene,"DebugHome");
        Require(scene.NextMaterial==BlockMaterial.Pine,"材质按钮选择失败");
        Require(Mathf.IsEqualApprox((await scene.ReadDynamics())[3],BlockMaterial.Steel.Density()),"选择下一材质改变了已有方块");
        var camera=scene.GetViewport().GetCamera3D();
        Vector2 pixel=camera.UnprojectPosition(new Vector3(5.35f,1.7f,0.8f));
        using var click=new InputEventMouseButton { ButtonIndex=MouseButton.Left,Pressed=true,Position=pixel };
        scene.GetViewport().PushInput(click,true);
        var aimed=await scene.ReadCube();
        Require(!scene.Running && aimed[3]>4.5f && aimed[7]>ParticleSolver.Tank.Y &&
            Mathf.IsEqualApprox((await scene.ReadDynamics())[3],BlockMaterial.Pine.Density()),"点选重投失败");
        await frame();
        Require(aimed.SequenceEqual(await scene.ReadCube()),"暂停投掷后未冻结");
        scene.SingleStep();
        Require((await scene.ReadCube())[7]<aimed[7],"单步下落失败");
        GD.Print("MATERIALS_OK rotate/contacts/foam_float/pine_float/steel_floor/aim/pause/reset=pass");
    }

    private static void CheckBounds(DamBreak scene,float[] states)
    {
        Require(states.Length == scene.Grid.Count*8, "粒子数不符");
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
