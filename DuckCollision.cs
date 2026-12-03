using Godot;
using System;

internal static class DuckCollision
{
    // Fitted to the GLB in the same 0.86-unit frame used to render it.
    internal static readonly Vector3 CenterOfMass = new(0, -0.345f, -0.028f);
    internal const int BoxCount = 8;
    private static readonly Aabb[] Boxes = {
        Box(new(-0.217f,-0.409f,-0.307f), new(0.217f,-0.314f,0.335f)), // Flat base
        Box(new(-0.290f,-0.355f,-0.257f), new(0.290f,-0.128f,0.252f)), // Body
        Box(new(-0.159f,-0.371f, 0.222f), new(0.159f,-0.100f,0.427f)), // Breast
        Box(new(-0.117f,-0.365f,-0.424f), new(0.117f, 0.055f,-0.228f)), // Tail
        Box(new(-0.132f,-0.161f,-0.099f), new(0.132f, 0.106f,0.217f)), // Neck
        Box(new(-0.178f, 0.033f,-0.140f), new(0.178f, 0.335f,0.256f)), // Head
        Box(new(-0.107f, 0.282f,-0.072f), new(0.107f, 0.407f,0.209f)), // Crown
        Box(new(-0.120f, 0.087f, 0.207f), new(0.120f, 0.263f,0.416f))  // Beak
    };
    internal static readonly Aabb Bounds;
    private static readonly int SampleCount;
    private static readonly float Volume, InverseInertia;

    static DuckCollision()
    {
        Bounds = Boxes[0];
        foreach (var box in Boxes) Bounds = Bounds.Merge(box);
        var cell = Bounds.Size / 4;
        float squaredRadius = 0;
        // Match the GPU's 4 x 4 x 4 lattice and count the compound's overlapping parts once.
        for (int z=0; z<4; z++)
        for (int y=0; y<4; y++)
        for (int x=0; x<4; x++) {
            var point = Bounds.Position + cell * new Vector3(x+0.5f,y+0.5f,z+0.5f);
            if (!OverlapsSphere(point,0)) continue;
            SampleCount++;
            squaredRadius += point.LengthSquared();
        }
        Volume = SampleCount * cell.X * cell.Y * cell.Z;
        InverseInertia = 1.5f / (squaredRadius / SampleCount + cell.LengthSquared() / 12);
    }

    private static Aabb Box(Vector3 lo, Vector3 hi) => new(lo - CenterOfMass, hi - lo);

    internal static bool OverlapsSphere(Vector3 center, float radius)
    {
        foreach (var box in Boxes) {
            if (radius == 0 ? box.HasPoint(center) : center.DistanceSquaredTo(center.Clamp(box.Position, box.End)) < radius*radius)
                return true;
        }
        return false;
    }

    internal static void Write(Span<float> data)
    {
        static void WriteVector(Span<float> target, Vector3 value, float w = 0)
        {
            target[0]=value.X; target[1]=value.Y; target[2]=value.Z; target[3]=w;
        }
        WriteVector(data, Bounds.Position, BoxCount);
        WriteVector(data[4..], Bounds.End, SampleCount);
        data[8] = Bounds.Position.Abs().Max(Bounds.End.Abs()).Length();
        data[9] = Volume;
        data[10] = InverseInertia;
        for (int i=0; i<Boxes.Length; i++) {
            WriteVector(data[(12+8*i)..], Boxes[i].GetCenter());
            WriteVector(data[(16+8*i)..], Boxes[i].Size * 0.5f);
        }
    }
}
