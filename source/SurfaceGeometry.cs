using UnityEngine;
using Object = UnityEngine.Object;
using N3 = System.Numerics.Vector3;

namespace AL_FluidContinuity;

// Keep a readable snapshot for painting and a separate reduced mesh for Obi.
// Each reduced vertex follows a vertex on the animated, full-resolution surface.
internal sealed class SurfaceGeometry : IDisposable
{
    internal readonly Renderer Source;
    internal readonly Mesh Painted, Collision;
    internal readonly float CellSize;
    private readonly SkinnedMeshRenderer skin;
    private readonly bool ownsPainted;
    private readonly int[] representatives;
    private readonly Vector3[] coarse;
    private int bakedFrame;
    private int sampleFrame = -1;
    private readonly Il2CppSystem.Collections.Generic.List<Vector3> paintVertices = new();
    private N3[] samples;
    private int[] paintTriangles;
    private TriangleLookup paintLookup;

    internal SurfaceGeometry(Renderer source, int faceBudget)
    {
        Source = source;
        skin = source.TryCast<SkinnedMeshRenderer>();
        if (skin != null)
        {
            Painted = new Mesh { name = "Fluid surface pose", hideFlags = HideFlags.DontUnloadUnusedAsset };
            ownsPainted = true;
            Painted.MarkDynamic();
            // The collision and canvas objects inherit this renderer's transform.
            // Compensate for its scale when baking into that same local space.
            skin.BakeMesh(Painted, true);
        }
        else
        {
            Painted = source.GetComponent<MeshFilter>().sharedMesh;
            if (!Painted.isReadable)
            {
                // BakeMesh also provides CPU-readable geometry for an unskinned imported mesh.
                var helper = new GameObject("Fluid static mesh reader");
                try
                {
                    var reader = helper.AddComponent<SkinnedMeshRenderer>();
                    reader.enabled = false; reader.sharedMesh = Painted;
                    Painted = new Mesh { hideFlags = HideFlags.DontUnloadUnusedAsset }; ownsPainted = true; reader.BakeMesh(Painted);
                }
                finally { Object.Destroy(helper); }
            }
        }
        bakedFrame = Time.frameCount;
        if (faceBudget == 0) return;
        try
        {
            var vertices = Painted.vertices.ToArray();
            var bounds = Painted.bounds;
            float length = Mathf.Max(bounds.size.x, bounds.size.y, bounds.size.z);
            if (length <= 0 || vertices.Length == 0) throw new InvalidOperationException("Empty surface mesh: " + source.name);
            var indices = Painted.triangles.ToArray();
            // Coarsen adjacent triangles together to preserve coverage. The bound
            // is on the collider only; painting always uses the posed source mesh.
            int low = 1, high = 16;
            int[] triangles = null;
            while (low <= high)
            {
                int cells = (low + high) / 2;
                float step = length / cells;
                var reduced = Reduce(vertices, indices, bounds.min, step);
                if (reduced.Item3.Length > faceBudget * 3) high = cells - 1;
                else
                {
                    if (reduced.Item3.Length > 0)
                    {
                        (representatives, coarse, triangles) = reduced;
                        CellSize = step;
                    }
                    low = cells + 1;
                }
            }
            if (triangles == null)
            {
                representatives = Enumerable.Range(0, vertices.Length).ToArray();
                coarse = vertices;
                triangles = indices;
                CellSize = length / MathF.Sqrt(faceBudget);
            }
            if (triangles.Length / 3 > faceBudget)
            {
                var limited = new int[faceBudget * 3];
                for (int i = 0; i < faceBudget; i++)
                    Array.Copy(triangles, (int)((long)i * (triangles.Length / 3) / faceBudget) * 3, limited, i * 3, 3);
                triangles = limited;
            }
            Collision = new Mesh { name = "Fluid low-poly collision", hideFlags = HideFlags.DontUnloadUnusedAsset };
            if (coarse.Length > ushort.MaxValue) Collision.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;
            Collision.vertices = coarse;
            Collision.triangles = triangles;
        }
        catch { Dispose(); throw; }
    }
    private static (int[], Vector3[], int[]) Reduce(Vector3[] vertices, int[] indices, Vector3 minimum, float cellSize)
    {
        var clusters = new Dictionary<Vector3Int, int>();
        var sums = new List<Vector3>();
        var counts = new List<int>();
        var remap = new int[vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            var key = Vector3Int.FloorToInt((vertices[i] - minimum) / cellSize);
            if (!clusters.TryGetValue(key, out int index))
            {
                clusters.Add(key, index = sums.Count);
                sums.Add(Vector3.zero); counts.Add(0);
            }
            sums[index] += vertices[i]; counts[index]++; remap[i] = index;
        }
        var representatives = new int[sums.Count];
        var distances = Enumerable.Repeat(float.PositiveInfinity, sums.Count).ToArray();
        var coarse = new Vector3[sums.Count];
        for (int i = 0; i < vertices.Length; i++)
        {
            int k = remap[i];
            float d = (vertices[i] - sums[k] / counts[k]).sqrMagnitude;
            if (d < distances[k]) { distances[k] = d; representatives[k] = i; coarse[k] = vertices[i]; }
        }
        var triangles = new List<int>();
        var unique = new HashSet<(int, int, int)>();
        for (int i = 0; i < indices.Length; i += 3)
        {
            int a = remap[indices[i]], b = remap[indices[i+1]], c = remap[indices[i+2]];
            if (a == b || b == c || c == a) continue;
            int min = Math.Min(a, Math.Min(b,c)), max = Math.Max(a, Math.Max(b,c));
            if (!unique.Add((min, a+b+c-min-max, max))) continue;
            triangles.Add(a); triangles.Add(b); triangles.Add(c);
        }
        return (representatives, coarse, triangles.ToArray());
    }
    internal void Bake()
    {
        if (skin == null || bakedFrame == Time.frameCount) return;
        skin.BakeMesh(Painted, true);
        bakedFrame = Time.frameCount;
    }
    internal unsafe Vector3 SurfacePoint(Vector3 worldPoint)
    {
        int frame = Time.frameCount;
        if (sampleFrame != frame)
        {
            Bake();
            Painted.GetVertices(paintVertices);
            int count = paintVertices.Count;
            if (count == 0) return worldPoint;
            if (samples?.Length != count)
            {
                samples = new N3[count];
                paintTriangles = Painted.triangles.ToArray();
                paintLookup = new TriangleLookup(paintTriangles, samples);
            }
            // The same posed triangles drive all stamps in this frame. Keep the
            // nearest-point search in managed memory, as for attached drops.
            var vertices = (N3*)(paintVertices._items.Pointer + 4 * IntPtr.Size);
            var matrix = Source.transform.localToWorldMatrix;
            for (int i = 0; i < count; i++)
            {
                var vertex = vertices[i];
                samples[i] = new N3(
                    matrix.m00 * vertex.X + matrix.m01 * vertex.Y + matrix.m02 * vertex.Z + matrix.m03,
                    matrix.m10 * vertex.X + matrix.m11 * vertex.Y + matrix.m12 * vertex.Z + matrix.m13,
                    matrix.m20 * vertex.X + matrix.m21 * vertex.Y + matrix.m22 * vertex.Z + matrix.m23);
            }
            paintLookup.Refit();
            sampleFrame = frame;
        }

        float nearest = float.PositiveInfinity;
        int face = paintLookup.Find(new N3(worldPoint.x, worldPoint.y, worldPoint.z), ref nearest, out var weights);
        if (face < 0) return worldPoint;
        var a = samples[paintTriangles[face]];
        var b = samples[paintTriangles[face + 1]];
        var c = samples[paintTriangles[face + 2]];
        var point = a + (b - a) * weights.Y + (c - a) * weights.Z;
        return new Vector3(point.X, point.Y, point.Z);
    }
    internal bool UpdateCollision()
    {
        if (skin == null) return false;
        Bake();
        var vertices = Painted.vertices;
        bool changed = false;
        float tolerance = CellSize * .08f;
        for (int k = 0; k < coarse.Length; ++k)
            if ((vertices[representatives[k]] - coarse[k]).sqrMagnitude > tolerance * tolerance)
            { changed = true; break; }
        if (!changed) return false;
        for (int k = 0; k < coarse.Length; ++k) coarse[k] = vertices[representatives[k]];
        Collision.vertices = coarse;
        Collision.RecalculateBounds();
        return true;
    }
    public void Dispose()
    {
        if (ownsPainted && Painted != null) Object.Destroy(Painted);
        if (Collision != null) Object.Destroy(Collision);
    }
}
