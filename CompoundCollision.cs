using Godot;
using System;

internal enum BodyShape { Cube, Duck, SwimRing, Pufferfish, Starfish, Coral, Sailboat }

internal sealed class CompoundCollision
{
    // Matches the collision_boxes array in Fluid.glsl.
    internal const int MaxBoxes = 8;
    internal Aabb Bounds { get; }
    private readonly Aabb[] _boxes;
    private readonly int _sampleCount;
    private readonly float _volume, _inverseInertia;

    internal CompoundCollision(params Aabb[] boxes)
    {
        _boxes = boxes;
        Bounds = boxes[0];
        foreach (var box in boxes) Bounds = Bounds.Merge(box);
        var cell = Bounds.Size / 4;
        float squaredRadius = 0;
        // Match the GPU's 4 x 4 x 4 lattice and count overlapping parts once.
        for (int z=0; z<4; z++)
        for (int y=0; y<4; y++)
        for (int x=0; x<4; x++) {
            var point = Bounds.Position + cell * new Vector3(x+0.5f,y+0.5f,z+0.5f);
            if (!OverlapsSphere(point,0)) continue;
            _sampleCount++;
            squaredRadius += point.LengthSquared();
        }

        _volume = _sampleCount * cell.X * cell.Y * cell.Z;
        _inverseInertia = 1.5f / (squaredRadius / _sampleCount + cell.LengthSquared() / 12);
    }

    internal static CompoundCollision? For(BodyShape shape) => shape switch {
        BodyShape.Duck => DuckCollision.Shape,
        BodyShape.SwimRing => SwimRing.Collision,
        BodyShape.Pufferfish => Pufferfish.Collision,
        BodyShape.Starfish => OceanProps.Starfish,
        BodyShape.Coral => OceanProps.Coral,
        BodyShape.Sailboat => OceanProps.Sailboat,
        _ => null
    };

    internal bool OverlapsSphere(Vector3 center, float radius)
    {
        foreach (var box in _boxes) {
            if (radius == 0 ? box.HasPoint(center) : center.DistanceSquaredTo(center.Clamp(box.Position, box.End)) < radius*radius)
                return true;
        }
        return false;
    }

    internal void Write(Span<float> data)
    {
        static void WriteVector(Span<float> target, Vector3 value, float w = 0)
        {
            target[0]=value.X; target[1]=value.Y; target[2]=value.Z; target[3]=w;
        }
        WriteVector(data, Bounds.Position, _boxes.Length);
        WriteVector(data[4..], Bounds.End, _sampleCount);
        data[8] = Bounds.Position.Abs().Max(Bounds.End.Abs()).Length();
        data[9] = _volume;
        data[10] = _inverseInertia;
        for (int i=0; i<_boxes.Length; i++) {
            WriteVector(data[(12+8*i)..], _boxes[i].GetCenter());
            WriteVector(data[(16+8*i)..], _boxes[i].Size * 0.5f);
        }
    }
}
