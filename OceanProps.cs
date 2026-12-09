using Godot;

internal static class OceanProps
{
    internal static Mesh LoadStarfish() => PropMesh.Load("res://Props/Starfish/starfish.glb",
        new Transform3D(new Basis(Vector3.Right,Mathf.Pi/2).Scaled(Vector3.One*5), new Vector3(-0.019f,0,0.006f)));

    internal static Mesh LoadCoral() => PropMesh.Load("res://Props/Coral/coral.glb",
        new Transform3D(Basis.Identity.Scaled(Vector3.One*0.12f), new Vector3(0,0.19f,0)));

    internal static Mesh LoadSailboat() => PropMesh.Load("res://Props/Sailboat/sailboat.glb",
        new Transform3D(Basis.Identity.Scaled(Vector3.One*1.65f), new Vector3(0,0.68f,0)));

    internal static Basis PlacementBasis(BodyShape shape) => shape == BodyShape.Sailboat
        ? new Basis(Vector3.Up,-Mathf.Pi/3) : Basis.Identity;

    // The stepped arms leave gaps between the tips for picking and particle contact.
    internal static readonly CompoundCollision Starfish = new(
        Box(new(-0.16f,-0.038f,-0.18f), new(0.17f,0.089f,0.17f)),
        Box(new(-0.31f,-0.045f,-0.32f), new(-0.09f,0.054f,-0.10f)),
        Box(new(-0.44f,-0.046f,-0.48f), new(-0.22f,0.043f,-0.27f)),
        Box(new(0.07f,-0.038f,-0.36f), new(0.23f,0.057f,-0.12f)),
        Box(new(0.15f,-0.033f,-0.51f), new(0.30f,0.041f,-0.31f)),
        Box(new(-0.52f,-0.047f,-0.03f), new(-0.13f,0.050f,0.16f)),
        Box(new(0.14f,-0.038f,-0.03f), new(0.52f,0.050f,0.16f)),
        Box(new(-0.09f,-0.041f,0.14f), new(0.10f,0.058f,0.51f))
    );

    internal static readonly CompoundCollision Coral = new(
        Box(new(-0.39f,-0.211f,-0.40f), new(0.42f,0.44f,0.38f)),
        Box(new(-0.55f,-0.08f,-0.32f), new(-0.36f,0.37f,0.31f)),
        Box(new(0.38f,-0.08f,-0.32f), new(0.56f,0.37f,0.31f)),
        Box(new(-0.34f,-0.07f,-0.573f), new(0.40f,0.39f,-0.36f)),
        Box(new(-0.33f,-0.07f,0.35f), new(0.39f,0.39f,0.526f)),
        Box(new(-0.34f,0.41f,-0.41f), new(0.38f,0.52f,0.36f))
    );

    // A low centre of mass and thin sail parts keep the buoyancy samples concentrated in the hull.
    internal static readonly CompoundCollision Sailboat = new(
        Box(new(-0.25f,-0.145f,-0.53f), new(0.25f,0.13f,0.56f)),
        Box(new(-0.356f,-0.087f,-0.40f), new(0.356f,0.11f,0.34f)),
        Box(new(-0.13f,-0.12f,-0.744f), new(0.13f,0.11f,-0.49f)),
        Box(new(-0.12f,-0.11f,0.53f), new(0.12f,0.14f,0.744f)),
        Box(new(-0.075f,0.10f,-0.44f), new(0.075f,0.84f,0.52f)),
        Box(new(-0.045f,0.79f,-0.54f), new(0.045f,1.31f,0.22f)),
        Box(new(-0.025f,1.28f,-0.60f), new(0.025f,1.505f,-0.41f))
    );

    private static Aabb Box(Vector3 lo, Vector3 hi) => new(lo, hi-lo);
}
