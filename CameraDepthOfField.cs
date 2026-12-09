using Godot;
using System;
using System.Runtime.InteropServices;
using RD = Godot.RenderingDevice;

// Clear the composited depth before the glass and water, then filter their final color.
internal partial class CameraDepthOfField : CompositorEffect
{
    private static readonly StringName Context = "tank_depth_of_field";
    private static readonly StringName DepthName = "depth";
    private static readonly StringName UnusedDepthName = "unused_depth";
    private static readonly StringName SourceName = "source";
    private readonly CameraDepthOfField? _finish;
    private RD _rd = null!;
    private Rid _shader, _pipeline, _sampler;

    internal float Strength { get; set; }
    internal float Split { get; set; }
    internal bool Active => Strength > 0f && _pipeline.IsValid;

    public CameraDepthOfField()
    {
        EffectCallbackType = EffectCallbackTypeEnum.PostTransparent;
        AccessResolvedColor = true;
        AccessResolvedDepth = true;
    }

    internal CameraDepthOfField(CameraDepthOfField finish) : this() => _finish = finish;

    internal void Initialize(RDShaderSpirV? spirv)
    {
        if (spirv is null) throw new InvalidOperationException("无法载入 CameraDepthOfField.glsl");
        if (!string.IsNullOrEmpty(spirv.CompileErrorCompute))
            throw new InvalidOperationException(spirv.CompileErrorCompute);
        _rd = RenderingServer.GetRenderingDevice();
        using var sampler = new RDSamplerState();
        _sampler = _rd.SamplerCreate(sampler);
        _shader = _rd.ShaderCreateFromSpirV(spirv, "Tank depth of field");
        if (_shader.IsValid && _sampler.IsValid) _pipeline = _rd.ComputePipelineCreate(_shader);
        if (!_pipeline.IsValid) throw new InvalidOperationException("景深渲染资源创建失败");
    }

    // The renderer owns these textures and recreates them when the viewport changes size.
    internal static Rid DepthLayer(RenderSceneBuffersRD buffers, bool active) =>
        buffers.CreateTexture(Context, active ? DepthName : UnusedDepthName, RD.DataFormat.R32Sfloat,
            (uint)RD.TextureUsageBits.StorageBit, RD.TextureSamples.Samples1,
            active ? buffers.GetInternalSize() : Vector2I.One, 1, 1, true, false);

    public override void _RenderCallback(int callbackType, RenderData data)
    {
        if (callbackType == (int)EffectCallbackTypeEnum.PostTransparent)
            (_finish ?? this).Draw(data, prepare: _finish != null);
    }

    private void Draw(RenderData data, bool prepare)
    {
        if (!Active || data.GetRenderSceneBuffers() is not RenderSceneBuffersRD buffers) return;
        var size = buffers.GetInternalSize();
        if (size.X < 1 || size.Y < 1) return;
        var scene = data.GetRenderSceneData();
        var projection = scene.GetCamProjection();
        var camera = scene.GetCamTransform();
        float focus = camera.Basis.Z.Dot(camera.Origin - ParticleSolver.Tank * new Vector3(0.5f, 0.34f, 0.5f));
        float viewHeight = 2f / Mathf.Abs(projection.Y.Y);
        float focusBand = Mathf.Clamp(viewHeight * 0.061f, 0.24f, 0.85f);
        float radius = Mathf.Min(size.Y * (13f / 700f), 26f) * Strength;
        int splitPixel = Mathf.Clamp(Mathf.CeilToInt(Split * size.X - 0.5f), 0, size.X);

        Rid scratch = buffers.CreateTexture(Context, SourceName, RD.DataFormat.R16G16B16A16Sfloat,
            (uint)RD.TextureUsageBits.StorageBit, RD.TextureSamples.Samples1, size, 1, 1, true, false);
        using var color = ImageUniform(0, buffers.GetColorLayer(0, false));
        using var source = ImageUniform(1, scratch);
        using var depth = ImageUniform(2, DepthLayer(buffers, true));
        using var opaque = new RDUniform { Binding = 3, UniformType = RD.UniformType.SamplerWithTexture };
        opaque.AddId(_sampler);
        opaque.AddId(buffers.GetDepthLayer(0, false));
        var set = UniformSetCacheRD.GetCache(_shader, 0, new() { color, source, depth, opaque });
        if (!set.IsValid) return;

        // The corrected orthographic projection maps depth linearly from far (0) to near (1).
        Span<float> constants = stackalloc float[] {
            projection.W.Z / projection.Z.Z, 1f / projection.Z.Z, focus, focusBand,
            radius, splitPixel, prepare ? 0f : 1f, 0f
        };
        var bytes = MemoryMarshal.AsBytes(constants);
        uint groupsX = (uint)((size.X + 7) / 8), groupsY = (uint)((size.Y + 7) / 8);
        long list = _rd.ComputeListBegin();
        _rd.ComputeListBindComputePipeline(list, _pipeline);
        _rd.ComputeListBindUniformSet(list, set, 0);
        _rd.ComputeListSetPushConstant(list, bytes, (uint)bytes.Length);
        _rd.ComputeListDispatch(list, groupsX, groupsY, 1);
        if (!prepare) {
            _rd.ComputeListAddBarrier(list);
            constants[6] = 2f;
            _rd.ComputeListSetPushConstant(list, bytes, (uint)bytes.Length);
            _rd.ComputeListDispatch(list, groupsX, groupsY, 1);
        }
        _rd.ComputeListEnd();
    }

    private static RDUniform ImageUniform(int binding, Rid image)
    {
        var uniform = new RDUniform { Binding = binding, UniformType = RD.UniformType.Image };
        uniform.AddId(image);
        return uniform;
    }

    internal void Release()
    {
        if (_pipeline.IsValid) _rd.FreeRid(_pipeline);
        if (_shader.IsValid) _rd.FreeRid(_shader);
        if (_sampler.IsValid) _rd.FreeRid(_sampler);
        _pipeline = _shader = _sampler = default;
    }
}
