using Godot;
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

internal static class SurfaceCheck
{
    // Exercise the actual camera, compositor and input, and compare rendered pixels at fixed poses.
    public static async Task Run(DamBreak scene)
    {
        string? dir=OS.GetCmdlineUserArgs().FirstOrDefault(s=>s.StartsWith("--surface-frames="))?.Split('=',2)[1];
        var viewport=scene.GetViewport();
        var camera=viewport.GetCamera3D();
        var effect=camera.Compositor.CompositorEffects[0];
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
        using var surface=await Shot("closed-surface");
        effect.Enabled=false;
        using var dry=await Shot("closed-dry");
        effect.Enabled=true;
        var wetPoint=At(surface,new Vector3(0.92f,1.3f,1.6f));
        var emptyPoint=At(surface,new Vector3(4.1f,1.7f,1.45f));
        float wet=Difference(surface,dry,wetPoint), empty=Difference(surface,dry,emptyPoint);
        KeyPress(Key.V);
        using var beads=await Shot("closed-particles");
        float modeDelta=Difference(surface,beads,wetPoint);
        if(scene.SurfaceVisible || wet<0.06f || empty>0.01f || modeDelta<0.07f)
            throw new InvalidOperationException($"水面或空区像素验证失败，wet={wet:F4}, empty={empty:F4}, modes={modeDelta:F4}");
        var button=(Button)scene.FindChild("WaterDisplay",true,false);
        foreach(bool down in new[]{true,false}) {
            using var click=new InputEventMouseButton{ButtonIndex=MouseButton.Left,Pressed=down,Position=button.GetGlobalRect().GetCenter()};
            viewport.PushInput(click,true);
        }
        if(!scene.SurfaceVisible || scene.StepCount!=0 || !initial.SequenceEqual(await scene.ReadParticles()))
            throw new InvalidOperationException("视图切换影响了求解器");
        await CheckDrops(scene,Shot);
        KeyPress(Key.C);
        var dropletState=await scene.ReadParticles();
        var dropIndices=Enumerable.Range(0,ParticleSolver.Count).Where(i=>dropletState[8*i+1]>2).ToArray();
        if(dropIndices.Length!=66 || scene.Running || scene.Closed)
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
        scene.ResetTank();
        scene.Toggle();
        await Movie("dam",150);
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
        using var orbit=new InputEventMouseMotion{Relative=new Vector2(110,45),ButtonMask=MouseButtonMask.Right};
        scene._UnhandledInput(orbit);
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
        scene.ResetTank();
        GD.Print($"SURFACE_OK wet={wet:F3} dry={empty:F3} toggle={modeDelta:F3} airborne={airDelta:F3} underwater={underwater:F3} resized={rotated:F3}");
    }

    private static async Task CheckDrops(DamBreak scene,Func<string?,Task<Image>> shot)
    {
        using var still=new InputEventKey{Keycode=Key.T,Pressed=true};
        scene._UnhandledInput(still);
        var prime=await scene.ReadParticles();
        var camera=scene.GetViewport().GetCamera3D();
        var effect=camera.Compositor.CompositorEffects[0];
        // Three pairs above the pool: within attraction range, beyond range, and pulling apart.
        float[] centers={1.30f,3.15f,5.05f};
        float[] distances={0.265f,0.68f,0.17f};
        for(int pair=0;pair<3;pair++)
        for(int side=0;side<2;side++) {
            int i=(pair*2+side)*8;
            int sign=side*2-1;
            prime[i]=centers[pair]+sign*0.5f*distances[pair];
            prime[i+1]=2.95f; prime[i+2]=0.8f;
            prime[i+4]=pair==2 ? sign*1.35f : 0;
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
                Vector2I at=(Vector2I)(uv*water.GetSize()).Round();
                return Difference(water,dry,at,1);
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
        if(after.Gap[0]>=distances[0]-0.025f || Math.Abs(after.Gap[1]-distances[1])>0.003f || after.Gap[2]<0.44f)
            throw new InvalidOperationException("水粒子的吸引范围或拉开后的运动不正确");
        if(before.Center[0]>0.02f || before.Center[2]<0.025f || after.Center[0]<0.025f ||
           after.Center[1]>0.01f || after.Center[2]>0.01f || after.End.Min()<0.018f)
            throw new InvalidOperationException("水桥、独立飞滴或断开后的空气间隙未正确显示");
        scene.ResetTank();
        GD.Print("DROPS_OK attraction/beyond_range/neck_formation/neck_rupture/isolated_drops");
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
