using Godot;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using RD = Godot.RenderingDevice;

internal enum WaterStart { Dam, Basin, Drops }

internal readonly record struct ParticleGrid(int Level)
{
    public int Columns => 6*(Level+1);
    public int Layers => 10*(Level+1);
    public int Slices => 5*(Level+1);
    public int BasinColumns => 4*Slices;
    public int Count => Columns*Layers*Slices;
    public float Spacing => ParticleSolver.Tank.Z/Slices;
    public float Radius => Spacing*0.45625f;
    public float Support => Spacing*2;
}

internal sealed class ParticleSolver
{
    public ParticleGrid Grid { get; }
    private int Count => Grid.Count;
    private float Spacing => Grid.Spacing;
    private float Support => Grid.Support;
    public const float Dt = 1f / 90f;
    public static readonly Vector3 Tank = new(6.4f, 3.9f, 1.6f);
    public const float GateX = 1.92f;
    public const float CubeHalf = 0.43f;
    private const int DynamicsBytes = 12 * sizeof(float); // Angular state, water diagnostics and contact properties.
    private enum Pass { Predict, ClearGrid, BuildGrid, Density, Delta, Apply, Commit, Draw, MoveCube, ReactCube, CohesiveDelta, SeedPrediction }

    private readonly Vector3I _grid;
    private readonly List<Rid> _owned = new();
    private readonly byte[] _initial, _stillWater;
    private WaterSettings _settings;
    private BlockMaterial _activeMaterial;
    private readonly byte[][] _constants = new byte[Enum.GetValues<Pass>().Length][];
    private RD _rd = null!;
    private Rid _shader, _pipeline, _set, _state, _cubeInstance;
    private bool _cubeActive;
    internal Rid ParticleState => _state;
    internal ulong Revision { get; private set; }

    public ParticleSolver(WaterSettings settings)
    {
        _settings=settings;
        Grid=new ParticleGrid((int)settings[WaterSettings.Resolution]);
        _grid=(Vector3I)(Tank/Support).Ceil();
        _initial=MakeInitialState(Grid.Columns,Grid.Layers);
        _stillWater=MakeInitialState(Grid.BasinColumns,Count/(Grid.BasinColumns*Grid.Slices));
    }

    private byte[] MakeInitialState(int columns, int layers)
    {
        var data = new float[Count * 8];
        int n = 0;
        for (int y = 0; y < layers; y++)
        for (int z = 0; z < Grid.Slices; z++)
        for (int x = 0; x < columns; x++, n += 8)
        {
            data[n] = (x + 0.5f) * Spacing;
            data[n + 1] = (y + 0.5f) * Spacing;
            data[n + 2] = (z + 0.5f) * Spacing;
            data[n + 3] = 1;
        }
        return MemoryMarshal.AsBytes(data.AsSpan()).ToArray();
    }

    private byte[] MakeDropState()
    {
        // Transfer two compact clusters out of the top layer of the basin, preserving total water volume.
        var seed=(byte[])_stillWater.Clone();
        var values=MemoryMarshal.Cast<byte,float>(seed);
        const float dropRadius = 0.32f;
        int reach = Mathf.RoundToInt(dropRadius / Spacing);
        int topLayer = Grid.BasinColumns * Grid.Slices;
        int moved=0;
        for(int side=-1;side<=1;side+=2)
        for(int y=-reach;y<=reach;y++)
        for(int z=-reach;z<=reach;z++)
        for(int x=-reach;x<=reach;x++)
        {
            if(x*x+y*y+z*z>reach*reach) continue;
            // Coprime stride distributes the donor sites over the basin's top layer.
            int index=8*(Count-topLayer+(moved++ * (Grid.BasinColumns/2+1)) % topLayer);
            values[index]=Tank.X*0.5f+side*0.55f+x*Spacing;
            values[index+1]=3.28f+y*Spacing;
            values[index+2]=Tank.Z*0.5f+z*Spacing;
            values[index+4]=-side*0.80f;
        }
        return seed;
    }

    // Density of an interior particle on the initial lattice, in normalized Poly6 units.
    private float RestDensity()
    {
        int depth = Mathf.CeilToInt(Support / Spacing);
        float density = 0;
        for (int z = -depth; z <= depth; z++)
        for (int y = -depth; y <= depth; y++)
        for (int x = -depth; x <= depth; x++)
        {
            float t = Mathf.Max(0, 1 - (x*x + y*y + z*z) * Spacing*Spacing / (Support*Support));
            density += t*t*t;
        }
        return density;
    }

    // Every method below runs on the rendering thread of the main RenderingDevice.
    public void Initialize(RDShaderSpirV spirv, Rid multiMesh, Rid cubeMesh)
    {
        _rd = RenderingServer.GetRenderingDevice() ??
            throw new InvalidOperationException("需要支持计算着色器的 Forward+ 渲染设备。");
        if (!string.IsNullOrEmpty(spirv.CompileErrorCompute))
            throw new InvalidOperationException(spirv.CompileErrorCompute);
        _shader = Own(_rd.ShaderCreateFromSpirV(spirv, "Particle PBF"));
        _pipeline = Own(_rd.ComputePipelineCreate(_shader));
        _state = Own(_rd.StorageBufferCreate((uint)(_initial.Length + DynamicsBytes)));
        Rid Buffer(int bytes) => Own(_rd.StorageBufferCreate((uint)bytes));
        var transforms = RenderingServer.MultimeshGetBufferRdRid(multiMesh);
        _cubeInstance = RenderingServer.MultimeshGetBufferRdRid(cubeMesh);
        if (!transforms.IsValid || !_cubeInstance.IsValid) throw new InvalidOperationException("无法取得 MultiMesh 变换缓冲区。");
        Rid[] resources = { _state, Buffer(Count*16), Buffer(Count*4), Buffer(Count*32),
            Buffer(_grid.X*_grid.Y*_grid.Z*4), Buffer(Count*4), transforms, _cubeInstance };
        var uniforms = new Godot.Collections.Array<RDUniform>();
        for (int i = 0; i < resources.Length; i++)
        {
            var uniform = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = i };
            uniform.AddId(resources[i]);
            uniforms.Add(uniform);
        }
        _set = Own(_rd.UniformSetCreate(uniforms, _shader, 0));
        ApplySettings(_settings);
        Reset();
    }

    public void ApplySettings(WaterSettings settings)
    {
        _settings=settings;
        float invRest = 1f / RestDensity();
        for (int pass = 0; pass < _constants.Length; pass++)
        {
            uint U(float f) => BitConverter.SingleToUInt32Bits(f);
            uint[] words = { (uint)_grid.X, (uint)_grid.Y, (uint)_grid.Z, (uint)Count,
                U(Tank.X), U(Tank.Y), U(Tank.Z), U(Grid.Radius), U(Support), U(invRest), U(Dt),
                U(Spacing), (uint)pass, 0, 0, 0,
                U(settings[WaterSettings.Viscosity]), U(settings[WaterSettings.Cohesion]),
                U(settings[WaterSettings.GlassAdhesion]), U(settings[WaterSettings.GlassDrag]),
                U(settings[WaterSettings.Gravity]), U(MathF.Exp(-Dt*settings[WaterSettings.Damping])),
                U(settings[WaterSettings.Repulsion]), U(settings[WaterSettings.Relaxation]),
                U(settings[WaterSettings.BlockLinearDrag]), U(settings[WaterSettings.BlockQuadraticDrag]),
                U(settings[WaterSettings.BlockSpinDrag]), 0 };
            _constants[pass] = MemoryMarshal.AsBytes(words.AsSpan()).ToArray();
        }
        if (_cubeActive) UpdateMaterial();
    }

    private Rid Own(Rid rid)
    {
        if (!rid.IsValid) throw new InvalidOperationException("无法创建 GPU 资源。");
        _owned.Add(rid);
        return rid;
    }

    public void Reset(WaterStart start=WaterStart.Dam)
    {
        _cubeActive = false;
        _rd.BufferClear(_cubeInstance, 0, 16 * sizeof(float));
        _rd.BufferClear(_state, 0, DynamicsBytes);
        var seed = start switch { WaterStart.Basin => _stillWater, WaterStart.Drops => MakeDropState(), _ => _initial };
        _rd.BufferUpdate(_state, DynamicsBytes, (uint)seed.Length, seed);
        Advance(0);
    }

    public void Throw(Vector2 target, BlockMaterial kind)
    {
        // One 3D MultiMesh transform plus INSTANCE_CUSTOM (velocity.xyz, half extent).
        float vx = target.X <= Tank.X/2 ? 1.45f : -1.45f;
        var orientation = Basis.FromEuler(new Vector3(-0.14f,0.20f,-0.24f));
        var extents = (orientation.X.Abs()+orientation.Y.Abs()+orientation.Z.Abs()) * CubeHalf;
        float x = Mathf.Clamp(target.X - 0.42f*vx, extents.X, Tank.X-extents.X);
        float z = Mathf.Clamp(target.Y, extents.Z, Tank.Z-extents.Z);
        float[] instance = {
            orientation.X.X,orientation.Y.X,orientation.Z.X,x,
            orientation.X.Y,orientation.Y.Y,orientation.Z.Y,Tank.Y+extents.Y+0.04f,
            orientation.X.Z,orientation.Y.Z,orientation.Z.Z,z, vx,-2.0f,0,CubeHalf };
        _activeMaterial=kind;
        float[] dynamics = { -0.7f,0.85f,-2.0f,0, 0,0,0,0, 0,0,0,0 };
        _rd.BufferUpdate(_state, 0, DynamicsBytes, MemoryMarshal.AsBytes(dynamics.AsSpan()));
        _rd.BufferUpdate(_cubeInstance, 0, 16 * sizeof(float), MemoryMarshal.AsBytes(instance.AsSpan()));
        _cubeActive = true;
        UpdateMaterial();
    }

    private void UpdateMaterial()
    {
        int id=(int)_activeMaterial;
        Span<float> density=stackalloc float[]{_settings[WaterSettings.MaterialDensity[id]]};
        Span<float> contact=stackalloc float[]{_settings[WaterSettings.MaterialFriction[id]],_settings[WaterSettings.MaterialBounce[id]]};
        _rd.BufferUpdate(_state,12,4,MemoryMarshal.AsBytes(density));
        _rd.BufferUpdate(_state,32,8,MemoryMarshal.AsBytes(contact));
    }

    public void Advance(int steps)
    {
        long list = _rd.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(list, _pipeline);
        _rd.ComputeListBindUniformSet(list, _set, 0);
        if (steps == 0)
        {
            // A restored snapshot also needs a density estimate while the clock is stopped.
            Dispatch(list, Pass.SeedPrediction);
            Dispatch(list, Pass.ClearGrid);
            Dispatch(list, Pass.BuildGrid);
            Dispatch(list, Pass.Density);
        }
        for (int s = 0; s < steps; s++)
        {
            if (_cubeActive) Dispatch(list, Pass.MoveCube);
            Dispatch(list, Pass.Predict);
            for (int iteration = 0; iteration < (int)_settings[WaterSettings.Iterations]; iteration++)
            {
                Dispatch(list, Pass.ClearGrid);
                Dispatch(list, Pass.BuildGrid);
                Dispatch(list, Pass.Density);
                Dispatch(list, iteration == 0 ? Pass.CohesiveDelta : Pass.Delta);
                Dispatch(list, Pass.Apply);
            }
            Dispatch(list, Pass.Commit);
            if (_cubeActive) Dispatch(list, Pass.ReactCube);
        }
        Dispatch(list, Pass.Draw);
        _rd.ComputeListEnd();
        Revision++;
    }

    private void Dispatch(long list, Pass pass)
    {
        var args = _constants[(int)pass];
        int items = pass switch {
            Pass.ClearGrid => _grid.X * _grid.Y * _grid.Z,
            Pass.MoveCube or Pass.ReactCube => 64,
            _ => Count
        };
        _rd.ComputeListSetPushConstant(list, args, (uint)args.Length);
        _rd.ComputeListDispatch(list, (uint)((items + 63) / 64), 1, 1);
        if (pass != Pass.Draw) _rd.ComputeListAddBarrier(list);
    }

    // Diagnostic path only. The interactive simulation keeps particle data on the GPU.
    public float[] Snapshot() => MemoryMarshal.Cast<byte, float>(_rd.BufferGetData(_state, DynamicsBytes, (uint)_initial.Length)).ToArray();
    public float[] CubeSnapshot() => MemoryMarshal.Cast<byte, float>(_rd.BufferGetData(_cubeInstance, 0, 64)).ToArray();
    public float[] DynamicsSnapshot() => MemoryMarshal.Cast<byte, float>(_rd.BufferGetData(_state, 0, DynamicsBytes)).ToArray();
    public void RestoreWaterForCheck(float[] water)
    {
        _rd.BufferUpdate(_state, DynamicsBytes, (uint)_initial.Length, MemoryMarshal.AsBytes(water.AsSpan()));
        Advance(0);
    }

    public void Release()
    {
        for (int i = _owned.Count - 1; i >= 0; i--) _rd.FreeRid(_owned[i]);
        _owned.Clear();
    }
}
