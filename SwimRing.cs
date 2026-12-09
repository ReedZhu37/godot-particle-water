using Godot;

internal static class SwimRing
{
    private const float RingRadius = 0.47f, TubeRadius = 0.16f, CenterY = 0.045f;
    private const float Outer = RingRadius + TubeRadius, Inner = RingRadius - TubeRadius;
    private const float Side = 0.235f, CornerInner = 0.22f, CornerOuter = 0.445f;

    // Four sides and four corners approximate the tube, leaving the centre open.
    internal static readonly CompoundCollision Collision = new(
        Box( Inner, -Side,  Outer,  Side), Box(-Outer, -Side, -Inner,  Side),
        Box( -Side, Inner,   Side, Outer), Box( -Side,-Outer,   Side,-Inner),
        Box( CornerInner,  CornerInner,  CornerOuter,  CornerOuter),
        Box(-CornerOuter,  CornerInner, -CornerInner,  CornerOuter),
        Box( CornerInner, -CornerOuter,  CornerOuter, -CornerInner),
        Box(-CornerOuter, -CornerOuter, -CornerInner, -CornerInner)
    );

    private static Aabb Box(float x0, float z0, float x1, float z1) =>
        new(new Vector3(x0, CenterY - TubeRadius, z0), new Vector3(x1-x0, 2*TubeRadius, z1-z0));

    internal static Mesh CreateMesh()
    {
        const int segments = 64, tubeSegments = 20;
        var coral = new Color("ff674d").SrgbToLinear();
        var cream = new Color("fff2d7").SrgbToLinear();
        using var surface = new SurfaceTool();
        surface.Begin(Mesh.PrimitiveType.Triangles);
        surface.SetMaterial(new StandardMaterial3D { VertexColorUseAsAlbedo = true, Roughness = 0.35f });

        void AddCrossSection(int segment, Color color)
        {
            float angle = Mathf.Tau * segment / segments;
            var radial = new Vector3(Mathf.Cos(angle), 0, Mathf.Sin(angle));
            var center = radial * RingRadius + Vector3.Up * CenterY;
            for (int j=0; j<tubeSegments; j++) {
                float turn = Mathf.Tau * j / tubeSegments;
                var normal = radial * Mathf.Cos(turn) + Vector3.Up * Mathf.Sin(turn);
                surface.SetColor(color);
                surface.SetNormal(normal);
                surface.AddVertex(center + TubeRadius * normal);
            }
        }

        for (int i=0; i<segments; i++) {
            var color = i % 16 is >= 5 and < 10 ? cream : coral;
            AddCrossSection(i, color);
            AddCrossSection(i+1, color);
            int start = 2 * i * tubeSegments;
            for (int j=0; j<tubeSegments; j++) {
                int a = start + j, b = start + (j+1) % tubeSegments;
                surface.AddIndex(a);
                surface.AddIndex(a+tubeSegments);
                surface.AddIndex(b+tubeSegments);
                surface.AddIndex(a);
                surface.AddIndex(b+tubeSegments);
                surface.AddIndex(b);
            }
        }
        return surface.Commit();
    }
}
