using UnityEngine;

namespace AL_FluidContinuity;

// AL's hit mesh is skinned separately from Obi's collision-detection snapshot.
// Its own bind-space weights keep a material point on the character between physics ticks.
internal sealed class PosedCollisionMesh
{
    private readonly record struct Weight(int Bone, Vector3 Local, float Amount);
    private readonly Weight[][] weights;
    private readonly Transform[] bones;
    private readonly Matrix4x4[] matrices;
    private readonly int[] bonePose, vertexPose;
    internal readonly SkinnedCollisionHelper Source;
    internal readonly Mesh Mesh;
    internal readonly Vector3[] World;
    internal readonly int[] Triangles;
    internal Bounds Bounds;
    private int sampled = -1;

    internal PosedCollisionMesh(SkinnedCollisionHelper source)
    {
        Source = source;
        Mesh = source._meshCalc;
        World = new Vector3[Mesh.vertexCount];
        Triangles = Mesh.triangles.ToArray();
        var nodes = source._nodeWeights;
        bones = new Transform[nodes.Length];
        matrices = new Matrix4x4[nodes.Length];
        bonePose = new int[nodes.Length];
        vertexPose = new int[World.Length];
        Array.Fill(bonePose, -1);
        Array.Fill(vertexPose, -1);
        var byVertex = new List<Weight>[World.Length];
        for (int n = 0; n < nodes.Length; n++)
        {
            var node = nodes[n];
            bones[n] = node.Transform;
            var values = node.Weights;
            for (int i = 0; i < values.Count; i++)
            {
                var w = values[i];
                (byVertex[w.Index] ??= new()).Add(new(n, w.LocalPosition, w.Weight));
            }
        }
        weights = Array.ConvertAll(byVertex, list => list?.ToArray() ?? Array.Empty<Weight>());
    }

    internal bool Vertex(int vertex, int revision)
    {
        if (vertexPose[vertex] == revision) return true;
        float x = 0, y = 0, z = 0;
        foreach (var w in weights[vertex])
        {
            if (bonePose[w.Bone] != revision)
            {
                var bone = bones[w.Bone];
                if (bone == null) return false;
                matrices[w.Bone] = bone.localToWorldMatrix;
                bonePose[w.Bone] = revision;
            }
            ref var m = ref matrices[w.Bone];
            var v = w.Local;
            x += (m.m00*v.x + m.m01*v.y + m.m02*v.z + m.m03) * w.Amount;
            y += (m.m10*v.x + m.m11*v.y + m.m12*v.z + m.m13) * w.Amount;
            z += (m.m20*v.x + m.m21*v.y + m.m22*v.z + m.m23) * w.Amount;
        }
        World[vertex] = new Vector3(x, y, z);
        vertexPose[vertex] = revision;
        return true;
    }

    internal bool Sample(int revision)
    {
        if (Source == null || Source._meshCalc != Mesh || World.Length == 0) return false;
        if (sampled == revision) return true;
        for (int i = 0; i < World.Length; i++) if (!Vertex(i, revision)) return false;
        Bounds = new Bounds(World[0], Vector3.zero);
        for (int i = 1; i < World.Length; i++) Bounds.Encapsulate(World[i]);
        sampled = revision;
        return true;
    }
}
