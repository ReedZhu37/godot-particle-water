using System;
using System.Collections.Generic;
using System.Linq;

internal enum WaterSolver { Pbf, Dfsph, Wcsph, Apic }

// A published snapshot is read-only. UI and render-thread work can retain different snapshots.
internal sealed class WaterSettings
{
    internal enum Category { Visual, Physics, Debug }
    internal sealed record Parameter(int Index, string Name, float Default, float Min, float Max, string Help,
        bool Integer, Category Group);
    private static readonly List<Parameter> Catalog = new();
    public static IReadOnlyList<Parameter> Parameters => Catalog;

    public static readonly Parameter Viscosity = Define("viscosity", 0.018f, 0f, 0.2f, "XSPH 速度平滑，越低越容易形成速度差");
    public static readonly Parameter Cohesion = Define("cohesion", 2.8f, 0f, 10f, "粒子短程内聚，越低越容易散开");
    public static readonly Parameter GlassAdhesion = Define("glass_adhesion", 8f, 0f, 15f, "玻璃壁面吸引加速度");
    public static readonly Parameter GlassDrag = Define("glass_drag", 1.6f, 0f, 10f, "沿玻璃滑动的阻尼率（每秒）");
    internal const float GlassFrictionTrial = 1.4f;
    public static readonly Parameter GlassFriction = Define("glass_friction", 0f, 0f, 3f, "侧壁库仑摩擦系数，0 关闭，1.4 适合清水挂壁试验");
    public static readonly Parameter SurfaceTension = Define("surface_tension", 0f, 0f, 0.25f, "CSF 表面张力除以密度（场景单位³/秒²），零使用原内聚与吸附");
    public static readonly Parameter ContactAngle = Define("contact_angle", 60f, 15f, 150f, "玻璃平衡接触角（度），用于 CSF 表面张力");
    public static readonly Parameter Damping = Define("damping", 0.09f, 0f, 3f, "水粒子整体速度衰减率（每秒）");
    public static readonly Parameter Gravity = Define("gravity", 9.81f, 0f, 30f, "水和方块共同使用的重力加速度");
    public static readonly Parameter Iterations = Define("iterations", 3f, 1f, 8f, "每步迭代预算，用于 PBF 和 DFSPH", true, Category.Debug);
    public static readonly Parameter Repulsion = Define("repulsion", 0.00342f, 0f, 0.012f, "PBF 防止粒子聚团的人工压力系数", group: Category.Debug);
    public static readonly Parameter Relaxation = Define("relaxation", 0.0512f, 0.005f, 0.5f, "PBF 密度约束的松弛系数", group: Category.Debug);
    public static readonly Parameter BlockLinearDrag = Define("block_drag", 1.35f, 0f, 8f, "方块在水中的线性阻力");
    public static readonly Parameter BlockQuadraticDrag = Define("block_drag_squared", 0.72f, 0f, 4f, "方块在水中的二次阻力");
    public static readonly Parameter BlockSpinDrag = Define("block_spin_drag", 2f, 0f, 10f, "浸没后方块的旋转阻力");
    public static readonly Parameter FitReach = Define("fit_reach", 3.8f, 2.65f, 4.5f, "水面重建邻域半径（粒子间距倍数）", group: Category.Visual);
    public static readonly Parameter RimStretch = Define("rim_stretch", 0.55f, 0f, 1f, "浪尖沿水片方向的拉伸强度", group: Category.Visual);
    public static readonly Parameter RimSmooth = Define("rim_smooth", 0.82f, 0f, 1f, "水片边缘核中心平滑程度", group: Category.Visual);
    public static readonly Parameter DropSupport = Define("drop_support", 1.02f, 0.8f, 1.35f, "孤立水滴重建核半径（粒子间距倍数）", group: Category.Visual);
    public static readonly Parameter SprayScale = Define("spray_scale", 0.74f, 0.65f, 1f, "飞滴脱离水面后的平均显示尺寸比例，1 恢复原尺寸", group: Category.Visual);
    public static readonly Parameter SheetSupport = Define("sheet_support", 2.05f, 1.5f, 2.5f, "连续水片重建核半径（粒子间距倍数）", group: Category.Visual);
    public static readonly Parameter SheetContinuity = Define("sheet_continuity", 1f, 0f, 1f, "稀疏水片沿片面的光学覆盖强度", group: Category.Visual);
    public static readonly Parameter EntrySheet = Define("entry_sheet", 1f, 0f, 1f, "入水薄片与其破碎水滴的显示强度", group: Category.Visual);
    public static readonly Parameter CrestDetail = Define("crest_detail", 1f, 0f, 1f, "运动浪尖的薄边与飞溅细滴，0 恢复原轮廓", group: Category.Visual);
    public static readonly Parameter Iso = Define("iso", 0.42f, 0.2f, 0.65f, "水面等值阈值，越高轮廓越瘦", group: Category.Visual);
    public static readonly Parameter Refraction = Define("refraction", 0.095f, 0f, 0.3f, "水面折射偏移", group: Category.Visual);
    public static readonly Parameter Absorption = Define("absorption", 1f, 0f, 4f, "水体吸收强度", group: Category.Visual);
    public static readonly Parameter Glint = Define("glint", 0.52f, 0f, 2f, "水面高光强度", group: Category.Visual);
    public static readonly Parameter SurfaceStrokes = Define("surface_strokes", 1f, 0f, 1f, "动画水面断续白纹的不透明度", group: Category.Visual);
    internal const float DepthOfFieldPreset = 0.8f;
    public static readonly Parameter DepthOfField = Define("depth_of_field", 0f, 0f, 1f, "相机景深强度，0 关闭，焦点在水槽中部偏下", group: Category.Visual);
    public static readonly Parameter Pixelation = Define("pixelation", 1f, 0f, 1f, "全屏像素化后处理，0 关闭，1 开启", true, Category.Visual);
    public static readonly Parameter Resolution = Define("resolution", 3f, 1f, 3f, "初始粒子档位 1/2/3（9600/32400/76800），切换会重新开局", true, Category.Debug);
    public static readonly Parameter Solver = Define("solver", 0f, 0f, (int)WaterSolver.Wcsph, "求解器 0 PBF、1 DFSPH、2 WCSPH，切换会复位", true, Category.Debug);
    public static readonly Parameter WcSoundSpeed = Define("wc_sound_speed", 24f, 8f, 60f, "WCSPH 声速，越高越难压缩，所需子步越多", group: Category.Debug);
    public WaterSolver Method => (WaterSolver)this[Solver];
    public static bool IsSolverEnabled(WaterSolver method) => (int)method >= Solver.Min && (int)method <= Solver.Max;

    public static readonly Parameter[] MaterialDensity = MaterialParameters("density", "相对水密度", 0.05f, 12f, m => m.Density());
    public static readonly Parameter[] MaterialFriction = MaterialParameters("friction", "箱壁摩擦", 0, 2, m => m.Contact().Friction);
    public static readonly Parameter[] MaterialBounce = MaterialParameters("bounce", "箱壁回弹", 0, 1, m => m.Contact().Restitution);

    private static Parameter Define(string name, float value, float min, float max, string help, bool integer=false,
        Category group=Category.Physics)
    {
        var parameter = new Parameter(Catalog.Count, name, value, min, max, help, integer, group);
        Catalog.Add(parameter);
        return parameter;
    }

    private static Parameter[] MaterialParameters(string suffix, string help, float min, float max, Func<BlockMaterial,float> value)
        => Enum.GetValues<BlockMaterial>().Select(m => Define($"{m.ToString().ToLowerInvariant()}_{suffix}",
            value(m), min, max, m.Label() + help)).ToArray();

    private readonly float[] _values;
    public static readonly WaterSettings Defaults = new(Catalog.Select(p => p.Default).ToArray());
    private WaterSettings(float[] values) => _values = values;
    public float this[Parameter parameter] => _values[parameter.Index];

    public WaterSettings With(Parameter parameter, float value)
    {
        if (!float.IsFinite(value) || value < parameter.Min || value > parameter.Max ||
            (parameter.Integer && value != MathF.Truncate(value)))
            throw new ArgumentOutOfRangeException(nameof(value));
        var values = (float[])_values.Clone();
        values[parameter.Index] = value;
        return new WaterSettings(values);
    }

}
