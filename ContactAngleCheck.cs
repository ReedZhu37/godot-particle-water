using Godot;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

// Zero-gravity sessile drop on z=0. Rotate the experiment so the footprint
// can spread across the wide pane without touching an unrelated tank wall.
internal static class ContactAngleCheck
{
    public static float[] SphericalCap(float d,float angle)
    {
        float c=MathF.Cos(Mathf.DegToRad(angle));
        float radius=0.8f*MathF.Cbrt(2/((1-c)*(1-c)*(2+c)));
        float height=radius*(1-c);
        var seed=new List<float>();
        int layers=(int)Math.Ceiling(radius/d);
        for(int z=0;z<Math.Ceiling(height/d);z++)
        for(int y=-layers;y<layers;y++)
        for(int x=-layers;x<layers;x++)
        {
            var p=new Vector3(x+0.5f,y+0.5f,z+0.5f)*d;
            if((p+new Vector3(0,0,radius*c)).LengthSquared()>radius*radius) continue;
            seed.AddRange(new[]{3.2f+p.X,1.95f+p.Y,p.Z,1f,0f,0f,0f,0f});
        }
        return seed.ToArray();
    }

    // Measure from the particle positions only. Use the median footprint radius
    // over azimuthal sectors, extrapolating the first two layers to the wall.
    private static (float Angle,float Height,float Base,float Speed) Measure(float[] p,float d)
    {
        int count=p.Length/8;
        float cx=0,cy=0,sumSq=0;
        for(int i=0;i<p.Length;i+=8) {cx+=p[i]; cy+=p[i+1];}
        cx/=count; cy/=count;
        const int sectors=24;
        float[,] edges=new float[2,sectors];
        var heights=new float[count];
        for(int i=0;i<p.Length;i+=8)
        {
            float x=p[i]-cx,y=p[i+1]-cy,z=p[i+2];
            heights[i/8]=z;
            sumSq+=p[i+4]*p[i+4]+p[i+5]*p[i+5]+p[i+6]*p[i+6];
            int band=(int)(z/d);
            if(band>1) continue;
            int sector=Math.Clamp((int)((MathF.Atan2(y,x)+MathF.PI)*sectors/MathF.Tau),0,sectors-1);
            edges[band,sector]=Math.Max(edges[band,sector],MathF.Sqrt(x*x+y*y));
        }
        var baseRadii=new List<float>();
        for(int k=0;k<sectors;k++)
            if(edges[0,k]>0 && edges[1,k]>0)
                baseRadii.Add(1.5f*edges[0,k]-0.5f*edges[1,k]+0.5f*d);
        if(baseRadii.Count<sectors*3/4) throw new InvalidOperationException("液滴底部未覆盖足够的方位，无法测量接触角");
        baseRadii.Sort();
        Array.Sort(heights);
        float height=heights[(int)(0.998f*(count-1))]+0.5f*d, radius=baseRadii[baseRadii.Count/2];
        return (Mathf.RadToDeg(2*MathF.Atan2(height,radius)),height,radius,MathF.Sqrt(sumSq/count));
    }

    public static async Task Run(DamBreak scene)
    {
        var seed=await scene.ReadParticles();
        float d=scene.Grid.Spacing;
        var settings=DamBreak.SessionSettings.With(WaterSettings.SurfaceTension,0.12f)
            .With(WaterSettings.Gravity,0).With(WaterSettings.Damping,1.5f)
            .With(WaterSettings.Viscosity,0.10f).With(WaterSettings.Repulsion,0.0003f);
        bool reference=OS.GetCmdlineUserArgs().Contains("--fine"), allMatched=true;
        GD.Print($"CONTACT_ANGLE_INITIAL particles={scene.Grid.Count} measured={Measure(seed,d).Angle:F2}");
        foreach(int angle in new[]{45,60,90,120})
        {
            var known=Measure(SphericalCap(d,angle),d);
            GD.Print($"CONTACT_ANGLE_CONTROL nominal={angle} measured={known.Angle:F2}");
            if(reference && Math.Abs(known.Angle-angle)>2)
                throw new InvalidOperationException("精细档解析球冠的测量误差超过 2°");
            scene.ApplySettings(settings.With(WaterSettings.ContactAngle,angle));
            scene.RestoreWaterForCheck(seed,0);
            var late=new List<float>();
            for(int step=10;step<=1440;step+=10)
            {
                scene.Advance(10);
                await scene.ToSignal(scene.GetTree(),SceneTree.SignalName.ProcessFrame);
                if(step%180!=0) continue;
                var snapshot=await scene.ReadParticles();
                if(!snapshot.All(float.IsFinite)) throw new InvalidOperationException("接触角测试出现非有限粒子数据");
                for(int i=0;i<snapshot.Length;i+=8)
                    if(snapshot[i]<d || snapshot[i]>ParticleSolver.Tank.X-d ||
                       snapshot[i+1]<d || snapshot[i+1]>ParticleSolver.Tank.Y-d || snapshot[i+2]>ParticleSolver.Tank.Z-d)
                        throw new InvalidOperationException("液滴接近其他边界，球冠测量无效");
                var m=Measure(snapshot,d);
                if(step>=1080) late.Add(m.Angle);
                GD.Print($"CONTACT_ANGLE target={angle} step={step} measured={m.Angle:F2} error={m.Angle-angle:F2} H={m.Height:F4} B={m.Base:F4} rms={m.Speed:F4}");
            }
            float mean=late.Average(), range=late.Max()-late.Min();
            bool matched=Math.Abs(mean-angle)<=5 && range<=2;
            allMatched &= matched;
            GD.Print($"CONTACT_ANGLE_RESULT target={angle} mean={mean:F2} error={mean-angle:F2} late_range={range:F2} within_5deg={matched}");
        }
        if(reference && !allMatched) throw new InvalidOperationException("精细档有接触角超出误差或稳定性范围");
        if(reference) GD.Print("CONTACT_ANGLE_FINE_OK");
    }

    // Apparent angle of the resolved waterline. A secant between the two
    // nearest particle rows does not resolve the microscopic tangent at z=0.
    public static async Task RunBasin(DamBreak scene)
    {
        float d=scene.Grid.Spacing;
        var settings=DamBreak.SessionSettings.With(WaterSettings.SurfaceTension,0.12f);
        foreach(int angle in new[]{45,60,90,120})
        {
            scene.ApplySettings(settings.With(WaterSettings.ContactAngle,angle));
            scene.ResetWater(WaterStart.Basin);
            for(int step=10;step<=900;step+=10)
            {
                scene.Advance(10);
                await scene.ToSignal(scene.GetTree(),SceneTree.SignalName.ProcessFrame);
                if(step!=540 && step!=720 && step!=900) continue;
                var p=await scene.ReadParticles();
                if(!p.All(float.IsFinite)) throw new InvalidOperationException("静水接触角测试出现非有限数据");
                int columns=(int)(ParticleSolver.Tank.X/(2*d));
                var maxY=new float[2,2,columns];
                var depth=new float[2,2,columns];
                for(int i=0;i<p.Length;i+=8)
                {
                    if(p[i]<0.8f || p[i]>ParticleSolver.Tank.X-0.8f) continue;
                    float z=Math.Min(p[i+2],ParticleSolver.Tank.Z-p[i+2]);
                    int band=(int)(z/d), side=p[i+2]<ParticleSolver.Tank.Z/2 ? 0 : 1, x=(int)(p[i]/(2*d));
                    if(band>1 || p[i+1]<=maxY[side,band,x]) continue;
                    maxY[side,band,x]=p[i+1];
                    depth[side,band,x]=z;
                }
                var apparent=new List<float>();
                for(int k=0;k<2;k++) for(int x=0;x<columns;x++)
                    if(maxY[k,0,x]>0 && maxY[k,1,x]>0)
                        apparent.Add(Mathf.RadToDeg(MathF.Atan2(depth[k,1,x]-depth[k,0,x],maxY[k,0,x]-maxY[k,1,x])));
                if(apparent.Count<columns) throw new InvalidOperationException("两侧玻璃水线采样不足");
                apparent.Sort();
                GD.Print($"BASIN_ANGLE target={angle} step={step} apparent={apparent[apparent.Count/2]:F2} samples={apparent.Count}");
            }
        }
    }
}

