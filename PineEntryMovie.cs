using Godot;
using System;
using System.Linq;
using System.Threading.Tasks;

internal static class PineEntryMovie
{
    internal static async Task Capture(DamBreak scene, Func<string, Task<Image>> capture)
    {
        var camera = scene.GetViewport().GetCamera3D();
        var water = camera.Compositor.CompositorEffects.OfType<WaterSurface>().Single();
        var original = water.Settings;
        var before = original.With(WaterSettings.EntrySheet, 0);
        var after = original.With(WaterSettings.EntrySheet, 1);
        var initialPose = camera.GlobalTransform;
        float initialSize = camera.Size;
        uint initialCullMask = camera.CullMask;
        var initialEnvironment = camera.Environment;
        var captureEnvironment = (Godot.Environment)(initialEnvironment ?? camera.GetWorld3D().Environment).Duplicate();
        // The silhouette check identifies water against a fixed, dark background.
        captureEnvironment.BackgroundMode = Godot.Environment.BGMode.Color;
        captureEnvironment.BackgroundColor = new Color("14212b");
        var target = new Vector3(ParticleSolver.Tank.X * 0.58f, 1.35f, ParticleSolver.Tank.Z * 0.5f);
        var oblique = new Vector3(0.12f, 0.25f, 1).Normalized();
        var above = new Vector3(0, 1, 0.035f).Normalized();

        void SetWater(WaterSettings settings) =>
            RenderingServer.CallOnRenderThread(Callable.From(() => { water.Settings = settings; }));

        Image? earlySky = null;
        int visiblyChanged = 0;
        async Task Pair(string prefix, Vector3 direction, int step)
        {
            camera.LookAtFromPosition(target + direction * 10f, target);
            camera.ForceUpdateTransform();
            SetWater(before);
            using var baseline = await capture(prefix + "-before");
            SetWater(after);
            using var experiment = await capture(prefix + "-after");
            if (direction != oblique) return;
            if (step == 72) earlySky = (Image)baseline.Duplicate();
            if (step < 96 || step > 112) return;
            // Compare water against the original sky so changes in white strokes
            // inside the pool cannot pass the silhouette check.
            int beforeSky = 0, afterSky = 0;
            int width = baseline.GetWidth(), height = baseline.GetHeight();
            for (int y = 0; y < height / 2; y += 2)
            for (int x = width / 6; x < 5 * width / 6; x += 2)
            {
                var sky = earlySky!.GetPixel(x, y);
                if (sky.R >= 0.15f || sky.G >= 0.19f || sky.B >= 0.24f) continue;
                static bool IsWater(Color c) => c.G > 0.20f && c.G > c.R + 0.08f && c.B > c.R + 0.08f;
                if (IsWater(baseline.GetPixel(x,y))) beforeSky++;
                if (IsWater(experiment.GetPixel(x,y))) afterSky++;
            }
            if (4 * (afterSky - beforeSky) > 0.006 * width * height) visiblyChanged++;
            if (step == 108)
                GD.Print($"PINE_SILHOUETTE step=108 before={beforeSky} after={afterSky} stride=2");
        }

        try
        {
            camera.Size = 3.9f;
            camera.Environment = captureEnvironment;
            camera.SetCullMaskValue(2, false); // Hide the room on the fixed-background silhouette captures.
            for (int step = 72; step <= 164; step++)
            {
                scene.Advance(step - scene.StepCount);
                var particles = await scene.ReadParticles();
                var cube = await scene.ReadCube();
                string prefix = $"pine-{step:000}";
                await Pair(prefix + "-side", oblique, step);
                await Pair(prefix + "-top", above, step);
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
            if (visiblyChanged < 5)
                throw new InvalidOperationException($"连续水片的可见轮廓变化过小，仅 {visiblyChanged} 帧超过阈值");
            GD.Print($"PINE_SILHOUETTE_OK frames={visiblyChanged}/17");
        }
        finally
        {
            earlySky?.Dispose();
            camera.GlobalTransform = initialPose;
            camera.Size = initialSize;
            camera.Environment = initialEnvironment;
            camera.CullMask = initialCullMask;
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
                float strength = settings[WaterSettings.EntrySheet];
                var samples = new double[24];
                for (int i = -12; i < samples.Length; i++)
                {
                    setWater(settings.With(WaterSettings.EntrySheet, strength));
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
