using System.Numerics;

namespace AL_FluidContinuity;

// Mesh index buffers generally put neighboring faces together. The bounds enclose
// the actual posed vertices of each block, so pruning preserves the closest face.
internal sealed class TriangleLookup
{
    private const int BlockSize = 32 * 3;
    private readonly int[] indices;
    private readonly (Vector3 min, Vector3 max)[] blocks;
    private readonly Vector3[] vertices;
    private int lastBlock;

    internal TriangleLookup(int[] indices, Vector3[] vertices)
    {
        this.indices = indices;
        this.vertices = vertices;
        blocks = new (Vector3, Vector3)[(indices.Length + BlockSize - 1) / BlockSize];
    }

    internal void Refit()
    {
        for (int block = 0; block < blocks.Length; block++)
        {
            int first = block * BlockSize, end = Math.Min(first + BlockSize, indices.Length);
            Vector3 min = vertices[indices[first]], max = min;
            for (int i = first + 1; i < end; i++)
            {
                var vertex = vertices[indices[i]];
                min = Vector3.Min(min, vertex);
                max = Vector3.Max(max, vertex);
            }
            blocks[block] = (min, max);
        }
    }

    internal int Find(Vector3 point, ref float best, out Vector3 bary)
    {
        int face = -1;
        bary = default;
        if (blocks.Length == 0) return face;
        int seed = lastBlock;
        Search(seed, point, ref best, ref face, ref bary);
        for (int i = 0; i < blocks.Length; i++)
            if (i != seed) Search(i, point, ref best, ref face, ref bary);
        return face;
    }

    private void Search(int block, Vector3 p, ref float best, ref int face, ref Vector3 bary)
    {
        var (min, max) = blocks[block];
        if (Vector3.DistanceSquared(p, Vector3.Clamp(p, min, max)) > best) return;
        int start = block * BlockSize, end = Math.Min(start + BlockSize, indices.Length);
        for (int i = start; i < end; i += 3)
        {
            var a = vertices[indices[i]];
            var ab = vertices[indices[i + 1]] - a;
            var ac = vertices[indices[i + 2]] - a;
            var cross = Vector3.Cross(ab, ac);
            if (cross.LengthSquared() == 0) continue;
            var weights = ClosestWeights(p - a, ab, ac);
            float distance = Vector3.DistanceSquared(p, a + ab * weights.Y + ac * weights.Z);
            if (!(distance < best)) continue;
            best = distance;
            bary = weights;
            face = i;
            lastBlock = block;
        }
    }

    // Closest point in the triangle's vertex, edge or interior Voronoi region.
    private static Vector3 ClosestWeights(Vector3 ap, Vector3 ab, Vector3 ac)
    {
        float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0) return Vector3.UnitX;
        var bp = ap - ab;
        float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3) return Vector3.UnitY;
        float vc = d1*d4 - d3*d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0)
        { float t = d1 / (d1 - d3); return new(1-t, t, 0); }
        var cp = ap - ac;
        float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6) return Vector3.UnitZ;
        float vb = d5*d2 - d1*d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0)
        { float t = d2 / (d2 - d6); return new(1-t, 0, t); }
        float va = d3*d6 - d5*d4;
        if (va <= 0 && d4 >= d3 && d5 >= d6)
        { float t = (d4 - d3) / (d4 - d3 + d5 - d6); return new(0, 1-t, t); }
        float inv = 1 / (va + vb + vc);
        return new(va*inv, vb*inv, vc*inv);
    }
}
