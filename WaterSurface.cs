using Godot;
using System;
using System.Runtime.InteropServices;
using RD = Godot.RenderingDevice;

// The camera owns this effect. Its GPU resources are used and released on the render thread.
internal partial class WaterSurface : CompositorEffect
{
    private readonly WaterVolume _volume = new();
    private RD _rd = null!;
    private Rid _shader, _pipeline, _sampler, _linear, _background, _tankBasis;
    private Transform3D _worldToTank = Transform3D.Identity;
    // Each spot occupies five vec4s in std140, immediately after the tank's three padded axes.
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Spot(Vector4 PositionRange, Vector4 DirectionCos, Vector4 ColorEnergy,
        Vector4 FalloffSpecular, Vector4 ProjectorRightScale);
    private const uint BasisBytes = 48, SpotBytes = 80;
    private readonly Spot[] _spotLights = new Spot[2];
    private Texture2D _waveMask = null!, _sparkleMask = null!;
    private Texture2D? _keyProjector;
    private Rid _projectorTexture;
    private Curve _shimmer = null!;
    private Rid _waveTexture, _sparkleTexture, _waveSampler;
    private Rid _set, _color, _depth, _focusDepth;
    private Vector2I _size;
    private bool _failed;
    private float _spacing;
    internal volatile bool Toon = true;
    internal volatile float SimulationTime;
    internal Vector2I RenderSize => _size;
    internal float Split { get; set; }
    internal CameraDepthOfField? DepthOfField { get; set; }
    internal WaterSettings Settings { get; set; } = WaterSettings.Defaults;
    public Action<string>? Failed { get; set; }

    public WaterSurface()
    {
        EffectCallbackType = EffectCallbackTypeEnum.PostTransparent;
        AccessResolvedColor = true;
        AccessResolvedDepth = true;
    }

    public void Initialize(RDShaderSpirV spirv, RDShaderSpirV volumeCode, ParticleSolver solver,
        Texture2D waveMask, Texture2D sparkleMask, Curve shimmer)
    {
        _rd = RenderingServer.GetRenderingDevice();
        _spacing=solver.Grid.Spacing;
        _volume.Initialize(_rd,solver,volumeCode);
        if (!string.IsNullOrEmpty(spirv.CompileErrorCompute))
            throw new InvalidOperationException(spirv.CompileErrorCompute);
        _shader = Checked(_rd.ShaderCreateFromSpirV(spirv, "Screen-space water"));
        _pipeline = Checked(_rd.ComputePipelineCreate(_shader));
        _tankBasis = Checked(_rd.UniformBufferCreate(BasisBytes + (uint)_spotLights.Length * SpotBytes));
        SetTankTransform(Transform3D.Identity);
        UploadSpots();
        using var sampler = new RDSamplerState();
        _sampler = Checked(_rd.SamplerCreate(sampler));
        sampler.MinFilter = sampler.MagFilter = RD.SamplerFilter.Linear;
        sampler.RepeatU = sampler.RepeatV = sampler.RepeatW = RD.SamplerRepeatMode.ClampToEdge;
        _linear = Checked(_rd.SamplerCreate(sampler));
        _waveMask = waveMask;
        _sparkleMask = sparkleMask;
        _shimmer = shimmer;
        _waveTexture = Checked(RenderingServer.TextureGetRdTexture(_waveMask.GetRid(), false));
        _sparkleTexture = Checked(RenderingServer.TextureGetRdTexture(_sparkleMask.GetRid(), false));
        UpdateProjectorTexture();
        sampler.RepeatU = sampler.RepeatV = RD.SamplerRepeatMode.Repeat;
        sampler.MipFilter = RD.SamplerFilter.Linear;
        sampler.UseAnisotropy = true;
        sampler.AnisotropyMax = 8;
        _waveSampler = Checked(_rd.SamplerCreate(sampler));
    }

    internal void SetTankTransform(Transform3D transform)
    {
        _worldToTank = transform.Inverse();
        if (!_tankBasis.IsValid) return;
        var basis = transform.Basis;
        Span<float> axes = stackalloc float[] {
            basis.X.X, basis.X.Y, basis.X.Z, 0,
            basis.Y.X, basis.Y.Y, basis.Y.Z, 0,
            basis.Z.X, basis.Z.Y, basis.Z.Z, 0
        };
        _rd.BufferUpdate(_tankBasis, 0, BasisBytes, MemoryMarshal.AsBytes(axes));
    }

    internal void QueueSpotLights(Spot key, Spot fill, Texture2D? projector)
    {
        RenderingServer.CallOnRenderThread(Callable.From(() => {
            _spotLights[0] = key;
            _spotLights[1] = fill;
            if (_keyProjector != projector) {
                _keyProjector = projector;
                if (_shader.IsValid) UpdateProjectorTexture();
            }
            if (_tankBasis.IsValid) UploadSpots();
        }));
    }

    private void UpdateProjectorTexture()
    {
        ReleaseSet();
        _projectorTexture = _keyProjector == null ? default :
            Checked(RenderingServer.TextureGetRdTexture(_keyProjector.GetRid(), true));
    }

    private void UploadSpots()
    {
        var bytes = MemoryMarshal.AsBytes(_spotLights.AsSpan());
        _rd.BufferUpdate(_tankBasis, BasisBytes, (uint)bytes.Length, bytes);
    }

    public override void _RenderCallback(int callbackType, RenderData data)
    {
        if (!_pipeline.IsValid || _failed || callbackType != (int)EffectCallbackTypeEnum.PostTransparent) return;
        try
        {
            if (data.GetRenderSceneBuffers() is not RenderSceneBuffersRD buffers) return;
            var size = buffers.GetInternalSize();
            if (size.X < 1 || size.Y < 1) return;
            int splitPixel = Mathf.CeilToInt(Split * size.X - 0.5f);
            if (splitPixel >= size.X) return;
            if (size != _size) Resize(size);
            var color = buffers.GetColorLayer(0, false);
            var depth = buffers.GetDepthLayer(0, false);
            _volume.Update(Settings);
            Bind(color, depth, CameraDepthOfField.DepthLayer(buffers, DepthOfField?.Active == true));
            var camera = data.GetRenderSceneData();
            var transform = _worldToTank * camera.GetCamTransform();
            var projection = camera.GetCamProjection();
            var tank = ParticleSolver.Tank;
            var basis = transform.Basis;
            var origin = transform.Origin;
            // GetCamProjection already includes Godot's GPU reversed-Z correction.
            float near = (projection.W.Z-1f)/projection.Z.Z, far = projection.W.Z/projection.Z.Z;
            // Orthographic camera axes in tank coordinates.
            float time = SimulationTime;
            Span<float> constants = stackalloc float[] {
                basis.X.X,basis.X.Y,basis.X.Z,origin.X, basis.Y.X,basis.Y.Y,basis.Y.Z,origin.Y,
                basis.Z.X,basis.Z.Y,basis.Z.Z,origin.Z, 2f/(size.X*Mathf.Abs(projection.X.X)),
                2f/(size.Y*Mathf.Abs(projection.Y.Y)),near,far,
                tank.X,tank.Y,tank.Z,_spacing, 0,size.X,size.Y,splitPixel,
                Settings[WaterSettings.Iso],Settings[WaterSettings.Refraction],
                Settings[WaterSettings.Absorption],Settings[WaterSettings.Glint],
                Settings[WaterSettings.SurfaceStrokes],time,_shimmer.SampleBaked(Mathf.PosMod(time / 3.6f, 1f)),Toon ? 1f : 0f };
            uint gx = (uint)((size.X+7)/8), gy = (uint)((size.Y+7)/8);
            long list = _rd.ComputeListBegin();
            _rd.ComputeListBindComputePipeline(list,_pipeline);
            _rd.ComputeListBindUniformSet(list,_set,0);
            for (int pass=0; pass<2; pass++)
            {
                constants[20] = pass;
                var bytes = MemoryMarshal.AsBytes(constants);
                _rd.ComputeListSetPushConstant(list,bytes,(uint)bytes.Length);
                _rd.ComputeListDispatch(list,gx,gy,1);
                if (pass == 0) _rd.ComputeListAddBarrier(list);
            }
            _rd.ComputeListEnd();
        }
        catch (Exception error)
        {
            _failed = true;
            Callable.From(() => Failed?.Invoke(error.Message)).CallDeferred();
        }
    }

    private static Rid Checked(Rid rid) => rid.IsValid ? rid : throw new InvalidOperationException("水面渲染资源创建失败。");

    private Rid Image(RD.DataFormat format)
    {
        using var description = new RDTextureFormat {
            Width=(uint)_size.X,Height=(uint)_size.Y,Format=format,
            UsageBits=RD.TextureUsageBits.StorageBit };
        using var view = new RDTextureView();
        return Checked(_rd.TextureCreate(description,view));
    }

    private void Resize(Vector2I size)
    {
        ReleaseImages();
        _size = size;
        _background = Image(RD.DataFormat.R16G16B16A16Sfloat);
    }

    private void Bind(Rid color, Rid depth, Rid focusDepth)
    {
        if (color==_color && depth==_depth && focusDepth==_focusDepth && _set.IsValid && _rd.UniformSetIsValid(_set)) return;
        ReleaseSet();
        var uniforms = new Godot.Collections.Array<RDUniform>();
        void Add(RD.UniformType type, Rid rid, Rid extra = default)
        {
            using var uniform = new RDUniform { Binding=uniforms.Count, UniformType=type };
            uniform.AddId(rid);
            if (extra.IsValid) uniform.AddId(extra);
            uniforms.Add(uniform);
        }
        Add(RD.UniformType.SamplerWithTexture,_linear,_volume.Field);
        Add(RD.UniformType.SamplerWithTexture,_sampler,depth);
        Add(RD.UniformType.Image,color);
        Add(RD.UniformType.Image,_background);
        Add(RD.UniformType.SamplerWithTexture,_waveSampler,_waveTexture);
        Add(RD.UniformType.SamplerWithTexture,_waveSampler,_sparkleTexture);
        Add(RD.UniformType.UniformBuffer,_tankBasis);
        Add(RD.UniformType.Image,focusDepth);
        // The shader skips this sampler when KeyLight has no projector.
        Add(RD.UniformType.SamplerWithTexture,_linear,_projectorTexture.IsValid ? _projectorTexture : _waveTexture);
        _set = Checked(_rd.UniformSetCreate(uniforms,_shader,0));
        _color = color;
        _depth = depth;
        _focusDepth = focusDepth;
    }

    private void ReleaseSet()
    {
        if (_set.IsValid && _rd.UniformSetIsValid(_set)) _rd.FreeRid(_set);
        _set = default;
    }
    private void Free(ref Rid resource)
    {
        if (resource.IsValid) _rd.FreeRid(resource);
        resource = default;
    }
    private void ReleaseImages()
    {
        ReleaseSet();
        Free(ref _background);
    }
    public void Release()
    {
        ReleaseImages();
        Free(ref _tankBasis);
        Free(ref _waveSampler);
        Free(ref _linear); Free(ref _sampler); Free(ref _pipeline); Free(ref _shader);
        _volume.Release();
    }
}
