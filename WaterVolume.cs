using Godot;
using System;
using System.Runtime.InteropServices;
using RD = Godot.RenderingDevice;

// Camera-independent optical density. Only the committed particle state can invalidate it.
internal sealed class WaterVolume
{
    private Vector3I _lattice;
    private WaterSettings? _lastSettings;
    private RD _rd=null!;
    private ParticleSolver _solver=null!;
    private Rid _shader,_pipeline,_neighbors,_entryNeighbors,_shapes,_sum,_field,_set;
    private ulong _revision=ulong.MaxValue;
    public Rid Field => _field;

    public void Initialize(RD rd,ParticleSolver solver,RDShaderSpirV code)
    {
        _rd=rd; _solver=solver;
        _lattice=(Vector3I)(ParticleSolver.Tank/(solver.Grid.Spacing/3)).Ceil()+Vector3I.One;
        var maxCells=Cells(WaterSettings.FitReach.Min);
        if(!string.IsNullOrEmpty(code.CompileErrorCompute)) throw new InvalidOperationException(code.CompileErrorCompute);
        _shader=Checked(rd.ShaderCreateFromSpirV(code,"Anisotropic particle density"));
        _pipeline=Checked(rd.ComputePipelineCreate(_shader));
        _neighbors=Checked(rd.StorageBufferCreate((uint)((maxCells.X*maxCells.Y*maxCells.Z+solver.Grid.Capacity)*4)));
        _entryNeighbors=Checked(rd.StorageBufferCreate((uint)((maxCells.X*maxCells.Y*maxCells.Z+2*solver.Grid.Capacity)*4)));
        _shapes=Checked(rd.StorageBufferCreate((uint)(solver.Grid.Capacity*80)));
        _sum=Checked(rd.StorageBufferCreate((uint)(_lattice.X*_lattice.Y*_lattice.Z*4)));
        using var format=new RDTextureFormat {
            TextureType=RD.TextureType.Type3D, Format=RD.DataFormat.R32Sfloat,
            Width=(uint)_lattice.X, Height=(uint)_lattice.Y, Depth=(uint)_lattice.Z,
            UsageBits=RD.TextureUsageBits.StorageBit|RD.TextureUsageBits.SamplingBit };
        using var view=new RDTextureView();
        _field=Checked(rd.TextureCreate(format,view));
        var uniforms=new Godot.Collections.Array<RDUniform>();
        foreach(var rid in new[]{solver.ParticleState,_neighbors,_shapes,_sum,_field,solver.ParticleIds,solver.EntryWater,_entryNeighbors}) {
            using var u=new RDUniform { Binding=uniforms.Count,UniformType=rid==_field ? RD.UniformType.Image : RD.UniformType.StorageBuffer };
            u.AddId(rid); uniforms.Add(u);
        }
        _set=Checked(rd.UniformSetCreate(uniforms,_shader,0));
    }

    private static Rid Checked(Rid r)=>r.IsValid ? r : throw new InvalidOperationException("无法创建液面密度场资源。");
    private Vector3I Cells(float reach) => (Vector3I)(ParticleSolver.Tank/(reach*_solver.Grid.Spacing)).Ceil();

    public void Update(WaterSettings settings)
    {
        if(_solver.Revision==_revision && ReferenceEquals(settings,_lastSettings)) return;
        var cells=Cells(settings[WaterSettings.FitReach]);
        var grid=_solver.Grid;
        int voxels=_lattice.X*_lattice.Y*_lattice.Z;
        _rd.BufferClear(_sum,0,(uint)(voxels*4));
        _rd.BufferClear(_neighbors,0,(uint)(cells.X*cells.Y*cells.Z*4));
        float entryStrength=_solver.HasBlocks ? settings[WaterSettings.EntrySheet] : 0f;
        if (entryStrength>0)
            _rd.BufferClear(_entryNeighbors,0,(uint)(cells.X*cells.Y*cells.Z*4));
        var tank=ParticleSolver.Tank;
        static int F(float f) => BitConverter.SingleToInt32Bits(f);
        int count=_solver.Count;
        Span<int> pc=stackalloc int[]{cells.X,cells.Y,cells.Z,count,_lattice.X,_lattice.Y,_lattice.Z,0,
            F(tank.X),F(tank.Y),F(tank.Z),F(grid.Spacing),
            F(settings[WaterSettings.FitReach]),F(settings[WaterSettings.RimStretch]),F(settings[WaterSettings.RimSmooth]),F(settings[WaterSettings.SheetContinuity]),
            F(settings[WaterSettings.DropSupport]),F(settings[WaterSettings.SheetSupport]),F(settings[WaterSettings.SprayScale]),F(entryStrength),
            F(settings[WaterSettings.CrestDetail]),0,0,0};
        long list=_rd.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(list,_pipeline);
        _rd.ComputeListBindUniformSet(list,_set,0);
        for(int pass=0;pass<4;pass++) {
            pc[7]=pass;
            _rd.ComputeListSetPushConstant(list,MemoryMarshal.AsBytes(pc),(uint)(pc.Length*4));
            int groups=pass switch { 2=>count,3=>(voxels+63)/64,_=>(count+63)/64 };
            int rows=(groups+65534)/65535;
            _rd.ComputeListDispatch(list,(uint)((groups+rows-1)/rows),(uint)rows,1);
            if(pass<3) _rd.ComputeListAddBarrier(list);
        }
        _rd.ComputeListEnd();
        _revision=_solver.Revision;
        _lastSettings=settings;
    }

    public void Release()
    {
        foreach(var r in new[]{_set,_field,_sum,_shapes,_entryNeighbors,_neighbors,_pipeline,_shader})
            if(r.IsValid) _rd.FreeRid(r);
    }
}
