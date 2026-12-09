using Godot;
using System;
using System.Runtime.InteropServices;
using RD = Godot.RenderingDevice;

// Rear panes go into the background the water samples, then the front panes cover the result.
internal partial class TankGlass : CompositorEffect
{
    private readonly TankGlass? _front;
    private RD _rd = null!;
    private Rid _shader, _pipeline, _sampler, _transmission;
    private Vector2I _transmissionSize;
    private Transform3D _tankToWorld = Transform3D.Identity;
    private const int TransmissionScale = 4; // Matches the filter in TankGlass.glsl.
    internal CameraDepthOfField? DepthOfField { get; set; }

    public TankGlass()
    {
        EffectCallbackType = EffectCallbackTypeEnum.PostTransparent;
        AccessResolvedColor = true;
        AccessResolvedDepth = true;
    }

    internal TankGlass(TankGlass front) : this() => _front = front;

    public void Initialize(RDShaderSpirV? spirv)
    {
        if (spirv == null) throw new InvalidOperationException("无法载入 TankGlass.glsl");
        if (!string.IsNullOrEmpty(spirv.CompileErrorCompute)) throw new InvalidOperationException(spirv.CompileErrorCompute);
        _rd = RenderingServer.GetRenderingDevice();
        using var sampler = new RDSamplerState();
        _sampler = Checked(_rd.SamplerCreate(sampler));
        _shader = Checked(_rd.ShaderCreateFromSpirV(spirv, "Toon tank glass"));
        _pipeline = Checked(_rd.ComputePipelineCreate(_shader));
    }

    internal void SetTankTransform(Transform3D transform) => _tankToWorld = transform;

    public override void _RenderCallback(int callbackType, RenderData data)
    {
        if (callbackType == (int)EffectCallbackTypeEnum.PostTransparent)
            (_front ?? this).Draw(data, rear: _front != null);
    }

    private void Draw(RenderData data, bool rear)
    {
        if (!_pipeline.IsValid ||
            data.GetRenderSceneBuffers() is not RenderSceneBuffersRD buffers) return;
        var size = buffers.GetInternalSize();
        if (size.X < 1 || size.Y < 1) return;
        var transmissionSize = new Vector2I((size.X + TransmissionScale - 1) / TransmissionScale,
            (size.Y + TransmissionScale - 1) / TransmissionScale);
        if (_transmissionSize != transmissionSize)
        {
            using var format = new RDTextureFormat {
                Width = (uint)transmissionSize.X, Height = (uint)transmissionSize.Y,
                Format = RD.DataFormat.R16G16B16A16Sfloat, UsageBits = RD.TextureUsageBits.StorageBit
            };
            using var textureView = new RDTextureView();
            Rid replacement = Checked(_rd.TextureCreate(format, textureView));
            if (_transmission.IsValid) _rd.FreeRid(_transmission);
            _transmission = replacement;
            _transmissionSize = transmissionSize;
        }

        using var color = new RDUniform { Binding = 0, UniformType = RD.UniformType.Image };
        color.AddId(buffers.GetColorLayer(0, false));
        using var depth = new RDUniform { Binding = 1, UniformType = RD.UniformType.SamplerWithTexture };
        depth.AddId(_sampler);
        depth.AddId(buffers.GetDepthLayer(0, false));
        using var transmission = new RDUniform { Binding = 2, UniformType = RD.UniformType.Image };
        transmission.AddId(_transmission);
        using var focusDepth = new RDUniform { Binding = 3, UniformType = RD.UniformType.Image };
        focusDepth.AddId(CameraDepthOfField.DepthLayer(buffers, DepthOfField?.Active == true));
        var set = UniformSetCacheRD.GetCache(_shader, 0, new() { color, depth, transmission, focusDepth });
        if (!set.IsValid) return;

        var camera = data.GetRenderSceneData();
        var clipToTank = new Projection(_tankToWorld.Inverse() * camera.GetCamTransform()) * camera.GetCamProjection().Inverse();
        var tank = ParticleSolver.Tank;
        var basis = _tankToWorld.Basis;
        var origin = _tankToWorld.Origin;
        Span<Vector4> constants = stackalloc Vector4[] {
            clipToTank.X, clipToTank.Y, clipToTank.Z, clipToTank.W,
            new(tank.X, tank.Y, tank.Z, -1f),
            new(basis.X.X, basis.X.Y, basis.X.Z, origin.X),
            new(basis.Y.X, basis.Y.Y, basis.Y.Z, origin.Y),
            new(basis.Z.X, basis.Z.Y, basis.Z.Z, origin.Z)
        };
        var bytes = MemoryMarshal.AsBytes(constants);

        long list = _rd.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(list, _pipeline);
        _rd.ComputeListBindUniformSet(list, set, 0);
        _rd.ComputeListSetPushConstant(list, bytes, (uint)bytes.Length);
        _rd.ComputeListDispatch(list, (uint)((transmissionSize.X + 7) / 8), (uint)((transmissionSize.Y + 7) / 8), 1);
        _rd.ComputeListAddBarrier(list);
        constants[4].W = rear ? 1f : 0f;
        _rd.ComputeListSetPushConstant(list, bytes, (uint)bytes.Length);
        _rd.ComputeListDispatch(list, (uint)((size.X + 7) / 8), (uint)((size.Y + 7) / 8), 1);
        _rd.ComputeListEnd();
    }

    private static Rid Checked(Rid rid) => rid.IsValid ? rid : throw new InvalidOperationException("玻璃渲染资源创建失败");

    public void Release()
    {
        if (_transmission.IsValid) _rd.FreeRid(_transmission);
        if (_pipeline.IsValid) _rd.FreeRid(_pipeline);
        if (_shader.IsValid) _rd.FreeRid(_shader);
        if (_sampler.IsValid) _rd.FreeRid(_sampler);
        _transmission = _pipeline = _shader = _sampler = default;
        _transmissionSize = default;
    }
}
