using Godot;

internal static class PropMesh
{
    internal static Mesh Load(string path, Transform3D pose)
    {
        var scene = GD.Load<PackedScene>(path).Instantiate();
        var mesh = new ArrayMesh();
        Append(scene, pose, mesh);
        scene.Free();
        return mesh;
    }

    // Bake the imported scene hierarchy into one MultiMesh-compatible mesh, preserving its materials.
    private static void Append(Node node, Transform3D parent, ArrayMesh mesh)
    {
        var transform = node is Node3D spatial ? parent * spatial.Transform : parent;
        if (node is MeshInstance3D { Mesh: Mesh source } part) {
            for (int i=0; i<source.GetSurfaceCount(); i++) {
                using var surface = new SurfaceTool();
                surface.AppendFrom(source, i, transform);
                surface.SetMaterial(part.GetActiveMaterial(i));
                surface.Commit(mesh);
            }
        }
        foreach (var child in node.GetChildren()) Append(child, transform, mesh);
    }
}
