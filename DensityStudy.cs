using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

internal static class DensityStudy
{
    internal static readonly bool Enabled = OS.GetCmdlineUserArgs().Contains("--study-density");

    // Both resolutions sample the same pool and the same falling sphere in tank coordinates.
    internal static float[] Seed(float spacing)
    {
        var tank = ParticleSolver.Tank;
        var center = new Vector3(tank.X / 2, 1.13f, tank.Z / 2);
        const float radius = 0.32f;
        var particles = new List<float>();
        for (int y = 0; (y + 0.5f) * spacing < center.Y + radius; y++)
        for (int z = 0; z < Mathf.RoundToInt(tank.Z / spacing); z++)
        for (int x = 0; x < Mathf.RoundToInt(tank.X / spacing); x++)
        {
            var p = new Vector3(x + 0.5f, y + 0.5f, z + 0.5f) * spacing;
            bool pool = p.Y < 0.24f;
            if (!pool && p.DistanceSquaredTo(center) > radius * radius) continue;
            particles.Add(p.X);
            particles.Add(p.Y);
            particles.Add(p.Z);
            particles.Add(1f);
            particles.Add(0f);
            particles.Add(pool ? 0f : -1.6f);
            particles.Add(0f);
            particles.Add(0f);
        }
        return particles.ToArray();
    }

    internal static async Task Run(DamBreak scene)
    {
        string? dir = OS.GetCmdlineUserArgs().FirstOrDefault(a => a.StartsWith("--surface-frames="))?.Split('=', 2)[1];
        var viewport = scene.GetViewport();
        if (Enabled)
        {
            var camera = viewport.GetCamera3D();
            var target = new Vector3(3.2f, 0.64f, ParticleSolver.Tank.Z / 2);
            camera.Size = 1.95f;
            camera.Position = target + new Vector3(0.75f, 1.8f, 7f);
            camera.LookAt(target);
            foreach (var layer in scene.GetChildren().OfType<CanvasLayer>()) layer.Hide();
        }
        if (OS.GetCmdlineUserArgs().Contains("--measure-density"))
        {
            await Measure(scene);
            return;
        }
        if (dir != null) Directory.CreateDirectory(dir);
        string label = OS.GetCmdlineUserArgs().Contains("--baseline") ? "80" : "425";
        string run = OS.GetCmdlineUserArgs().Contains("--short-step") ? label + "-short" : label;
        for (int step = 0; step <= 60; step += 2)
        {
            if (step > 0) scene.Advance(2);
            await scene.ToSignal(scene.GetTree(), SceneTree.SignalName.ProcessFrame);
            RenderingServer.ForceDraw(false);
            if (!scene.SurfaceVisible) throw new InvalidOperationException("密度对照的水面渲染失败");
            if (dir != null)
            {
                using var frame = viewport.GetTexture().GetImage();
                var path = Path.Combine(dir, $"density-{run}-{step:D3}.png");
                if (frame.SavePng(path) != Error.Ok) throw new IOException(path);
            }
            if (step % 30 == 0)
            {
                var state = await scene.ReadParticles();
                if (state.Length != scene.Grid.Count * 8 || !state.All(float.IsFinite))
                    throw new InvalidOperationException("密度对照的粒子数量或数值异常");
                float top = 0;
                for (int i = 0; i < state.Length; i += 8) top = Math.Max(top, state[i + 1]);
                GD.Print($"DENSITY_SAMPLE cells={label} step={step} count={scene.Grid.Count} spacing={scene.Grid.Spacing:F6} top={top:F4}");
            }
        }
        GD.Print($"DENSITY_OK run={run}");
    }

    // Run the live accumulator, including its four-step catch-up limit. Timed frames
    // exclude startup, scene resets, screenshots, particle readbacks and console output.
    private static async Task Measure(DamBreak scene)
    {
        var frameTimes = new List<double>();
        var gpuTimes = new List<double>();
        var impactTimes = new List<double>();
        var laterTimes = new List<double>();
        var viewport = scene.GetViewport().GetViewportRid();
        bool pine = OS.GetCmdlineUserArgs().Contains("--pine-impact");
        if (OS.GetCmdlineUserArgs().Contains("--crest-off"))
            scene.ApplySettings(DamBreak.SessionSettings.With(WaterSettings.CrestDetail, 0f));
        RenderingServer.ViewportSetMeasureRenderTime(viewport, true);
        scene.VerificationControlsClock = false;
        int steps = 0;
        try
        {
            for (int replay = 0; replay <= 4; replay++)
            {
                scene.ResetWater(pine ? WaterStart.Basin : WaterStart.Fall, true);
                if (pine) scene.ThrowCube();
                for (int i = 0; i < 6; i++)
                    await scene.ToSignal(scene.GetTree(), SceneTree.SignalName.ProcessFrame);
                var last = Time.GetTicksUsec();
                int start = scene.StepCount;
                while (scene.StepCount < (pine ? 160 : 120))
                {
                    await scene.ToSignal(scene.GetTree(), SceneTree.SignalName.ProcessFrame);
                    var now = Time.GetTicksUsec();
                    if (replay > 0)
                    {
                        double ms = (now - last) / 1000.0;
                        frameTimes.Add(ms);
                        int step = scene.StepCount;
                        if (Enabled && step >= 20 && step <= 60) impactTimes.Add(ms);
                        if (Enabled && step > 60) laterTimes.Add(ms);
                        gpuTimes.Add(RenderingServer.ViewportGetMeasuredRenderTimeGpu(viewport));
                    }
                    last = now;
                }
                if (replay > 0) steps += scene.StepCount - start;
            }
            if (!scene.SurfaceVisible || !gpuTimes.Any(t => t > 0))
                throw new InvalidOperationException("未取得连续水面或 GPU 计时");
            static double Percentile(List<double> values, double fraction)
            {
                if (values.Count == 0) return double.NaN;
                values.Sort();
                return values[(int)Math.Ceiling(values.Count * fraction) - 1];
            }
            double seconds = frameTimes.Sum() / 1000;
            GD.Print($"DENSITY_PERF count={scene.Grid.Count} viewport={scene.GetViewport().GetTexture().GetSize()} frames={frameTimes.Count} steps={steps} fps={frameTimes.Count/seconds:F1} p50_ms={Percentile(frameTimes,.50):F2} p95_ms={Percentile(frameTimes,.95):F2} over33_pct={100.0*frameTimes.Count(t=>t>1000.0/30)/frameTimes.Count:F1} sim_speed={steps*ParticleSolver.Dt/seconds:F3} viewport_gpu_p50_ms={Percentile(gpuTimes,.50):F2} impact_p50_ms={Percentile(impactTimes,.50):F2} later_p50_ms={Percentile(laterTimes,.50):F2}");
        }
        finally
        {
            RenderingServer.ViewportSetMeasureRenderTime(viewport, false);
        }
    }
}
