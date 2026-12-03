using Godot;
using System;
using System.Linq;
using System.Threading.Tasks;

internal static class PineEntryMovie
{
    internal static async Task Capture(DamBreak scene, Func<string, Task<Image>> capture)
    {
        var camera = scene.GetViewport().GetCamera3D();
        var water = (WaterSurface)camera.Compositor.CompositorEffects[0];
        var original = water.Settings;
        var before = original.With(WaterSettings.SheetContinuity, 0);
        var after = original.With(WaterSettings.SheetContinuity, 1);
        var initialPose = camera.GlobalTransform;
        float initialSize = camera.Size;
        var target = new Vector3(ParticleSolver.Tank.X * 0.58f, 1.35f, ParticleSolver.Tank.Z * 0.5f);
        var oblique = new Vector3(0.12f, 0.25f, 1).Normalized();
        var above = new Vector3(0, 1, 0.035f).Normalized();

        void SetWater(WaterSettings settings) =>
            RenderingServer.CallOnRenderThread(Callable.From(() => { water.Settings = settings; }));

        async Task Pair(string prefix, Vector3 direction)
        {
            camera.LookAtFromPosition(target + direction * 10f, target);
            camera.ForceUpdateTransform();
            SetWater(before);
            using var baseline = await capture(prefix + "-before");
            SetWater(after);
            using var experiment = await capture(prefix + "-after");
        }

        try
        {
            camera.Size = 3.9f;
            for (int step = 72; step <= 126; step++)
            {
                scene.Advance(step - scene.StepCount);
                var particles = await scene.ReadParticles();
                var cube = await scene.ReadCube();
                string prefix = $"pine-{step:000}";
                await Pair(prefix + "-side", oblique);
                await Pair(prefix + "-top", above);
                camera.LookAtFromPosition(target + oblique * 10f, target);
                camera.ForceUpdateTransform();
                scene.ToggleSurface();
                using var beads = await capture(prefix + "-particles");
                scene.ToggleSurface();
                if (step == 96)
                    await MeasureReconstruction(scene, before, after, SetWater);
                if (!particles.SequenceEqual(await scene.ReadParticles()) || !cube.SequenceEqual(await scene.ReadCube()))
                    throw new InvalidOperationException($"慢放采样时模拟状态发生变化，第 {step} 步");
                GD.Print($"PINE_MOVIE step={step} center_y={cube[7]:F3}");
            }
        }
        finally
        {
            camera.GlobalTransform = initialPose;
            camera.Size = initialSize;
            SetWater(original);
        }
    }

    // Hold one impact pose and rebuild the optical field every rendered frame.
    // Give the GPU queries time to settle after each change of variant.
    private static async Task MeasureReconstruction(DamBreak scene, WaterSettings before,
        WaterSettings after, Action<WaterSettings> setWater)
    {
        var viewport = scene.GetViewport().GetViewportRid();
        RenderingServer.ViewportSetMeasureRenderTime(viewport, true);
        try
        {
            foreach (var settings in new[] { before, after, after, before })
            {
                float strength = settings[WaterSettings.SheetContinuity];
                var samples = new double[24];
                for (int i = -12; i < samples.Length; i++)
                {
                    setWater(settings.With(WaterSettings.SheetContinuity, strength));
                    await scene.ToSignal(scene.GetTree(), SceneTree.SignalName.ProcessFrame);
                    if (i >= 0)
                        samples[i] = RenderingServer.ViewportGetMeasuredRenderTimeGpu(viewport);
                }
                Array.Sort(samples);
                GD.Print($"PINE_GPU sheet={strength} viewport_median_ms={(samples[11] + samples[12]) / 2:F3}");
            }
        }
        finally
        {
            RenderingServer.ViewportSetMeasureRenderTime(viewport, false);
        }
    }
}
