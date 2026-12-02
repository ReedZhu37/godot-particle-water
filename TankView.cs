using Godot;
using System;

internal sealed class TankView
{
    public MultiMesh Instances { get; }
    public MultiMesh CubeInstance { get; }
    private readonly MultiMeshInstance3D _cube = new() { Visible = false };
    private readonly ShaderMaterial _surface = new();
    private readonly ShaderMaterial _submergedEdges = new();
    private readonly MultiMeshInstance3D _beads = new();
    private readonly ShaderMaterial _beadMaterial = new();
    public WaterSurface Water { get; } = new();
    private readonly Node3D _gate = new();
    private readonly Camera3D _camera = new() { Projection = Camera3D.ProjectionType.Orthogonal, Size = 7.05f, Far = 36f };
    private readonly Node3D _root;
    private float _yaw = 0.32f, _pitch = 0.36f;

    public TankView(DamBreak root)
    {
        _root = root;
        Vector3 size = ParticleSolver.Tank;
        var env = new Godot.Environment {
            BackgroundMode = Godot.Environment.BGMode.Color, BackgroundColor = new Color("14212b"),
            AmbientLightSource = Godot.Environment.AmbientSource.Color,
            AmbientLightColor = new Color("cbdfeb"), AmbientLightEnergy = 0.72f
        };
        root.AddChild(new WorldEnvironment { Environment = env });
        Light(new Vector3(-3,8,5), Colors.White, 1.1f, true);
        Light(new Vector3(5,4,-6), new Color("83e7ff"), 0.7f, false);

        var rim = Material("63818a");
        var dark = Material("344f5c");
        var tick = Material("89a6ac");
        Box(root, new(size.X/2,-0.13f,size.Z/2), new(size.X+0.18f,0.24f,size.Z+0.18f), dark);
        var floor = new ShaderMaterial { Shader = GD.Load<Shader>("res://Shaders/Floor.gdshader") };
        Box(root, new(size.X/2,-0.013f,size.Z/2), new(size.X,0.025f,size.Z), floor);
        // A rear frame and end posts mark the physical bounds; the front stays open to inspection.
        foreach (float z in new[]{0f,size.Z})
            Box(root, new(size.X/2,0,z), new(size.X,0.024f,0.024f),rim);
        foreach (float x in new[]{0f,size.X})
        {
            Box(root, new(x,size.Y/2,0), new(0.023f,size.Y,0.023f),rim);
            Box(root, new(x,0,size.Z/2), new(0.025f,0.025f,size.Z),rim);
            Box(root, new(x,size.Y,size.Z/2), new(0.018f,0.018f,size.Z),dark);
            Box(root, new(x,size.Y/2,size.Z), new(0.012f,size.Y,0.012f),dark);
        }
        Box(root, new(size.X/2,size.Y,0), new(size.X,0.018f,0.018f),dark);
        for (int i=0; i<=32; i++)
        {
            float h = i%5 == 0 ? 0.09f : 0.042f;
            Box(root, new(i*0.2f, -0.03f-h/2, size.Z+0.093f), new(0.014f,h,0.008f),tick);
        }
        root.AddChild(_gate);
        var gateMaterial = Material("ecab65");
        var sheet = Material("dfa86a");
        sheet.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
        sheet.AlbedoColor = new Color(0.87f,0.61f,0.35f,0.11f);
        float gateX = ParticleSolver.GateX;
        Box(_gate, new(gateX,1.7f,size.Z/2), new(0.018f,3.4f,size.Z),sheet);
        foreach (float z in new[]{0f,size.Z})
            Box(_gate,new(gateX,1.7f,z),new(0.024f,3.4f,0.024f),gateMaterial);
        Box(_gate,new(gateX,3.4f,size.Z/2),new(0.026f,0.026f,size.Z),gateMaterial);

        _beadMaterial.Shader = GD.Load<Shader>("res://Shaders/Particles.gdshader");
        var bead = new SphereMesh { Radius = root.Grid.Radius, Height = 2*root.Grid.Radius,
            RadialSegments = 10, Rings = 5, Material = _beadMaterial };
        Instances = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseCustomData = true, Mesh = bead, InstanceCount = root.Grid.Count,
            CustomAabb = new Aabb(Vector3.Zero, size).Grow(0.2f) };
        _beads.Multimesh = Instances;
        root.AddChild(_beads);
        float edge = 2 * ParticleSolver.CubeHalf;
        _surface.Shader = GD.Load<Shader>("res://Shaders/Cube.gdshader");
        _submergedEdges.Shader = GD.Load<Shader>("res://Shaders/SubmergedEdges.gdshader");
        var block = new BoxMesh { Size = Vector3.One * edge, Material = _surface };
        CubeInstance = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseCustomData = true, Mesh = block, InstanceCount = 1,
            CustomAabb = new Aabb(Vector3.Zero, size + Vector3.Up*2).Grow(0.1f) };
        _cube.Multimesh = CubeInstance;
        root.AddChild(_cube);
        root.AddChild(_camera);
        _camera.Compositor = new Compositor { CompositorEffects = new() { Water } };
        _camera.Current = true;
        Aim();
    }

    private static StandardMaterial3D Material(string color) =>
        new() { AlbedoColor = new Color(color), Roughness = 0.58f };
    private static void Box(Node3D parent, Vector3 position, Vector3 size, Material material) =>
        parent.AddChild(new MeshInstance3D { Position = position,
            Mesh = new BoxMesh { Size = size, Material = material } });
    private void Light(Vector3 from, Color color, float energy, bool shadows)
    {
        var light = new DirectionalLight3D { Position = from, LightColor = color,
            LightEnergy = energy, ShadowEnabled = shadows, DirectionalShadowMaxDistance = 22 };
        _root.AddChild(light);
        light.LookAt(Vector3.Zero);
    }
    public void Gate(bool closed) => _gate.Visible = closed;
    public void SetParticleColor(int channel, Vector2 range, GradientTexture1D ramp)
    {
        _beadMaterial.SetShaderParameter("field_channel", channel);
        _beadMaterial.SetShaderParameter("field_range", range);
        _beadMaterial.SetShaderParameter("color_ramp", ramp);
    }
    public void ShowSurface(bool enabled)
    {
        Water.Enabled = enabled;
        _beads.Visible = !enabled;
        _surface.NextPass = enabled ? null : _submergedEdges;
    }
    public void ShowCube(bool visible) => _cube.Visible = visible;
    public void SetMaterial(BlockMaterial kind) => _surface.SetShaderParameter("material_kind",(int)kind);

    // The middle of the visible ray segment through the tank gives an aim point at any camera angle.
    public Vector2? ThrowTarget(Vector2 pixel)
    {
        Vector3 origin = _camera.ProjectRayOrigin(pixel), direction = _camera.ProjectRayNormal(pixel);
        float enter = 0, exit = _camera.Far;
        for (int k=0; k<3; k++)
        {
            float edge = ParticleSolver.Tank[k];
            if (Mathf.Abs(direction[k]) < 1e-6f)
            {
                if (origin[k] < 0 || origin[k] > edge) return null;
                continue;
            }
            float a = -origin[k]/direction[k], b = (edge-origin[k])/direction[k];
            enter = Mathf.Max(enter,Mathf.Min(a,b)); exit = Mathf.Min(exit,Mathf.Max(a,b));
            if (enter > exit) return null;
        }
        Vector3 hit = origin + direction*((enter+exit)*0.5f);
        return new Vector2(hit.X,hit.Z);
    }
    public void Rotate(Vector2 delta)
    {
        _yaw -= delta.X * 0.006f;
        _pitch = Mathf.Clamp(_pitch + delta.Y * 0.006f, 0.08f, 1.4f);
        Aim();
    }
    public void Zoom(float amount) => _camera.Size = Mathf.Clamp(_camera.Size*amount, 3.9f, 8f);
    private void Aim()
    {
        var target = new Vector3(3.2f,1.94f,0.8f);
        var direction = new Vector3(Mathf.Sin(_yaw)*Mathf.Cos(_pitch), Mathf.Sin(_pitch),
            Mathf.Cos(_yaw)*Mathf.Cos(_pitch));
        _camera.Position = target + direction*11;
        _camera.LookAt(target);
    }
}
