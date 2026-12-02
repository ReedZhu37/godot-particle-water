internal enum BlockMaterial { Foam, Pine, Steel }

internal static class BlockMaterials
{
    // Representative bulk densities relative to the simulated water.
    public static float Density(this BlockMaterial kind) => kind switch {
        BlockMaterial.Foam => 0.18f, BlockMaterial.Pine => 0.60f, BlockMaterial.Steel => 7.8f,
        _ => throw new System.ArgumentOutOfRangeException(nameof(kind))
    };

    public static string Label(this BlockMaterial kind) => kind switch {
        BlockMaterial.Foam => "泡沫", BlockMaterial.Pine => "松木", BlockMaterial.Steel => "钢块",
        _ => throw new System.ArgumentOutOfRangeException(nameof(kind))
    };

    // Contact parameters for this demo's hard tank floor and walls.
    public static (float Friction, float Restitution) Contact(this BlockMaterial kind) => kind switch {
        BlockMaterial.Foam => (0.72f,0.08f), BlockMaterial.Pine => (0.50f,0.24f),
        BlockMaterial.Steel => (0.32f,0.12f), _ => throw new System.ArgumentOutOfRangeException(nameof(kind))
    };
}
