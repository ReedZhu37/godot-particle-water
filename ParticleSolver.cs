using Godot;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using RD = Godot.RenderingDevice;

internal enum WaterStart { Fall, Basin, Drops, WallDrops }

internal readonly record struct WaterStir(Vector3 Origin, Vector3 Direction, Vector3 Acceleration);
internal readonly record struct BodyWaterContact(BodyShape Shape, float Immersion, float Speed);

internal readonly record struct ParticleGrid(int Level, int SampleCount = 0, float SampleSpacing = 0)
{
    public int BasinLayers => 3*(Level+1);
    public int Slices => 20*(Level+1);
    public int BasinColumns => Slices;
    public int Count => SampleCount>0 ? SampleCount : BasinColumns*BasinLayers*Slices;
    // Room for one full tank at rest density. Compute passes visit only live particles.
    public int Capacity => SampleCount>0 ? SampleCount : BasinColumns*Slices*Slices;
    public float Spacing => SampleSpacing>0 ? SampleSpacing : ParticleSolver.Tank.Z/Slices;
    public float Radius => Spacing*0.45625f;
    public float Support => Spacing*2;
    public Vector3 EmitterMargin => new(ParticleSolver.EmitterRadius + Radius, Radius,
        ParticleSolver.EmitterRadius + Radius);
}

internal sealed class ParticleSolver
{
    public ParticleGrid Grid { get; }
    public int Count { get; private set; }
    private float Spacing => Grid.Spacing;
    private float Support => Grid.Support;
    public const float Dt = 1f / 90f;
    public static readonly Vector3 Tank = DensityStudy.Enabled
        ? new Vector3(6.4f, 1.92f, 1.28f) : Vector3.One*6.4f;
    public const float BlobRadius = 0.56f;
    internal const float EmitterRadius = 0.23f;
    private const float EmitterSpeed = 3f;
    public const float CubeHalf = 0.43f;
    internal const float StirRadius = 0.65f;
    private const uint StirOffset = 64;
    private const uint GravityDirectionOffset = StirOffset + 48;
    private const int BodyHeaderBytes = 7 * 16; // Transform, velocity/size, spin/density, hydro, and contact/material.
    private const int BodyBytes = BodyHeaderBytes + (3 + 2 * CompoundCollision.MaxBoxes) * 16;
    // One partial per workgroup and block. The shader stores 4 x 40 height bins and two vec4 sums.
    private const int MaxGroupsPerBlock = 128;
    private const int BlockPartialBytes = 4 * 40 * sizeof(uint) + 2 * 16;
    private int BlockGroups => Math.Min(MaxGroupsPerBlock, (Count + 63) / 64);
    private enum Pass
    {
        Predict, ClearGrid, BuildGrid, Density, Delta, Apply, Commit, Draw, MoveCube, ReactCube,
        CohesiveDelta, SeedPrediction, PickCube, RawNormals, SmoothNormals, CapillaryForce,
        CollideBlocks, DrawBlocks, CountCells, AllocateCells, GatherParticles, SampleBlockWater,
        SumBlockContacts, SphProperties, DivergenceError, CompressionError, SphVelocity,
        CopyVelocity, ExternalVelocity, Advect, EosPressure, EosVelocity
    }
    private enum GridPass { Clear, Scatter, Normalize, Divergence, Pressure, Project, Extend, Gather }
    private RDShaderSpirV? _apicCode;
    private Rid _apicPipeline, _apicSet, _apicAffine, _apicNodes;
    private readonly int _pbfSubsteps;
    private int _substeps = 1;
    private uint AffineBytes => (uint)Grid.Capacity * 48;
    private int ApicNodes => (_grid.X+1) * (_grid.Y+1) * (_grid.Z+1);
    private uint ApicGridBytes => (uint)ApicNodes * 80;

    private readonly Vector3I _grid;
    private readonly List<Rid> _owned = new();
    private readonly byte[] _initial, _stillWater, _wallDrops;
    private readonly Vector2[] _emitterSites;
    private readonly float[] _emitterParticles;
    private readonly int[] _emitterIds;
    private double _distanceToNextLayer;
    private WaterSettings _settings;
    private readonly List<(BlockMaterial Material, BodyShape Shape)> _bodyProperties = new();
    private readonly byte[][] _constants = new byte[Enum.GetValues<Pass>().Length][];
    private RD _rd = null!;
    private Rid _shader, _pipeline, _set, _state, _bodies, _contacts, _grab, _blockPartials;
    private bool _stirActive;
    private Rid[] _resources = null!;
    // The public snapshot keeps insertion order. The working state groups nearby particles
    // so neighboring GPU lanes can reuse the same cells during solver and surface passes.
    private Rid _workingState, _particleIds, _sortCells;
    private int _sortCellCount, _stepsSinceSort;
    private const int SortInterval = 12;
    internal Rid ParticleState => _workingState;
    internal Rid ParticleIds => _particleIds;
    internal bool HasBlocks => _bodyProperties.Count > 0;
    internal Rid EntryWater { get; private set; }
    internal ulong Revision { get; private set; }

    public ParticleSolver(WaterSettings settings, float[]? verificationSeed=null, float sampleSpacing=0, int pbfSubsteps=1)
    {
        _pbfSubsteps=pbfSubsteps;
        _settings=settings;
        Grid=new ParticleGrid((int)settings[WaterSettings.Resolution],verificationSeed?.Length/8 ?? 0,sampleSpacing);
        _emitterSites = MakeEmitterDisk();
        _emitterParticles = new float[_emitterSites.Length * 8];
        _emitterIds = new int[_emitterSites.Length];
        Count=Grid.Count;
        _grid=(Vector3I)(Tank/Support).Ceil();
        _initial=verificationSeed==null ? MakeFallingState()
            : MemoryMarshal.AsBytes(verificationSeed.AsSpan()).ToArray();
        _stillWater=verificationSeed==null ? MakeBasinState() : _initial;
        _wallDrops=MakeWallDropState();
    }

    private byte[] MakeFallingState()
    {
        // Fill the sphere from a regular lattice to keep exactly the same water volume as the basin.
        int reach = Mathf.CeilToInt(MathF.Cbrt(3f*Count/(4f*MathF.PI))) + 1;
        int limit = reach*reach;
        var sites = new List<(Vector3I Point, int DistanceSquared)>(Count);
        for (int y=-reach; y<=reach; y++)
        for (int z=-reach; z<=reach; z++)
        for (int x=-reach; x<=reach; x++) {
            int distance = x*x + y*y + z*z;
            if (distance<=limit) sites.Add((new Vector3I(x,y,z),distance));
        }
        sites.Sort((a,b) => a.DistanceSquared.CompareTo(b.DistanceSquared));
        var center = new Vector3(2.75f,4.22f,3.2f);
        var data = new float[Count*8];
        for (int i=0; i<Count; i++) {
            Vector3 p = center+(Vector3)sites[i].Point*Spacing;
            int n = i*8;
            data[n] = p.X;
            data[n+1] = p.Y;
            data[n+2] = p.Z;
            data[n+3] = 1;
        }
        return MemoryMarshal.AsBytes(data.AsSpan()).ToArray();
    }

    private byte[] MakeBasinState()
    {
        var data = new float[Count * 8];
        int n = 0;
        for (int y = 0; y < Grid.BasinLayers; y++)
        for (int z = 0; z < Grid.Slices; z++)
        for (int x = 0; x < Grid.BasinColumns; x++, n += 8)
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
            int index=8*(Grid.Count-topLayer+(moved++ * (Grid.BasinColumns/2+1)) % topLayer);
            values[index]=Tank.X*0.5f+side*0.55f+x*Spacing;
            values[index+1]=3.28f+y*Spacing;
            values[index+2]=Tank.Z*0.5f+z*Spacing;
            values[index+4]=-side*0.80f;
        }
        return seed;
    }

    private byte[] MakeWallDropState()
    {
        var samples = new List<float>();
        // Keep two beads at equal height. Only the right bead receives a descending drop.
        const float fedX = 3.8f, beadY = 3.1f;
        void Add(float x, float y, float z, float verticalSpeed = 0) =>
            samples.AddRange(new[] { x, y, z, 1f, 0f, verticalSpeed, 0f, 0f });

        Add(2.4f, beadY, Grid.Radius);
        Add(fedX, beadY, Grid.Radius);
        Add(4.8f, beadY, 0.8f); // Free-fall control clear of the pane.
        for (int depth = 0; depth <= 2; depth++)
        for (int y = -2; y <= 2; y++)
        for (int x = -2; x <= 2; x++)
        {
            if (x*x+y*y+depth*depth>5) continue;
            Add(fedX+x*Spacing, beadY+1.4f+y*Spacing, Grid.Radius+depth*Spacing, -2f);
        }
        return MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(samples)).ToArray();
    }

    internal int StartCount(WaterStart start) => start == WaterStart.WallDrops ? _wallDrops.Length / 32 : Grid.Count;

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
    public void Initialize(RDShaderSpirV spirv, Rid multiMesh, Rid[] bodyMeshes, RDShaderSpirV? apicCode)
    {
        _rd = RenderingServer.GetRenderingDevice() ??
            throw new InvalidOperationException("需要支持计算着色器的 Forward+ 渲染设备。");
        if (!string.IsNullOrEmpty(spirv.CompileErrorCompute))
            throw new InvalidOperationException(spirv.CompileErrorCompute);
        _apicCode = apicCode;
        _shader = Own(_rd.ShaderCreateFromSpirV(spirv, "Particle fluid"));
        _pipeline = Own(_rd.ComputePipelineCreate(_shader));
        int capacity=Grid.Capacity;
        _state = Own(_rd.StorageBufferCreate((uint)capacity*32));
        Rid Buffer(int bytes) => Own(_rd.StorageBufferCreate((uint)bytes));
        var transforms = RenderingServer.MultimeshGetBufferRdRid(multiMesh);
        _grab = Buffer((int)GravityDirectionOffset + 16);
        SetGravityDirection(Vector3.Down);
        _workingState = Buffer(capacity * 32);
        EntryWater = Buffer(capacity * 32);
        _particleIds = Buffer(capacity * 4);
        var sortGrid = (_grid + Vector3I.One) / 2;
        _sortCellCount = sortGrid.X * sortGrid.Y * sortGrid.Z;
        _sortCells = Buffer((_sortCellCount + 1) * 4);
        _resources = new Rid[] { _workingState, Buffer(capacity*16), Buffer(capacity*4), Buffer(capacity*16),
            Buffer(_grid.X*_grid.Y*_grid.Z*4), Buffer(capacity*4), transforms, default, _grab, Buffer(capacity*48),
            default, default, _state, _particleIds, _sortCells, default, default, EntryWater,
            default, default, default, default, default };
        ResizeBlocks(bodyMeshes,TankView.InitialBlockCapacity);
        ApplySettings(_settings);
        Reset();
    }

    public void ResizeBlocks(Rid[] bodyMeshes, int capacity)
    {
        ReadOnlySpan<int> meshBindings = stackalloc int[] { 7, 16, 18, 19, 20, 21, 22 };
        for (int i=0; i<bodyMeshes.Length; i++) {
            var buffer = RenderingServer.MultimeshGetBufferRdRid(bodyMeshes[i]);
            if (!buffer.IsValid) throw new InvalidOperationException("无法取得物体实例缓冲区。");
            _resources[meshBindings[i]] = buffer;
        }
        var bodies = Own(_rd.StorageBufferCreate(checked((uint)capacity * BodyBytes)));
        var contacts = Own(_rd.StorageBufferCreate(checked((uint)capacity * (uint)Grid.Capacity * 16)));
        var partials = Own(_rd.StorageBufferCreate(checked((uint)capacity * MaxGroupsPerBlock * BlockPartialBytes)));
        if (_bodies.IsValid) {
            _rd.BufferCopy(_bodies,bodies,0,0,(uint)(_bodyProperties.Count * BodyBytes));
            FreeOwned(_set);
            FreeOwned(_bodies);
            FreeOwned(_contacts);
            FreeOwned(_blockPartials);
        }
        _resources[10] = _bodies = bodies;
        _resources[11] = _contacts = contacts;
        _resources[15] = _blockPartials = partials;
        var uniforms = new Godot.Collections.Array<RDUniform>();
        for (int i = 0; i < _resources.Length; i++)
        {
            var uniform = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = i };
            uniform.AddId(_resources[i]);
            uniforms.Add(uniform);
        }
        _set = Own(_rd.UniformSetCreate(uniforms, _shader, 0));
    }

    public void ApplySettings(WaterSettings settings)
    {
        if (settings.Method == WaterSolver.Apic && !_apicPipeline.IsValid) InitializeApic();
        _settings=settings;
        float invRest = 1f / RestDensity();
        // Leave room for gravity-driven flow in the acoustic CFL budget.
        float soundSpeed = settings[WaterSettings.WcSoundSpeed];
        float speed = MathF.Sqrt(2 * settings[WaterSettings.Gravity] * Tank.Y) + 3;
        _substeps = settings.Method == WaterSolver.Wcsph
            ? Mathf.CeilToInt(Dt * (soundSpeed + speed) / (0.25f * Support))
            : settings.Method == WaterSolver.Pbf ? _pbfSubsteps : 1;
        float dt = Dt / _substeps;
        for (int pass = 0; pass < _constants.Length; pass++)
        {
            uint U(float f) => BitConverter.SingleToUInt32Bits(f);
            uint[] words = { (uint)_grid.X, (uint)_grid.Y, (uint)_grid.Z, (uint)Count,
                U(Tank.X), U(Tank.Y), U(Tank.Z), U(Grid.Radius), U(Support), U(invRest), U(dt),
                U(Spacing), (uint)pass, (uint)_bodyProperties.Count, (uint)BlockGroups, U(settings[WaterSettings.GlassFriction]),
                U(settings[WaterSettings.Viscosity]), U(settings[WaterSettings.Cohesion]),
                U(settings[WaterSettings.GlassAdhesion]), U(settings[WaterSettings.GlassDrag]),
                U(settings[WaterSettings.Gravity]), U(MathF.Exp(-dt*settings[WaterSettings.Damping])),
                U(settings[WaterSettings.Repulsion]), U(settings[WaterSettings.Relaxation]),
                U(settings[WaterSettings.BlockLinearDrag]), U(settings[WaterSettings.BlockQuadraticDrag]),
                U(settings[WaterSettings.BlockSpinDrag]), U(soundSpeed * soundSpeed),
                U(settings[WaterSettings.SurfaceTension]), U(Mathf.DegToRad(settings[WaterSettings.ContactAngle])),
                U(Mathf.DegToRad(SolidExtensionAngle(settings[WaterSettings.ContactAngle]))), U(5*Spacing) };
            _constants[pass] = MemoryMarshal.AsBytes(words.AsSpan()).ToArray();
        }
        for (int i=0; i<_bodyProperties.Count; i++) UpdateMaterial(i);
    }

    // Blank et al., table 3. Linear interpolation for intermediate wetting angles.
    private static float SolidExtensionAngle(float angle)
    {
        ReadOnlySpan<float> solid=stackalloc float[]{15,32,50,65,85,105};
        if(angle>=90) return solid[^1];
        float bin=(angle-15)/15;
        int lo=(int)bin;
        return Mathf.Lerp(solid[lo],solid[lo+1],bin-lo);
    }

    private Rid Own(Rid rid)
    {
        if (!rid.IsValid) throw new InvalidOperationException("无法创建 GPU 资源。");
        _owned.Add(rid);
        return rid;
    }

    public void Reset(WaterStart start=WaterStart.Fall)
    {
        _distanceToNextLayer = 0;
        _rd.BufferClear(EntryWater, 0, (uint)Grid.Capacity * 32);
        SetCount(StartCount(start));
        _bodyProperties.Clear();
        UpdateBodyCount();
        ReleaseGrab();
        _rd.BufferClear(_grab,StirOffset,48);
        ResetApic();
        _stirActive = false;
        var seed = start switch {
            WaterStart.Basin => _stillWater, WaterStart.Drops => MakeDropState(), WaterStart.WallDrops => _wallDrops,
            _ => _initial
        };
        _rd.BufferUpdate(_state, 0, (uint)seed.Length, seed);
        Advance(0);
    }

    private void SetCount(int count)
    {
        Count=count;
        foreach(var constants in _constants) {
            BitConverter.TryWriteBytes(constants.AsSpan(3*sizeof(uint)),(uint)count);
            BitConverter.TryWriteBytes(constants.AsSpan(14*sizeof(uint)),(uint)BlockGroups);
        }
    }

    // Read positions only on a placement click, so a paused or rapidly repeated click
    // cannot inject coincident particles into existing water or a solid block.
    public (int Count,string Error) AddWater(Vector3 center)
    {
        float clearance=BlobRadius+Grid.Radius;
        Vector3 margin=Vector3.One*clearance;
        if(!center.IsFinite() || center!=center.Clamp(margin,Tank-margin)) return (Count,"请在水槽内放置水团");
        var state=MemoryMarshal.Cast<byte,float>(_rd.BufferGetData(_state,0,(uint)Count*32));
        for(int i=0;i<state.Length;i+=8) {
            var p=new Vector3(state[i],state[i+1],state[i+2]);
            if(p.DistanceSquaredTo(center)<clearance*clearance) return (Count,"这里已有水，请选择水面上方的空处");
        }
        for(int i=0;i<_bodyProperties.Count;i++) {
            var b=CubeSnapshot(i);
            var basis=new Basis(b[0],b[1],b[2],b[4],b[5],b[6],b[8],b[9],b[10]);
            var local=basis.Transposed()*(center-new Vector3(b[3],b[7],b[11]));
            var collision = CompoundCollision.For(_bodyProperties[i].Shape);
            bool overlaps = collision != null ? collision.OverlapsSphere(local,clearance)
                : (local.Abs()-Vector3.One*CubeHalf).Max(Vector3.Zero).LengthSquared()<clearance*clearance;
            if(overlaps)
                return (Count,"这里已有物体，请选择空处");
        }
        int reach=Mathf.CeilToInt(BlobRadius/Spacing);
        int width=2*reach+1;
        var particles=new float[width*width*width*8];
        int used=0;
        for(int y=-reach;y<=reach;y++)
        for(int z=-reach;z<=reach;z++)
        for(int x=-reach;x<=reach;x++) {
            Vector3 offset=new Vector3(x,y,z)*Spacing;
            if(offset.LengthSquared()>BlobRadius*BlobRadius) continue;
            Vector3 p=center+offset;
            particles[used]=p.X; particles[used+1]=p.Y; particles[used+2]=p.Z;
            particles[used+3]=1;
            used+=8;
        }
        int next=Count+used/8;
        if(next>Grid.Capacity) return (Count,"水量已达到水槽容量");
        var bytes=MemoryMarshal.AsBytes(particles.AsSpan(0,used));
        _rd.BufferUpdate(_state,(uint)Count*32,(uint)bytes.Length,bytes);
        SetCount(next);
        Advance(0);
        return (Count,"");
    }

    private Vector2[] MakeEmitterDisk()
    {
        var sites = new List<Vector2>();
        int reach = Mathf.FloorToInt(EmitterRadius / Spacing);
        for (int z = -reach; z <= reach; z++)
        for (int x = -reach; x <= reach; x++) {
            var offset = new Vector2(x, z) * Spacing;
            if (offset.LengthSquared() <= EmitterRadius * EmitterRadius) sites.Add(offset);
        }
        return sites.ToArray();
    }

    private void EmitLayer(Vector3 nozzle, bool sorting)
    {
        int added = Math.Min(_emitterSites.Length, Grid.Capacity - Count);
        // The leading disk may have travelled a fraction of a step before this batch.
        // Keep it inside the floor even when the cursor is aimed at the very bottom.
        float height = Mathf.Max(Grid.Radius, nozzle.Y + (float)_distanceToNextLayer);
        for (int i = 0; i < added; i++) {
            int n = i * 8;
            _emitterParticles[n] = nozzle.X + _emitterSites[i].X;
            _emitterParticles[n + 1] = height;
            _emitterParticles[n + 2] = nozzle.Z + _emitterSites[i].Y;
            _emitterParticles[n + 3] = 1;
            _emitterParticles[n + 5] = -EmitterSpeed;
            _emitterIds[i] = Count + i;
        }
        // A sort reads canonical insertion order. Between sorts, the unused tail of
        // working memory can accept these same new IDs without moving existing water.
        var state = MemoryMarshal.AsBytes(_emitterParticles.AsSpan(0, added * 8));
        _rd.BufferUpdate(sorting ? _state : _workingState, (uint)Count * 32, (uint)state.Length, state);
        if (!sorting) {
            var ids = MemoryMarshal.AsBytes(_emitterIds.AsSpan(0, added));
            _rd.BufferUpdate(_particleIds, (uint)Count * 4, (uint)ids.Length, ids);
        }
        SetCount(Count + added);
    }

    public void Throw(Vector2 target, BlockMaterial kind, int renderSlot)
    {
        float vx = target.X <= Tank.X/2 ? 1.45f : -1.45f;
        var orientation = Basis.FromEuler(new Vector3(-0.14f,0.20f,-0.24f));
        var extents = (orientation.X.Abs()+orientation.Y.Abs()+orientation.Z.Abs()) * CubeHalf;
        float x = Mathf.Clamp(target.X - 0.42f*vx, extents.X, Tank.X-extents.X);
        float z = Mathf.Clamp(target.Y, extents.Z, Tank.Z-extents.Z);
        SpawnBody(new Vector3(x, Tank.Y+extents.Y+0.04f, z), orientation,
            new Vector3(vx,-2,0), new Vector3(-0.7f,0.85f,-2), kind, BodyShape.Cube, renderSlot);
    }

    public void PlaceBody(Vector3 center, BlockMaterial kind, BodyShape shape, int renderSlot) =>
        SpawnBody(center, OceanProps.PlacementBasis(shape), Vector3.Zero, Vector3.Zero, kind, shape, renderSlot);

    private void SpawnBody(Vector3 center, Basis orientation, Vector3 velocity, Vector3 spin, BlockMaterial kind, BodyShape shape, int renderSlot)
    {
        int index = _bodyProperties.Count;
        Span<float> body = stackalloc float[BodyBytes / sizeof(float)];
        body.Clear();
        ReadOnlySpan<float> header = stackalloc float[] {
            orientation.X.X,orientation.Y.X,orientation.Z.X,center.X,
            orientation.X.Y,orientation.Y.Y,orientation.Z.Y,center.Y,
            orientation.X.Z,orientation.Y.Z,orientation.Z.Z,center.Z, velocity.X,velocity.Y,velocity.Z,CubeHalf,
            spin.X,spin.Y,spin.Z,0, 0,0,0,0, 0,0,(int)kind,renderSlot };
        header.CopyTo(body);
        var collision = body[(BodyHeaderBytes / sizeof(float))..];
        CompoundCollision.For(shape)?.Write(collision);
        collision[11] = (int)shape;
        _rd.BufferUpdate(_bodies,(uint)(index*BodyBytes),BodyBytes,MemoryMarshal.AsBytes(body));
        _bodyProperties.Add((kind,shape));
        UpdateBodyCount();
        UpdateMaterial(index);
        RunPass(Pass.DrawBlocks);
    }

    private void UpdateBodyCount()
    {
        foreach (var constants in _constants)
            BitConverter.TryWriteBytes(constants.AsSpan(13 * sizeof(uint)), (uint)_bodyProperties.Count);
    }

    public void SetGrabRay(Vector3 origin, Vector3 direction, bool pick)
    {
        Span<float> ray = stackalloc float[] { origin.X,origin.Y,origin.Z,0, direction.X,direction.Y,direction.Z,0 };
        _rd.BufferUpdate(_grab,0,32,MemoryMarshal.AsBytes(ray));
        if (pick) RunPass(Pass.PickCube);
    }

    private void RunPass(Pass pass)
    {
        long list = _rd.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(list,_pipeline);
        _rd.ComputeListBindUniformSet(list,_set,0);
        Dispatch(list,pass);
        _rd.ComputeListEnd();
    }

    public void ReleaseGrab() => _rd.BufferClear(_grab,32,32);

    public void SetGravityDirection(Vector3 direction)
    {
        Span<float> values = stackalloc float[] { direction.X, direction.Y, direction.Z, 0 };
        _rd.BufferUpdate(_grab, GravityDirectionOffset, 16, MemoryMarshal.AsBytes(values));
    }

    private void UpdateMaterial(int index)
    {
        var (material, shape) = _bodyProperties[index];
        int id=(int)material;
        // Sea-floor props sink in water. The sailboat uses the configured pine density.
        float bodyDensity = shape switch {
            BodyShape.Starfish => 1.3f,
            BodyShape.Coral => 2.0f,
            _ => _settings[WaterSettings.MaterialDensity[id]]
        };
        Span<float> density=stackalloc float[]{bodyDensity};
        Span<float> contact=stackalloc float[]{_settings[WaterSettings.MaterialFriction[id]],_settings[WaterSettings.MaterialBounce[id]]};
        uint offset = (uint)(index * BodyBytes);
        _rd.BufferUpdate(_bodies,offset+76,4,MemoryMarshal.AsBytes(density));
        _rd.BufferUpdate(_bodies,offset+96,8,MemoryMarshal.AsBytes(contact));
    }

    private void UpdateStir(WaterStir stir)
    {
        bool active = stir.Acceleration != Vector3.Zero;
        if (active) {
            Span<float> brush = stackalloc float[] {
                stir.Origin.X, stir.Origin.Y, stir.Origin.Z, StirRadius,
                stir.Direction.X, stir.Direction.Y, stir.Direction.Z, 0,
                stir.Acceleration.X, stir.Acceleration.Y, stir.Acceleration.Z, 0
            };
            _rd.BufferUpdate(_grab,StirOffset,48,MemoryMarshal.AsBytes(brush));
        } else if (_stirActive) {
            _rd.BufferClear(_grab,StirOffset,48);
        }
        _stirActive = active;
    }

    public void Advance(int steps, WaterStir stir = default, Vector3? emitter = null)
    {
        UpdateStir(stir);
        if (emitter is Vector3 point) {
            emitter = point.IsFinite() && point == point.Clamp(Vector3.Zero, Tank)
                ? point.Clamp(Grid.EmitterMargin, Tank - Grid.EmitterMargin) : null;
        }
        if (steps > 0 && !emitter.HasValue) _distanceToNextLayer = 0;
        const double travelPerStep = (double)EmitterSpeed * Dt;
        // Verification and replay can submit more steps than a live frame.
        do
        {
            bool sort = steps == 0 || _stepsSinceSort == SortInterval;
            if (sort) _stepsSinceSort = 0;
            int batch = Math.Min(steps, SortInterval - _stepsSinceSort);
            if (steps > 0 && emitter is Vector3 nozzle && Count < Grid.Capacity) {
                while (_distanceToNextLayer <= 0 && Count < Grid.Capacity) {
                    EmitLayer(nozzle, sort);
                    _distanceToNextLayer += Spacing;
                }
                // Split a multi-step frame exactly where a new disk of water emerges.
                if (Count < Grid.Capacity) {
                    batch = Math.Min(batch, (int)Math.Ceiling(_distanceToNextLayer / travelPerStep));
                    _distanceToNextLayer -= batch * travelPerStep;
                } else {
                    _distanceToNextLayer = 0;
                }
            }
            AdvanceBatch(batch, sort);
            _stepsSinceSort += batch;
            steps -= batch;
        } while (steps > 0);
        Revision++;
    }

    private void AdvanceBatch(int steps, bool sort)
    {
        if (sort)
            _rd.BufferClear(_sortCells, 0, (uint)((_sortCellCount + 1) * sizeof(uint)));
        long list = _rd.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(list, _pipeline);
        _rd.ComputeListBindUniformSet(list, _set, 0);
        if (sort)
        {
            Dispatch(list, Pass.CountCells);
            Dispatch(list, Pass.AllocateCells);
            Dispatch(list, Pass.GatherParticles);
        }
        if (steps == 0)
        {
            // A restored snapshot also needs a density estimate while the clock is stopped.
            Dispatch(list, Pass.SeedPrediction);
            Dispatch(list, Pass.ClearGrid);
            Dispatch(list, Pass.BuildGrid);
            Dispatch(list, Pass.Density);
        }
        for (int s = 0; s < steps; s++)
        for (int substep = 0; substep < _substeps; substep++)
        {
            if (_bodyProperties.Count > 0) {
                Dispatch(list, Pass.SampleBlockWater);
                Dispatch(list, Pass.MoveCube);
            }
            if (_bodyProperties.Count > 1) Dispatch(list, Pass.CollideBlocks);
            int iterations = (int)_settings[WaterSettings.Iterations];
            if (_settings.Method == WaterSolver.Pbf) AdvancePbf(list, iterations);
            else AdvanceAlternative(list, iterations);
            if (_bodyProperties.Count > 0) {
                Dispatch(list, Pass.SumBlockContacts);
                Dispatch(list, Pass.ReactCube);
            }
        }
        if (_bodyProperties.Count > 0) Dispatch(list, Pass.DrawBlocks);
        Dispatch(list, Pass.Draw);
        _rd.ComputeListEnd();
    }

    private void AdvancePbf(long list, int iterations)
    {
        Dispatch(list, Pass.Predict);
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            Dispatch(list, Pass.ClearGrid);
            Dispatch(list, Pass.BuildGrid);
            Dispatch(list, Pass.Density);
            if (iteration == 0) DispatchCapillarity(list);
            Dispatch(list, iteration == 0 ? Pass.CohesiveDelta : Pass.Delta);
            Dispatch(list, Pass.Apply);
        }
        Dispatch(list, Pass.Commit);
    }

    private void AdvanceAlternative(long list, int iterations)
    {
        Dispatch(list, Pass.SeedPrediction);
        Dispatch(list, Pass.ClearGrid);
        Dispatch(list, Pass.BuildGrid);
        Dispatch(list, _settings.Method == WaterSolver.Apic ? Pass.Density : Pass.SphProperties);
        DispatchCapillarity(list);
        if (_settings.Method == WaterSolver.Dfsph)
        {
            ProjectSph(list, Pass.DivergenceError, iterations);
            Dispatch(list, Pass.ExternalVelocity);
            Dispatch(list, Pass.CopyVelocity);
            ProjectSph(list, Pass.CompressionError, iterations);
        }
        else if (_settings.Method == WaterSolver.Wcsph)
        {
            Dispatch(list, Pass.EosPressure);
            Dispatch(list, Pass.EosVelocity);
        }
        else
        {
            Dispatch(list, Pass.ExternalVelocity);
            Dispatch(list, Pass.CopyVelocity);
            ProjectGrid(list, iterations * 8);
        }
        Dispatch(list, Pass.Advect);
    }

    private void DispatchCapillarity(long list)
    {
        if (_settings[WaterSettings.SurfaceTension] <= 0) return;
        Dispatch(list, Pass.RawNormals);
        Dispatch(list, Pass.SmoothNormals);
        Dispatch(list, Pass.CapillaryForce);
    }

    private void ProjectSph(long list, Pass error, int iterations)
    {
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            Dispatch(list, error);
            Dispatch(list, Pass.SphVelocity);
            Dispatch(list, Pass.CopyVelocity);
        }
    }

    private void InitializeApic()
    {
        if (_apicCode == null) throw new InvalidOperationException("无法载入 APIC 着色器。");
        if (!string.IsNullOrEmpty(_apicCode.CompileErrorCompute))
            throw new InvalidOperationException(_apicCode.CompileErrorCompute);
        var shader = Own(_rd.ShaderCreateFromSpirV(_apicCode, "APIC staggered grid"));
        var pipeline = Own(_rd.ComputePipelineCreate(shader));
        _apicNodes = Own(_rd.StorageBufferCreate(ApicGridBytes));
        _apicAffine = Own(_rd.StorageBufferCreate(AffineBytes));
        var uniforms = new Godot.Collections.Array<RDUniform>();
        foreach (var rid in new[] { _workingState, _particleIds, _apicNodes, _apicAffine, _state })
        {
            var uniform = new RDUniform { UniformType = RD.UniformType.StorageBuffer, Binding = uniforms.Count };
            uniform.AddId(rid);
            uniforms.Add(uniform);
        }
        _apicSet = Own(_rd.UniformSetCreate(uniforms, shader, 0));
        _apicPipeline = pipeline;
    }

    private void ResetApic()
    {
        if (!_apicPipeline.IsValid) return;
        _rd.BufferClear(_apicAffine, 0, AffineBytes);
        _rd.BufferClear(_apicNodes, 0, ApicGridBytes);
    }

    private void ProjectGrid(long list, int iterations)
    {
        _rd.ComputeListBindComputePipeline(list, _apicPipeline);
        _rd.ComputeListBindUniformSet(list, _apicSet, 0);
        Span<uint> args = stackalloc uint[] {
            (uint)_grid.X, (uint)_grid.Y, (uint)_grid.Z, (uint)Count,
            0, 0, BitConverter.SingleToUInt32Bits(Tank.X / _grid.X), 0
        };
        DispatchGrid(list, args, GridPass.Clear);
        DispatchGrid(list, args, GridPass.Scatter);
        DispatchGrid(list, args, GridPass.Normalize);
        DispatchGrid(list, args, GridPass.Divergence);
        for (int iteration = 0; iteration < iterations; iteration++)
            DispatchGrid(list, args, GridPass.Pressure, (uint)(iteration & 1));
        DispatchGrid(list, args, GridPass.Project);
        DispatchGrid(list, args, GridPass.Extend, 1);
        DispatchGrid(list, args, GridPass.Extend, 0);
        DispatchGrid(list, args, GridPass.Gather, 1);
        _rd.ComputeListBindComputePipeline(list, _pipeline);
        _rd.ComputeListBindUniformSet(list, _set, 0);
    }

    private void DispatchGrid(long list, Span<uint> args, GridPass pass, uint source = 0)
    {
        args[4] = (uint)pass;
        args[5] = source;
        _rd.ComputeListSetPushConstant(list, MemoryMarshal.AsBytes(args), 32);
        int items = pass is GridPass.Scatter or GridPass.Gather ? Count : ApicNodes;
        _rd.ComputeListDispatch(list, (uint)((items + 63) / 64), 1, 1);
        _rd.ComputeListAddBarrier(list);
    }

    private void Dispatch(long list, Pass pass)
    {
        var args = _constants[(int)pass];
        int items = pass switch {
            Pass.AllocateCells => _sortCellCount,
            Pass.ClearGrid => _grid.X * _grid.Y * _grid.Z,
            Pass.MoveCube or Pass.ReactCube => 64 * _bodyProperties.Count,
            Pass.SampleBlockWater or Pass.SumBlockContacts => 64 * BlockGroups,
            Pass.PickCube or Pass.CollideBlocks => 1,
            Pass.DrawBlocks => _bodyProperties.Count,
            _ => Count
        };
        _rd.ComputeListSetPushConstant(list, args, (uint)args.Length);
        uint rows = pass is Pass.SampleBlockWater or Pass.SumBlockContacts ? (uint)_bodyProperties.Count : 1;
        _rd.ComputeListDispatch(list, (uint)((items + 63) / 64), rows, 1);
        if (pass != Pass.Draw) _rd.ComputeListAddBarrier(list);
    }

    // Read only the rigid-body buffer, asynchronously, so audio never stalls the particle solver.
    public void ReadBodyWaterContacts(Action<BodyWaterContact[]> receive)
    {
        int count = _bodyProperties.Count;
        if (count == 0) return;
        _rd.BufferGetDataAsync(_bodies, Callable.From<byte[]>(data =>
        {
            var rows = MemoryMarshal.Cast<byte, float>(data);
            var contacts = new BodyWaterContact[count];
            for (int i = 0; i < count; i++)
            {
                int start = i * BodyBytes / sizeof(float);
                var velocity = new Vector3(rows[start + 12], rows[start + 13], rows[start + 14]);
                contacts[i] = new((BodyShape)(int)rows[start + BodyHeaderBytes / sizeof(float) + 11],
                    rows[start + 20], velocity.Length());
            }
            receive(contacts);
        }), 0, (uint)(count * BodyBytes));
    }

    // Full simulation snapshots for the diagnostic checks.
    public float[] Snapshot() => MemoryMarshal.Cast<byte, float>(_rd.BufferGetData(_state, 0, (uint)Count*32)).ToArray();
    public float[] CubeSnapshot(int index) => ReadBlock(index,0,64);
    public float[] DynamicsSnapshot(int index) => ReadBlock(index,64,48);
    private float[] ReadBlock(int index, uint offset, uint bytes)
    {
        if (_bodyProperties.Count == 0) return new float[bytes / 4];
        if (index == -1) index = _bodyProperties.Count-1;
        if ((uint)index >= _bodyProperties.Count) throw new ArgumentOutOfRangeException(nameof(index));
        return MemoryMarshal.Cast<byte,float>(_rd.BufferGetData(_bodies,(uint)(index*BodyBytes)+offset,bytes)).ToArray();
    }
    public void RestoreWaterForCheck(float[] water)
    {
        _distanceToNextLayer = 0;
        _rd.BufferClear(EntryWater, 0, (uint)Grid.Capacity * 32);
        SetCount(water.Length/8);
        ResetApic();
        _rd.BufferUpdate(_state, 0, (uint)water.Length*4, MemoryMarshal.AsBytes(water.AsSpan()));
        Advance(0);
    }

    private void FreeOwned(Rid rid)
    {
        _rd.FreeRid(rid);
        _owned.Remove(rid);
    }

    public void Release()
    {
        for (int i = _owned.Count - 1; i >= 0; i--) _rd.FreeRid(_owned[i]);
        _owned.Clear();
    }
}
