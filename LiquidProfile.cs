using Godot;
using System.Collections.Generic;
using System.IO;
using System.Linq;

[GlobalClass]
public partial class LiquidProfile : Resource
{
    [ExportGroup("流动")]
    [Export(PropertyHint.Range,"0,0.2,0.001")] public float Viscosity { get; set; } = WaterSettings.Viscosity.Default;
    [Export(PropertyHint.Range,"0,10,0.05")] public float Cohesion { get; set; } = WaterSettings.Cohesion.Default;
    [Export(PropertyHint.Range,"0,3,0.005")] public float Damping { get; set; } = WaterSettings.Damping.Default;
    [ExportGroup("玻璃接触")]
    [Export(PropertyHint.Range,"0,15,0.05")] public float GlassAdhesion { get; set; } = WaterSettings.GlassAdhesion.Default;
    [Export(PropertyHint.Range,"0,10,0.05")] public float GlassDrag { get; set; } = WaterSettings.GlassDrag.Default;
    [ExportGroup("方块在液体中的阻力")]
    [Export(PropertyHint.Range,"0,8,0.01")] public float BlockDrag { get; set; } = WaterSettings.BlockLinearDrag.Default;
    [Export(PropertyHint.Range,"0,4,0.01")] public float BlockQuadraticDrag { get; set; } = WaterSettings.BlockQuadraticDrag.Default;
    [Export(PropertyHint.Range,"0,10,0.05")] public float BlockSpinDrag { get; set; } = WaterSettings.BlockSpinDrag.Default;

    internal string Id => Path.GetFileNameWithoutExtension(ResourcePath);
    internal string Label => string.IsNullOrWhiteSpace(ResourceName) ? Id : ResourceName;

    internal IEnumerable<(WaterSettings.Parameter Parameter,float Value)> Values(bool flowOnly=false)
    {
        yield return (WaterSettings.Viscosity,Viscosity);
        yield return (WaterSettings.Cohesion,Cohesion);
        yield return (WaterSettings.GlassAdhesion,GlassAdhesion);
        yield return (WaterSettings.GlassDrag,GlassDrag);
        yield return (WaterSettings.Damping,Damping);
        if (flowOnly) yield break;
        yield return (WaterSettings.BlockLinearDrag,BlockDrag);
        yield return (WaterSettings.BlockQuadraticDrag,BlockQuadraticDrag);
        yield return (WaterSettings.BlockSpinDrag,BlockSpinDrag);
    }

    internal WaterSettings ApplyTo(WaterSettings settings,bool flowOnly=false)
    {
        foreach (var (parameter,value) in Values(flowOnly))
            settings=settings.With(parameter,value);
        return settings;
    }

    internal bool Matches(WaterSettings settings) => Values().All(item => settings[item.Parameter]==item.Value);
}
