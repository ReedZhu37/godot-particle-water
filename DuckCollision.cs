using Godot;

internal static class DuckCollision
{
    // Fitted to the GLB in the same 0.86-unit frame used to render it.
    internal static readonly Vector3 CenterOfMass = new(0, -0.345f, -0.028f);
    internal static readonly CompoundCollision Shape = new(
        Box(new(-0.217f,-0.409f,-0.307f), new(0.217f,-0.314f,0.335f)), // Flat base
        Box(new(-0.290f,-0.355f,-0.257f), new(0.290f,-0.128f,0.252f)), // Body
        Box(new(-0.159f,-0.371f, 0.222f), new(0.159f,-0.100f,0.427f)), // Breast
        Box(new(-0.117f,-0.365f,-0.424f), new(0.117f, 0.055f,-0.228f)), // Tail
        Box(new(-0.132f,-0.161f,-0.099f), new(0.132f, 0.106f,0.217f)), // Neck
        Box(new(-0.178f, 0.033f,-0.140f), new(0.178f, 0.335f,0.256f)), // Head
        Box(new(-0.107f, 0.282f,-0.072f), new(0.107f, 0.407f,0.209f)), // Crown
        Box(new(-0.120f, 0.087f, 0.207f), new(0.120f, 0.263f,0.416f))  // Beak
    );

    private static Aabb Box(Vector3 lo, Vector3 hi) => new(lo - CenterOfMass, hi - lo);
}
