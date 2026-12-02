using Character;
using Obi;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using N3 = System.Numerics.Vector3;

namespace AL_FluidContinuity;

// The collision proxy only identifies the object that was hit. A binding keeps
// the vertices and barycentric coordinates of the actual drawn triangle.
internal sealed class VisibleSurface
{
    private static readonly Dictionary<IntPtr, SurfaceMesh> meshes = new();
    private readonly record struct Candidate(Renderer Renderer, Bounds Bounds);
    private static readonly Dictionary<IntPtr, List<Candidate>> ownerRenderers = new();
    private static readonly Dictionary<IntPtr, List<Candidate>> personRenderers = new();
    private static readonly List<(Renderer renderer, float bound)> candidates = new();
    private static readonly Queue<Renderer> preparation = new();
    private static readonly HashSet<IntPtr> queued = new();
    private static readonly List<IntPtr> invalid = new();
    private readonly SurfaceMesh surface;
    private readonly int i, j, k;
    private readonly Vector3 bary;
    private readonly GroundPose ground;
    private readonly Vector3 groundLocal;
    private static readonly Dictionary<IntPtr, GroundPose> groundPoses = new();
    private sealed class GroundPose
    {
        internal readonly Transform Transform;
        internal Matrix4x4 Matrix;
        internal bool Exists;
        private int sampled = -1;
        internal GroundPose(Transform transform) => Transform = transform;
        internal void Sample()
        {
            if (sampled == Revision) return;
            sampled = Revision;
            Exists = Transform != null;
            if (Exists) Matrix = Transform.localToWorldMatrix;
        }
    }
    internal Renderer Renderer => surface?.Renderer;
    internal bool OnCharacter => surface?.OnCharacter == true;
    internal static bool BelongsTo(Transform root, VisibleSurface face, ObiColliderBase owner)
    {
        var renderer = face?.Renderer;
        return (renderer != null && renderer.transform.IsChildOf(root)) ||
            (owner != null && owner.transform.IsChildOf(root));
    }
    internal static bool BelongsToCharacter(Transform transform)
    {
        var people = Human._list;
        for (int n = 0; people != null && n < people.Count; n++)
        {
            var human = people[n];
            if (Runtime.Alive(human) && transform.IsChildOf(human.Transform)) return true;
        }
        return false;
    }
    internal bool SameMesh(VisibleSurface other) => surface != null && ReferenceEquals(surface, other?.surface);
    internal VisibleSurface Touching(Vector3 point, float radius, bool stationary)
    {
        if (surface == null || !Drawn(surface.Renderer)) return null;
        float squared = radius * radius;
        if (stationary && Read(out var previous) && (previous - point).sqrMagnitude <= squared) return this;
        return Closest(surface.Renderer, point, ref squared);
    }
    internal bool Exists => surface != null ? surface.Matches() : ground.Exists;
    internal static bool Finite(Vector3 point) => float.IsFinite(point.x) && float.IsFinite(point.y) && float.IsFinite(point.z);
    internal static int Revision { get; private set; }
    internal static void NextPose()
    {
        Revision++;
        ownerRenderers.Clear();
        personRenderers.Clear();
    }

    internal static void Prepare(Human human)
    {
        var hit = human.Body?.GetChaHitCtrl();
        foreach (var renderer in human.GameObject.GetComponentsInChildren<Renderer>(false))
        {
            if (!Drawn(renderer) || (hit != null && renderer.transform.IsChildOf(hit.transform)) ||
                WearSurfaces.IsFilmRenderer(renderer)) continue;
            if (meshes.TryGetValue(renderer.Pointer, out var existing) && existing.Matches()) continue;
            if (queued.Add(renderer.Pointer)) preparation.Enqueue(renderer);
        }
    }

    internal static void PrepareNext()
    {
        // Spread the reusable surface/index setup over character-ready frames.
        // Actual contacts still rebake the current pose and use exact triangles.
        if (preparation.Count == 0) return;
        var renderer = preparation.Dequeue();
        queued.Remove(renderer.Pointer);
        if (!Drawn(renderer)) return;
        var posed = GetMesh(renderer);
        if (posed.Update()) posed.Lookup();
    }

    internal static void ReleaseInvalid()
    {
        invalid.Clear();
        foreach (var pair in meshes) if (!pair.Value.Matches()) invalid.Add(pair.Key);
        foreach (var key in invalid) { meshes[key].Dispose(); meshes.Remove(key); }
    }

    private VisibleSurface(SurfaceMesh surface, int i, int j, int k, Vector3 bary)
    {
        this.surface = surface;
        this.i = i; this.j = j; this.k = k;
        this.bary = bary;
    }

    private VisibleSurface(GroundPose pose, Vector3 point)
    {
        ground = pose;
        groundLocal = pose.Transform.InverseTransformPoint(point);
    }

    // Settling only changes who owns this resting drop. Reuse its native floor
    // footprint, including on the invisible H floor shared by distant scenery.
    internal static VisibleSurface Ground(ObiColliderBase owner, Vector3 point)
    {
        if (!groundPoses.TryGetValue(owner.Pointer, out var pose) || pose.Transform == null)
            groundPoses[owner.Pointer] = pose = new GroundPose(owner.transform);
        return new VisibleSurface(pose, point);
    }

    internal bool Read(out Vector3 center)
    {
        center = default;
        if (surface == null)
        {
            ground.Sample();
            if (!ground.Exists) return false;
            ref var m = ref ground.Matrix;
            var v = groundLocal;
            center = new Vector3(
                m.m00*v.x + m.m01*v.y + m.m02*v.z + m.m03,
                m.m10*v.x + m.m11*v.y + m.m12*v.z + m.m13,
                m.m20*v.x + m.m21*v.y + m.m22*v.z + m.m23);
            return Finite(center);
        }
        if (!surface.Update()) return false;
        center = surface.Point(i,j,k,bary);
        return Finite(center);
    }

    private static bool Drawn(Renderer r)
    {
        if (r == null || !r.enabled || r.forceRenderingOff || !r.gameObject.activeInHierarchy ||
            r.shadowCastingMode == ShadowCastingMode.ShadowsOnly) return false;
        return r.TryCast<SkinnedMeshRenderer>() != null || r.TryCast<MeshRenderer>() != null;
    }

    internal static VisibleSurface Bind(ObiColliderBase owner, Vector3 point, float reach)
    {
        float best = reach * reach;
        var hair = WearSurfaces.VisibleRenderer(owner);
        if (hair != null && Drawn(hair)) return Closest(hair, point, ref best);
        if (!ownerRenderers.TryGetValue(owner.Pointer, out var renderers))
            ownerRenderers[owner.Pointer] = renderers = RenderersFor(owner);
        return Search(renderers, point, ref best);
    }

    private static VisibleSurface Search(List<Candidate> renderers, Vector3 point, ref float best)
    {
        candidates.Clear();
        foreach (var item in renderers)
        {
            float distance = item.Bounds.SqrDistance(point);
            if (distance <= best) candidates.Add((item.Renderer, distance));
        }
        candidates.Sort(static (a,b) => a.bound.CompareTo(b.bound));
        VisibleSurface result = null;
        foreach (var (r, bound) in candidates)
        {
            if (bound > best) break;
            var selected = Closest(r, point, ref best);
            if (selected != null) result = selected;
        }
        return result;
    }

    private static List<Candidate> RenderersFor(ObiColliderBase owner)
    {
        var result = new List<Candidate>();
        var tr = owner.transform;
        var people = Human._list;
        for (int i = 0; people != null && i < people.Count; i++)
        {
            var human = people[i];
            if (!Runtime.Alive(human) || !tr.IsChildOf(human.Transform)) continue;
            if (personRenderers.TryGetValue(human.Pointer, out var existing)) return existing;
            var hit = human.Body?.GetChaHitCtrl();
            foreach (var r in human.GameObject.GetComponentsInChildren<Renderer>(false))
            {
                if (!Drawn(r) || (hit != null && r.transform.IsChildOf(hit.transform)) || WearSurfaces.IsFilmRenderer(r)) continue;
                result.Add(new(r, r.bounds));
            }
            personRenderers[human.Pointer] = result;
            return result;
        }

        for (var branch = tr; branch != null && result.Count == 0; branch = branch.parent)
        {
            if (branch.GetComponent<AL.H.HScene>() != null) break;
            foreach (var r in branch.GetComponentsInChildren<Renderer>(false))
                if (Drawn(r)) result.Add(new(r, r.bounds));
        }
        if (result.Count == 0)
        {
            foreach (var r in Object.FindObjectsOfType<Renderer>())
                if (Drawn(r) && !WearSurfaces.IsFilmRenderer(r) && r.GetComponentInParent<SkinnedCollisionHelper>() == null)
                    result.Add(new(r, r.bounds));
        }
        return result;
    }

    private static VisibleSurface Closest(Renderer renderer, Vector3 point, ref float best)
    {
        var posed = GetMesh(renderer);
        if (!posed.Update()) return null;
        // Renderer bounds often cover the character's entire animation range.
        // A baked pose is much tighter: avoid building an index for every
        // distant garment just because their renderer bounds overlap the hit.
        if (posed.Bounds.SqrDistance(point) > best) return null;
        int face = posed.Lookup().Find(new N3(point.x, point.y, point.z), ref best, out var bary);
        var indices = posed.Triangles;
        return face < 0 ? null : new VisibleSurface(posed, indices[face], indices[face+1], indices[face+2],
            new Vector3(bary.X, bary.Y, bary.Z));
    }

    private static SurfaceMesh GetMesh(Renderer renderer)
    {
        if (!meshes.TryGetValue(renderer.Pointer, out var posed) || !posed.Matches())
        {
            posed?.Dispose();
            meshes[renderer.Pointer] = posed = new SurfaceMesh(renderer);
        }
        return posed;
    }

    private sealed class SurfaceMesh
    {
        internal readonly Renderer Renderer;
        internal readonly bool OnCharacter;
        private readonly SkinnedMeshRenderer skin;
        private readonly MeshFilter filter;
        private readonly Mesh original;
        private Mesh baked;
        private readonly Il2CppSystem.Collections.Generic.List<Vector3> vertices = new();
        private IntPtr localData;
        private Matrix4x4 matrix;
        private N3[] world;
        private TriangleLookup lookup;
        private Matrix4x4 indexedMatrix;
        private int revision = -1, worldRevision = -1;
        private bool disposed;
        private Bounds localBounds;
        internal Bounds Bounds;
        internal int[] Triangles;
        internal SurfaceMesh(Renderer renderer)
        {
            Renderer = renderer;
            OnCharacter = BelongsToCharacter(renderer.transform);
            skin = renderer.TryCast<SkinnedMeshRenderer>();
            filter = skin == null ? renderer.GetComponent<MeshFilter>() : null;
            original = skin != null ? skin.sharedMesh : filter?.sharedMesh;
        }
        internal bool Matches() => !disposed && Renderer != null && original != null &&
            (skin != null ? skin.sharedMesh : filter?.sharedMesh) == original;
        internal bool Update()
        {
            if (revision == Revision) return localData != IntPtr.Zero;
            revision = Revision;
            if (!Matches()) { localData = IntPtr.Zero; return false; }
            matrix = Renderer.localToWorldMatrix;
            if (skin == null && localData != IntPtr.Zero) { UpdateBounds(); return true; }
            var readable = original;
            if (skin != null)
            {
                // Unity's scene cleanup can destroy the native asset while its
                // managed wrapper is still non-null. Keep owned bake targets
                // until Dispose, and use Unity's lifetime-aware null check.
                if (baked == null) baked = new Mesh { name = "Fluid attachment surface", hideFlags = HideFlags.DontUnloadUnusedAsset };
                skin.BakeMesh(baked, true);
                readable = baked;
            }
            else if (!readable.isReadable)
            {
                // Bake through Unity to obtain a readable copy of an imported rigid mesh.
                if (baked == null)
                {
                    var temp = new GameObject("Fluid rigid mesh reader");
                    try
                    {
                        var reader = temp.AddComponent<SkinnedMeshRenderer>();
                        reader.enabled = false; reader.sharedMesh = original;
                        baked = new Mesh { hideFlags = HideFlags.DontUnloadUnusedAsset }; reader.BakeMesh(baked);
                    }
                    finally { Object.Destroy(temp); }
                }
                readable = baked;
            }
            localBounds = readable.bounds;
            UpdateBounds();
            readable.GetVertices(vertices);
            localData = vertices.Count == 0 ? IntPtr.Zero : vertices._items.Pointer + 4 * IntPtr.Size;
            return localData != IntPtr.Zero;
        }
        private void UpdateBounds()
        {
            var e = localBounds.extents;
            Bounds = new Bounds(matrix.MultiplyPoint3x4(localBounds.center), new Vector3(
                MathF.Abs(matrix.m00)*e.x + MathF.Abs(matrix.m01)*e.y + MathF.Abs(matrix.m02)*e.z,
                MathF.Abs(matrix.m10)*e.x + MathF.Abs(matrix.m11)*e.y + MathF.Abs(matrix.m12)*e.z,
                MathF.Abs(matrix.m20)*e.x + MathF.Abs(matrix.m21)*e.y + MathF.Abs(matrix.m22)*e.z) * 2);
        }
        private N3 ToWorld(N3 v) => new(
            matrix.m00*v.X + matrix.m01*v.Y + matrix.m02*v.Z + matrix.m03,
            matrix.m10*v.X + matrix.m11*v.Y + matrix.m12*v.Z + matrix.m13,
            matrix.m20*v.X + matrix.m21*v.Y + matrix.m22*v.Z + matrix.m23);

        internal unsafe Vector3 Point(int i, int j, int k, Vector3 bary)
        {
            var v = (N3*)localData;
            var p = ToWorld(v[i]*bary.x + v[j]*bary.y + v[k]*bary.z);
            return new Vector3(p.X, p.Y, p.Z);
        }

        internal unsafe TriangleLookup Lookup()
        {
            if (worldRevision == revision || (lookup != null && skin == null && indexedMatrix.Equals(matrix))) return lookup;
            if (Triangles == null)
            {
                var readable = baked != null ? baked : original;
                var indices = new List<int>();
                for (int sub = 0; sub < readable.subMeshCount; sub++)
                    if (readable.GetTopology(sub) == MeshTopology.Triangles) indices.AddRange(readable.GetTriangles(sub).ToArray());
                Triangles = indices.ToArray();
            }
            if (world == null || world.Length != vertices.Count)
            {
                world = new N3[vertices.Count];
                lookup = new TriangleLookup(Triangles, world);
            }
            var local = (N3*)localData;
            for (int n = 0; n < world.Length; n++) world[n] = ToWorld(local[n]);
            lookup.Refit();
            worldRevision = revision;
            indexedMatrix = matrix;
            return lookup;
        }
        internal void Dispose()
        {
            disposed = true;
            localData = IntPtr.Zero;
            if (baked != null) Object.Destroy(baked);
        }
    }

    internal static void Clear()
    {
        foreach (var mesh in meshes.Values) mesh.Dispose();
        meshes.Clear();
        preparation.Clear();
        queued.Clear();
        invalid.Clear();
        groundPoses.Clear();
        ownerRenderers.Clear();
        personRenderers.Clear();
        candidates.Clear();
    }
}
