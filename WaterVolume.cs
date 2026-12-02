using Godot;
using System;
using System.Runtime.InteropServices;
using RD = Godot.RenderingDevice;

// Camera-independent optical density. Only the committed particle state can invalidate it.
internal sealed class WaterVolume
{
    private readonly Vector3I _lattice=(Vector3I)(ParticleSolver.Tank/(ParticleSolver.Spacing/4)).Ceil()+Vector3I.One;
    private readonly Vector3I _cells=(Vector3I)(ParticleSolver.Tank/(2.65f*ParticleSolver.Spacing)).Ceil();
    private RD _rd=null!;
    private ParticleSolver _solver=null!;
    private Rid _shader,_pipeline,_neighbors,_shapes,_sum,_field,_set;
    private ulong _revision=ulong.MaxValue;
    public Rid Field => _field;

    public void Initialize(RD rd,ParticleSolver solver,RDShaderSpirV code)
    {
        _rd=rd; _solver=solver;
        if(!string.IsNullOrEmpty(code.CompileErrorCompute)) throw new InvalidOperationException(code.CompileErrorCompute);
        _shader=Checked(rd.ShaderCreateFromSpirV(code,"Anisotropic particle density"));
        _pipeline=Checked(rd.ComputePipelineCreate(_shader));
        _neighbors=Checked(rd.StorageBufferCreate((uint)((_cells.X*_cells.Y*_cells.Z+ParticleSolver.Count)*4)));
        _shapes=Checked(rd.StorageBufferCreate((uint)(ParticleSolver.Count*80)));
        _sum=Checked(rd.StorageBufferCreate((uint)(_lattice.X*_lattice.Y*_lattice.Z*4)));
        using var format=new RDTextureFormat {
            TextureType=RD.TextureType.Type3D, Format=RD.DataFormat.R32Sfloat,
            Width=(uint)_lattice.X, Height=(uint)_lattice.Y, Depth=(uint)_lattice.Z,
            UsageBits=RD.TextureUsageBits.StorageBit|RD.TextureUsageBits.SamplingBit };
        using var view=new RDTextureView();
        _field=Checked(rd.TextureCreate(format,view));
        var uniforms=new Godot.Collections.Array<RDUniform>();
        foreach(var rid in new[]{solver.ParticleState,_neighbors,_shapes,_sum,_field}) {
            using var u=new RDUniform { Binding=uniforms.Count,UniformType=rid==_field ? RD.UniformType.Image : RD.UniformType.StorageBuffer };
            u.AddId(rid); uniforms.Add(u);
        }
        _set=Checked(rd.UniformSetCreate(uniforms,_shader,0));
    }

    private static Rid Checked(Rid r)=>r.IsValid ? r : throw new InvalidOperationException("无法创建液面密度场资源。");
    public void Update()
    {
        if(_solver.Revision==_revision) return;
        int voxels=_lattice.X*_lattice.Y*_lattice.Z;
        _rd.BufferClear(_sum,0,(uint)(voxels*4));
        _rd.BufferClear(_neighbors,0,(uint)(_cells.X*_cells.Y*_cells.Z*4));
        var tank=ParticleSolver.Tank;
        Span<int> pc=stackalloc int[]{_cells.X,_cells.Y,_cells.Z,ParticleSolver.Count,_lattice.X,_lattice.Y,_lattice.Z,0,
            BitConverter.SingleToInt32Bits(tank.X),BitConverter.SingleToInt32Bits(tank.Y),BitConverter.SingleToInt32Bits(tank.Z),
            BitConverter.SingleToInt32Bits(ParticleSolver.Spacing)};
        long list=_rd.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(list,_pipeline);
        _rd.ComputeListBindUniformSet(list,_set,0);
        for(int pass=0;pass<4;pass++) {
            pc[7]=pass;
            _rd.ComputeListSetPushConstant(list,MemoryMarshal.AsBytes(pc),(uint)(pc.Length*4));
            int groups=pass switch { 2=>ParticleSolver.Count,3=>(voxels+63)/64,_=>(ParticleSolver.Count+63)/64 };
            _rd.ComputeListDispatch(list,(uint)groups,1,1);
            if(pass<3) _rd.ComputeListAddBarrier(list);
        }
        _rd.ComputeListEnd();
        _revision=_solver.Revision;
    }

    public void Release()
    {
        foreach(var r in new[]{_set,_field,_sum,_shapes,_neighbors,_pipeline,_shader})
            if(r.IsValid) _rd.FreeRid(r);
    }
}
