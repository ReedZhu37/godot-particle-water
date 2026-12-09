using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

internal static class RuntimeMotionCheck
{
    private const int Replays = 2;
    private const double Duration = 6;
    private const double SettleTime = 1.25;
    private const float ShakeHz = 2f;
    private const float MaxTilt = 75f;
    private const float YawDegreesPerSecond = 360f;
    private const double SlowFrameMs = 1000.0 / 30;
    private const string ResolutionOption = "--motion-render=";

    private sealed record MotionCase(string Name, float TiltDegrees, float YawRate, bool DropBlocks);
    private sealed record MotionRun(double[] Frames, double[] GpuFrames, double SimulationSpeed,
        int WrongSize, int NonFinite, int OutsideTank, int InvalidBlocks)
    {
        internal bool Stable => WrongSize == 0 && NonFinite == 0 && OutsideTank == 0 && InvalidBlocks == 0;
    }

    internal static async Task Run(DamBreak scene, Action<Quaternion> setRotation)
    {
        MotionCase[] cases =
        [
            new("control", 0, 0, false),
            new("fast_yaw", 0, YawDegreesPerSecond, false),
            new("rapid_rock", MaxTilt, 0, false),
            new("combined_impact", MaxTilt, YawDegreesPerSecond, true)
        ];
        var runs = cases.ToDictionary(test => test.Name, _ => new List<MotionRun>());
        var window = scene.GetWindow();
        var viewport = window.GetViewportRid();
        var requestedSize = ConfigureRenderSize(window);
        RenderingServer.ViewportSetMeasureRenderTime(viewport, true);
        scene.VerificationControlsClock = false;
        try
        {
            // Let the renderer apply the new viewport size before validating it.
            for (int i = 0; i < 4; i++)
                await scene.ToSignal(scene.GetTree(), SceneTree.SignalName.ProcessFrame);
            var renderSize = await scene.ReadSurfaceSize();
            if (renderSize == Vector2I.Zero || (requestedSize.HasValue && renderSize != requestedSize.Value))
                throw new InvalidOperationException($"水面渲染尺寸为 {renderSize}，要求尺寸为 {requestedSize}。");
            GD.Print(FormattableString.Invariant(
                $"MOTION_SETUP start=basin particles={scene.Grid.Count} spacing={scene.Grid.Spacing:F4} viewport={window.GetTexture().GetSize()} render={renderSize} window={window.Size} max_fps={Engine.MaxFps} replays={Replays} seconds={Duration:F1}"));
            for (int run = 1; run <= Replays; run++)
            {
                foreach (var test in cases)
                {
                    var result = await Replay(scene, viewport, setRotation, test);
                    if (await scene.ReadSurfaceSize() != renderSize)
                        throw new InvalidOperationException("测量期间水面渲染尺寸发生变化。");
                    runs[test.Name].Add(result);
                    Report("MOTION_RUN", test, run.ToString(CultureInfo.InvariantCulture), [result]);
                }
            }
            foreach (var test in cases) Report("MOTION_SUMMARY", test, "all", runs[test.Name]);
            if (!scene.SurfaceVisible || runs.Values.SelectMany(results => results).Any(r => !r.Stable || r.GpuFrames.Length == 0))
                throw new InvalidOperationException("旋转压测未通过，详见 MOTION_RUN 和 MOTION_SUMMARY。");
            GD.Print("MOTION_OK checked=surface,particle_count,finite_state,tank_bounds,rigid_bodies");
        }
        finally
        {
            RenderingServer.ViewportSetMeasureRenderTime(viewport, false);
            setRotation(Quaternion.Identity);
        }
    }

    private static Vector2I? ConfigureRenderSize(Window window)
    {
        var option = OS.GetCmdlineUserArgs().FirstOrDefault(arg => arg.StartsWith(ResolutionOption, StringComparison.Ordinal));
        if (option == null) return null;
        var dimensions = option[ResolutionOption.Length..].Split('x');
        if (dimensions.Length != 2 || !int.TryParse(dimensions[0], out int width) ||
            !int.TryParse(dimensions[1], out int height) || width <= 0 || height <= 0)
            throw new ArgumentException("使用 --motion-render=宽x高，例如 --motion-render=1920x1080。");
        var size = new Vector2I(width, height);
        window.ContentScaleMode = Window.ContentScaleModeEnum.Viewport;
        window.ContentScaleAspect = Window.ContentScaleAspectEnum.Keep;
        window.ContentScaleSize = size;
        return size;
    }

    private static async Task<MotionRun> Replay(DamBreak scene, Rid viewport, Action<Quaternion> setRotation, MotionCase test)
    {
        scene.ResetWater(WaterStart.Basin, true);
        var tree = scene.GetTree();
        var readyAt = Time.GetTicksUsec();
        while ((Time.GetTicksUsec() - readyAt) * 1e-6 < SettleTime)
            await scene.ToSignal(tree, SceneTree.SignalName.ProcessFrame);

        var frames = new List<double>();
        var gpu = new List<double>();
        var start = Time.GetTicksUsec();
        var last = start;
        var startStep = scene.StepCount;
        double elapsed = 0;
        int blocks = 0;
        while (elapsed < Duration)
        {
            await scene.ToSignal(tree, SceneTree.SignalName.ProcessFrame);
            var now = Time.GetTicksUsec();
            elapsed = (now - start) * 1e-6;
            frames.Add((now - last) / 1000.0);
            last = now;
            double gpuMs = RenderingServer.ViewportGetMeasuredRenderTimeGpu(viewport);
            if (gpuMs > 0) gpu.Add(gpuMs);
            if (elapsed >= Duration) break;

            if (test.TiltDegrees != 0 || test.YawRate != 0)
            {
                float tilt = test.TiltDegrees * Mathf.Sin(Mathf.Tau * ShakeHz * (float)elapsed);
                float yaw = test.YawRate * (float)elapsed;
                setRotation(new Quaternion(Vector3.Up, Mathf.DegToRad(yaw)) *
                    new Quaternion(Vector3.Right, Mathf.DegToRad(tilt)));
            }
            if (test.DropBlocks && blocks < 2 && elapsed >= (blocks == 0 ? 1 : 3))
            {
                scene.SelectMaterial(blocks == 0 ? BlockMaterial.Pine : BlockMaterial.Steel);
                scene.ThrowCube(new Vector2(blocks == 0 ? 2f : 4.4f, 3.2f));
                blocks++;
            }
        }
        double speed = (scene.StepCount - startStep) * ParticleSolver.Dt / elapsed;

        // Read back outside the measured interval so diagnostics don't stall a sampled frame.
        var state = await scene.ReadParticles();
        int nonFinite = 0, outside = 0, invalidBlocks = test.DropBlocks ? 2 - blocks : 0;
        const float tolerance = 0.001f;
        var bound = ParticleSolver.Tank;
        for (int i = 0; i < state.Length; i += 8)
        {
            if (!float.IsFinite(state[i]) || !float.IsFinite(state[i + 1]) || !float.IsFinite(state[i + 2]) ||
                !float.IsFinite(state[i + 3]) || !float.IsFinite(state[i + 4]) || !float.IsFinite(state[i + 5]) ||
                !float.IsFinite(state[i + 6]) || !float.IsFinite(state[i + 7]))
            {
                nonFinite++;
                continue;
            }
            if (state[i] < -tolerance || state[i] > bound.X + tolerance ||
                state[i + 1] < -tolerance || state[i + 1] > bound.Y + tolerance ||
                state[i + 2] < -tolerance || state[i + 2] > bound.Z + tolerance)
                outside++;
        }
        for (int i = 0; i < blocks; i++)
        {
            var block = await scene.ReadCube(i);
            Vector3 position = block.Length == 16 ? new Vector3(block[3], block[7], block[11]) : Vector3.Zero;
            if (block.Length != 16 || !block.All(float.IsFinite) || block[15] <= 0 ||
                position.X < -tolerance || position.X > bound.X + tolerance ||
                position.Y < -tolerance || position.Y > bound.Y + tolerance ||
                position.Z < -tolerance || position.Z > bound.Z + tolerance)
                invalidBlocks++;
        }
        return new MotionRun(frames.ToArray(), gpu.ToArray(), speed,
            state.Length == scene.Grid.Count * 8 ? 0 : 1, nonFinite, outside, invalidBlocks);
    }

    private static void Report(string label, MotionCase test, string run, IEnumerable<MotionRun> runs)
    {
        var samples = runs.ToArray();
        var times = samples.SelectMany(r => r.Frames).Order().ToArray();
        var gpu = samples.SelectMany(r => r.GpuFrames).Order().ToArray();
        int slow = times.Count(t => t > SlowFrameMs);
        GD.Print(FormattableString.Invariant(
            $"{label} case={test.Name} run={run} tilt_deg={test.TiltDegrees:F0} yaw_deg_s={test.YawRate:F0} frames={times.Length} fps={times.Length * 1000.0 / times.Sum():F2} p95_ms={Percentile(times, .95):F2} p99_ms={Percentile(times, .99):F2} max_ms={times[^1]:F2} over33_frames={slow} sim_speed_min={samples.Min(r => r.SimulationSpeed):F3} viewport_gpu_p95_ms={Percentile(gpu, .95):F2} wrong_size={samples.Sum(r => r.WrongSize)} nonfinite={samples.Sum(r => r.NonFinite)} outside={samples.Sum(r => r.OutsideTank)} invalid_blocks={samples.Sum(r => r.InvalidBlocks)}"));
    }

    private static double Percentile(double[] sorted, double fraction) =>
        sorted.Length == 0 ? double.NaN : sorted[(int)Math.Ceiling(sorted.Length * fraction) - 1];
}
