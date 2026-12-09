using Godot;
using System;

internal sealed class TankView
{
    public MultiMesh Instances { get; }
    internal const int InitialBlockCapacity = 4;
    private readonly MultiMeshInstance3D _cube = new() { Visible = false };
    private readonly MultiMeshInstance3D[] _bodyMeshes;
    private readonly MeshInstance3D _placement = new() { Visible = false, Name = "PlacementPreview",
        CastShadow = GeometryInstance3D.ShadowCastingSetting.Off };
    private readonly SphereMesh _waterPreview = new() { Radius=ParticleSolver.BlobRadius, Height=2*ParticleSolver.BlobRadius };
    private readonly TorusMesh _nozzle = new() {
        InnerRadius = ParticleSolver.EmitterRadius, OuterRadius = ParticleSolver.EmitterRadius + 0.045f,
        Rings = 32, RingSegments = 8
    };
    private readonly StandardMaterial3D _placementMaterial = new() {
        ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
        Transparency = BaseMaterial3D.TransparencyEnum.Alpha,
        AlbedoColor = new Color("9ae8d985")
    };
    internal bool HasBlock => Array.Exists(_bodyMeshes, instance => instance.Visible);
    private readonly ShaderMaterial _surface = new();
    private readonly ShaderMaterial _submergedEdges = new();
    private readonly MultiMeshInstance3D _beads = new();
    private readonly ShaderMaterial _beadMaterial = new();
    private readonly Node3D _tank = new() { Name = "TankFrame" };
    private static readonly Vector3 TankCenter = ParticleSolver.Tank * 0.5f;
    public WaterSurface Water { get; } = new();
    internal TankGlass Glass { get; } = new();
    internal CameraDepthOfField DepthOfField { get; } = new();
    private readonly Camera3D _camera = new() { Projection = Camera3D.ProjectionType.Orthogonal, Size = 10.8f, Far = 64f };
    private readonly DamBreak _root;
    private readonly SpotLight3D? _keyLight, _topFill;
    private (WaterSurface.Spot Key, WaterSurface.Spot Fill) _lastLights;
    private Texture2D? _lastProjector;
    private Quaternion _tankRotation = Quaternion.Identity;
    private float _yaw = 0.48f, _pitch = 0.41f;

    public TankView(DamBreak root)
    {
        _root = root;
        Vector3 size = ParticleSolver.Tank;
        _keyLight = root.GetNodeOrNull<SpotLight3D>("KeyLight");
        _topFill = root.GetNodeOrNull<SpotLight3D>("TopFill");
        var tree = root.GetTree();
        tree.ProcessFrame += SyncSpotLights;
        root.TreeExiting += () => tree.ProcessFrame -= SyncSpotLights;
        SyncSpotLights();
        root.AddChild(_tank);

        var tick = Material("89a6ac");
        for (int i=0; i<=32; i++)
        {
            float h = i%5 == 0 ? 0.09f : 0.042f;
            Box(_tank, new(i*0.2f, -0.03f-h/2, size.Z+0.145f), new(0.014f,h,0.008f),tick);
        }

        _beadMaterial.Shader = GD.Load<Shader>("res://Shaders/Particles.gdshader");
        var bead = new SphereMesh { Radius = root.Grid.Radius, Height = 2*root.Grid.Radius,
            RadialSegments = 10, Rings = 5, Material = _beadMaterial };
        Instances = new MultiMesh { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseCustomData = true, Mesh = bead, InstanceCount = root.Grid.Capacity, VisibleInstanceCount = root.Grid.Count,
            CustomAabb = new Aabb(Vector3.Zero, size).Grow(0.2f) };
        _beads.Multimesh = Instances;
        _tank.AddChild(_beads);
        float edge = 2 * ParticleSolver.CubeHalf;
        _surface.Shader = GD.Load<Shader>("res://Shaders/Cube.gdshader");
        _submergedEdges.Shader = GD.Load<Shader>("res://Shaders/SubmergedEdges.gdshader");
        var block = new BoxMesh { Size = Vector3.One * edge, Material = _surface };
        var bounds = new Aabb(Vector3.Zero, size + Vector3.Up*2).Grow(0.1f);
        _cube.Multimesh = BlockInstances(block, bounds, InitialBlockCapacity, 0, true);
        MultiMeshInstance3D Prop(StringName name, Mesh mesh) => new() { Visible = false, Name = name,
            Multimesh = BlockInstances(mesh, bounds, InitialBlockCapacity, 0, false) };
        // The instance buffers are indexed by BodyShape.
        _bodyMeshes = new[] { _cube, Prop("RubberDucks", LoadDuckMesh()), Prop("SwimRings", SwimRing.CreateMesh()),
            Prop("Pufferfish", Pufferfish.LoadMesh()), Prop("Starfish", OceanProps.LoadStarfish()),
            Prop("Coral", OceanProps.LoadCoral()), Prop("Sailboats", OceanProps.LoadSailboat()) };
        foreach (var instance in _bodyMeshes) _tank.AddChild(instance);
        _tank.AddChild(_placement);
        root.AddChild(_camera);
        Water.DepthOfField = Glass.DepthOfField = DepthOfField;
        _camera.Compositor = new Compositor { CompositorEffects = new() {
            new CameraDepthOfField(DepthOfField), new TankGlass(Glass), Water, Glass, DepthOfField
        } };
        _camera.Current = true;
        Aim();
    }

    private static Mesh LoadDuckMesh()
    {
        var asset = GD.Load<PackedScene>("res://Props/RubberDuck/rubber_duck_toy.glb").Instantiate();
        var mesh = asset.GetNode<MeshInstance3D>("rubber_duck_toy").Mesh;
        asset.Free();
        // Use the collision model's low centre of mass so the duck floats upright.
        var bounds = mesh.GetAabb();
        float scale = 2 * ParticleSolver.CubeHalf / bounds.Size.Z;
        using var surface = new SurfaceTool();
        surface.AppendFrom(mesh, 0, new Transform3D(Basis.Identity.Scaled(Vector3.One * scale),
            -bounds.GetCenter() * scale - DuckCollision.CenterOfMass));
        surface.SetMaterial(mesh.SurfaceGetMaterial(0));
        return surface.Commit();
    }

    private static MultiMesh BlockInstances(Mesh mesh, Aabb bounds, int capacity, int count, bool customData) =>
        new() { TransformFormat = MultiMesh.TransformFormatEnum.Transform3D,
            UseCustomData = customData, Mesh = mesh, InstanceCount = capacity,
            VisibleInstanceCount = count, CustomAabb = bounds };

    private static StandardMaterial3D Material(string color) =>
        new() { AlbedoColor = new Color(color), Roughness = 0.58f };
    private static void Box(Node3D parent, Vector3 position, Vector3 size, Material material) =>
        parent.AddChild(new MeshInstance3D { Position = position,
            Mesh = new BoxMesh { Size = size, Material = material } });
    private static WaterSurface.Spot ReadSpot(SpotLight3D? light, bool projected = false)
    {
        if (light is null || !GodotObject.IsInstanceValid(light) || !light.IsVisibleInTree() || light.LightEnergy == 0)
            return default;
        var transform = light.GlobalTransform;
        var origin = transform.Origin;
        var axis = -transform.Basis.Z.Normalized();
        var tint = light.LightColor.SrgbToLinear();
        var right = transform.Basis.X.Normalized();
        float uvScale = projected ? 0.5f / Mathf.Max(0.0001f, Mathf.Tan(Mathf.DegToRad(light.SpotAngle))) : 0;
        return new WaterSurface.Spot(
            new Vector4(origin.X, origin.Y, origin.Z, light.SpotRange),
            new Vector4(axis.X, axis.Y, axis.Z, Mathf.Cos(Mathf.DegToRad(light.SpotAngle))),
            new Vector4(tint.R, tint.G, tint.B, light.LightEnergy),
            new Vector4(light.SpotAttenuation, light.SpotAngleAttenuation, light.LightSpecular, 0),
            new Vector4(right.X, right.Y, right.Z, uvScale));
    }

    private void SyncSpotLights()
    {
        var projector = GodotObject.IsInstanceValid(_keyLight) && _keyLight!.ShadowEnabled ? _keyLight.LightProjector : null;
        var lights = (Key: ReadSpot(_keyLight, projector != null), Fill: ReadSpot(_topFill));
        if (_lastLights == lights && _lastProjector == projector) return;
        _lastLights = lights;
        _lastProjector = projector;
        Water.QueueSpotLights(lights.Key, lights.Fill, projector);
    }
    public void SetParticleColor(int channel, Vector2 range, GradientTexture1D ramp)
    {
        _beadMaterial.SetShaderParameter("field_channel", channel);
        _beadMaterial.SetShaderParameter("field_range", range);
        _beadMaterial.SetShaderParameter("color_ramp", ramp);
    }
    public void SetComparisonSplit(float split)
    {
        _beadMaterial.SetShaderParameter("comparison_split", split);
        _submergedEdges.SetShaderParameter("comparison_split", split);
        RenderingServer.CallOnRenderThread(Callable.From(() => Water.Split = DepthOfField.Split = split));
    }
    public void ShowSurface(bool surface, float? split)
    {
        bool particles = split.HasValue || !surface;
        SetComparisonSplit(split ?? (surface ? 0f : 1f));
        _beads.Visible = particles;
        // The directional light's shadow map is shared by both screen regions.
        _beads.CastShadow = split.HasValue ? GeometryInstance3D.ShadowCastingSetting.Off
            : GeometryInstance3D.ShadowCastingSetting.On;
        _surface.NextPass = particles ? _submergedEdges : null;
        Water.Enabled = split.HasValue || surface;
    }
    public void ClearBlocks()
    {
        foreach (var instance in _bodyMeshes) {
            instance.Multimesh.VisibleInstanceCount = 0;
            instance.Visible = false;
        }
    }

    public Rid[] BodyMeshRids() => Array.ConvertAll(_bodyMeshes, instance => instance.Multimesh.GetRid());

    public int AppendBlock(ParticleSolver solver, BodyShape shape = BodyShape.Cube)
    {
        int count = 0;
        foreach (var instance in _bodyMeshes) count += instance.Multimesh.VisibleInstanceCount;
        if (count == _cube.Multimesh.InstanceCount) {
            int capacity = checked(count * 2);
            var previous = new MultiMesh[_bodyMeshes.Length];
            for (int i=0; i<_bodyMeshes.Length; i++) {
                var mesh = previous[i] = _bodyMeshes[i].Multimesh;
                _bodyMeshes[i].Multimesh = BlockInstances(mesh.Mesh, mesh.CustomAabb, capacity,
                    mesh.VisibleInstanceCount, mesh.UseCustomData);
            }
            var meshes = BodyMeshRids();
            RenderingServer.CallOnRenderThread(Callable.From(() => {
                solver.ResizeBlocks(meshes, capacity);
                GC.KeepAlive(previous);
            }));
        }
        var target = _bodyMeshes[(int)shape];
        target.Visible = true;
        return target.Multimesh.VisibleInstanceCount++;
    }

    public void Preview(Vector3? point, TankTool tool = TankTool.None)
    {
        _placement.Visible = point.HasValue;
        if (point is Vector3 p) {
            var shape = tool.PlacementShape() ?? BodyShape.Cube;
            _placement.Mesh = tool switch {
                TankTool.Water => _waterPreview,
                TankTool.WaterEmitter => _nozzle,
                _ => _bodyMeshes[(int)shape].Multimesh.Mesh
            };
            bool colored = shape != BodyShape.Cube;
            _placement.MaterialOverride = colored ? null : _placementMaterial;
            _placement.Transparency = colored ? 0.45f : 0f;
            _placement.Basis = OceanProps.PlacementBasis(shape);
            _placement.Position = p;
        }
    }

    internal (Vector3 Origin, Vector3 Direction) RayAt(Vector2 pixel)
    {
        var worldToTank = _tank.GlobalTransform.Inverse();
        return (worldToTank * _camera.ProjectRayOrigin(pixel), worldToTank.Basis * _camera.ProjectRayNormal(pixel));
    }

    // Pick the midpoint of the cursor ray inside this tool's placement bounds.
    public Vector3? PlacementAt(Vector2 pixel, TankTool tool)
    {
        var (origin, direction) = RayAt(pixel);
        bool water = tool is TankTool.Water or TankTool.WaterEmitter;
        var margin = tool switch {
            TankTool.WaterEmitter => _root.Grid.EmitterMargin,
            TankTool.Water => Vector3.One * (ParticleSolver.BlobRadius + _root.Grid.Radius),
            _ => Vector3.One * ParticleSolver.CubeHalf
        };
        var shape = tool.PlacementShape() ?? BodyShape.Cube;
        var bounds = CompoundCollision.For(shape)?.Bounds ?? new Aabb(-margin, 2*margin);
        bounds = new Transform3D(OceanProps.PlacementBasis(shape), Vector3.Zero) * bounds;
        Vector3 lo = -bounds.Position;
        Vector3 hi = ParticleSolver.Tank - bounds.End + Vector3.Up * (water ? 0 : 1.6f);
        if (tool == TankTool.Duck) origin += DuckCollision.CenterOfMass;
        float enter = 0, exit = _camera.Far;
        for (int k=0; k<3; k++)
        {
            if (Mathf.Abs(direction[k]) < 1e-6f)
            {
                if (origin[k] < lo[k] || origin[k] > hi[k]) return null;
                continue;
            }
            float a = (lo[k]-origin[k])/direction[k], b = (hi[k]-origin[k])/direction[k];
            enter = Mathf.Max(enter,Mathf.Min(a,b)); exit = Mathf.Min(exit,Mathf.Max(a,b));
            if (enter > exit) return null;
        }
        return origin + direction*((enter+exit)*0.5f);
    }
    internal Transform3D TankTransform => _tank.GlobalTransform;

    internal bool RotateTank(Vector2 delta, bool spin)
    {
        const float radiansPerPixel = 0.006f;
        const float maxTilt = 75f * Mathf.Pi / 180f;
        Quaternion turn;
        if (spin) {
            turn = new Quaternion(Vector3.Up, -delta.X * radiansPerPixel);
        } else {
            var right = _camera.Basis.X;
            var towardsCamera = right.Cross(Vector3.Up);
            var axis = right * delta.Y - towardsCamera * delta.X;
            float angle = axis.Length() * radiansPerPixel;
            if (angle <= 1e-6f) return false;
            turn = new Quaternion(axis.Normalized(), Mathf.Min(angle, maxTilt));
        }
        var rotation = (turn * _tankRotation).Normalized();
        // Keep the open top facing upward so the existing tank can retain water and bodies.
        var up = rotation * Vector3.Up;
        float tilt = Vector3.Up.AngleTo(up);
        if (tilt > maxTilt) {
            var correction = new Quaternion(up.Cross(Vector3.Up).Normalized(), tilt - maxTilt);
            rotation = (correction * rotation).Normalized();
        }
        return SetTankRotation(rotation);
    }

    internal bool ResetTankRotation() => SetTankRotation(Quaternion.Identity);

    internal bool SetTankRotation(Quaternion rotation)
    {
        if (_tankRotation.IsEqualApprox(rotation)) return false;
        _tankRotation = rotation;
        var basis = new Basis(rotation);
        _tank.Transform = new Transform3D(basis, TankCenter - basis * TankCenter);
        return true;
    }

    public void Orbit(Vector2 delta)
    {
        _yaw -= delta.X * 0.006f;
        _pitch = Mathf.Clamp(_pitch + delta.Y * 0.006f, 0.08f, 1.4f);
        Aim();
    }
    public void Zoom(float amount) => _camera.Size = Mathf.Clamp(_camera.Size*amount, 3.9f, 15f);
    private void Aim()
    {
        var direction = new Vector3(Mathf.Sin(_yaw)*Mathf.Cos(_pitch), Mathf.Sin(_pitch),
            Mathf.Cos(_yaw)*Mathf.Cos(_pitch));
        _camera.Position = TankCenter + direction*11;
        _camera.LookAt(TankCenter);
    }
}
