using Godot;

internal static class Pufferfish
{
    // Fitted to the bind-pose mesh in Props/Pufferfish, including the cheeks, fins and tail.
    internal static readonly CompoundCollision Collision = new(
        Box(new(-0.31f,-0.20f,-0.38f), new(0.31f,0.38f,0.34f)),
        Box(new(-0.25f,-0.28f,-0.24f), new(0.25f,-0.20f,0.21f)),
        Box(new(-0.21f,0.34f,-0.26f), new(0.21f,0.49f,0.23f)),
        Box(new(-0.42f,-0.10f,-0.21f), new(0.42f,0.29f,0.19f)),
        Box(new(-0.52f,0.20f,-0.25f), new(0.52f,0.39f,0.04f)),
        Box(new(-0.09f,-0.08f,-0.86f), new(0.09f,0.24f,-0.35f))
    );

    private static Aabb Box(Vector3 lo, Vector3 hi) => new(lo, hi-lo);

    internal static Mesh LoadMesh() => PropMesh.Load("res://Props/Pufferfish/pufferfish.glb", Transform3D.Identity);
}
