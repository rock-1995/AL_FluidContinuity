using Obi;
using Unity.Mathematics;
using UnityEngine;

namespace AL_FluidContinuity;

// Work with the registered Obi geometry. PhysX ClosestPoint cannot project onto AL's
// non-convex body meshes, and querying only contacts of P would miss a nearer floor.
internal sealed class TrailSurfaces
{
    internal readonly record struct Pose(Vector3 Position, Quaternion Rotation, Vector3 Scale)
    {
        internal Matrix4x4 Matrix => Matrix4x4.TRS(Position, Rotation, Scale);

        internal static Pose Of(AffineTransform t) => new(t.translation, t.rotation, t.scale);
        internal static Pose Mix(Pose a, Pose b, float t) => new(Vector3.Lerp(a.Position, b.Position, t),
            Quaternion.Slerp(a.Rotation, b.Rotation, t), Vector3.Lerp(a.Scale, b.Scale, t));
    }

    internal struct Hit
    {
        internal ObiColliderBase Owner;
        internal Vector3 Point;
        internal Vector3 QueryInCurrentPose;
    }

    private struct Entry
    {
        internal ObiColliderBase Owner;
        internal ColliderShape Shape;
        internal Pose Before, Now;
    }

    private readonly Dictionary<IntPtr, Pose> previous = new();
    private readonly List<Entry> entries = new();
    private readonly Stack<int> nodes = new();
    private ObiColliderWorld world;
    private bool sampled;
    private readonly Dictionary<IntPtr, PosedCollisionMesh> skins = new();
    private int revision;
    internal void NextPose() => revision++;
    internal void Clear()
    {
        entries.Clear();
        previous.Clear();
        skins.Clear();
        sampled = false;
    }

    internal void Begin()
    {
        world = ObiColliderWorld.GetInstance();
        NextPose();
        entries.Clear();
        if (!sampled)
            previous.Clear();
        sampled = false;
    }

    internal void Sample()
    {
        var handles = world.colliderHandles;
        for (int i = 0, count = handles.Count; i < count; i++)
        {
            var owner = handles[i]?.owner;
            if (!Usable(owner, out var shape))
                continue;
            var now = Pose.Of(world.colliderTransforms[i]);
            var before = previous.TryGetValue(owner.Pointer, out var old) ? old : now;
            entries.Add(new Entry { Owner = owner, Shape = shape, Before = before, Now = now });
        }

        previous.Clear();
        foreach (var e in entries)
            previous[e.Owner.Pointer] = e.Now;
        sampled = true;
    }

    internal bool Usable(ObiColliderBase owner, out ColliderShape shape)
    {
        shape = default;
        if (owner == null || !owner.isActiveAndEnabled)
            return false;
        var handle = owner.shapeHandle;
        if (handle == null || !handle.isValid || (uint)handle.index >= world.colliderShapes.count)
            return false;
        if (!owner.wasUnityColliderEnabled)
            return false;
        shape = world.colliderShapes[handle.index];
        return !shape.isTrigger;
    }

    private PosedCollisionMesh Skin(ObiColliderBase owner)
    {
        if (!skins.TryGetValue(owner.Pointer, out var skin) || (skin != null && skin.Source?._meshCalc != skin.Mesh))
        {
            var helper = owner.GetComponent<SkinnedCollisionHelper>();
            if (helper != null && (helper._nodeWeights == null || helper._meshCalc == null)) return null;
            skin = helper == null ? null : new PosedCollisionMesh(helper);
            skins[owner.Pointer] = skin;
        }
        return skin != null && skin.Sample(revision) ? skin : null;
    }

    internal Hit On(ObiColliderBase owner, Vector3 p)
    {
        if (!Usable(owner, out var shape)) return default;
        var pose = Pose.Of(world.colliderTransforms[owner.shapeHandle.index]);
        var e = new Entry { Owner = owner, Shape = shape, Before = pose, Now = pose };
        float limit = float.PositiveInfinity;
        return Project(p, e, pose, ref limit);
    }

    internal Hit Nearest(Vector3 p, float time, int filter, ObiColliderBase reference, float reach)
    {
        float best = reach * reach;
        Hit hit = default;
        // Test A's owner first as a distance bound; every eligible collider can beat it.
        foreach (var e in entries)
            if (e.Owner == reference)
            {
                Project(e);
                break;
            }

        foreach (var e in entries)
            if (e.Owner != reference)
                Project(e);
        return hit;
        void Project(Entry e)
        {
            if (!TrailStep.FiltersMatch(filter, e.Shape.filter))
                return;
            var pose = Pose.Mix(e.Before, e.Now, time);
            if (e.Before == e.Now && (e.Shape.type != ColliderShape.ShapeType.TriangleMesh || Skin(e.Owner) == null))
            {
                var aabb = world.colliderAabbs[e.Owner.shapeHandle.index];
                var bounds = new Bounds(aabb.center, aabb.size);
                // Negative thickness can shrink a native AABB inside its source surface.
                if (e.Shape.contactOffset < 0)
                    bounds.Expand(-2 * e.Shape.contactOffset);
                if (bounds.SqrDistance(p) > best)
                    return;
            }

            float limit = best;
            var candidate = this.Project(p, e, pose, ref limit);

            if (limit < best)
            {
                best = limit;
                hit = candidate;
                // The event position is in the crossing-time pose. Visible meshes
                // are sampled at the end of the step, after this object moved.
                hit.QueryInCurrentPose = pose == e.Now ? p
                    : e.Now.Matrix.MultiplyPoint3x4(pose.Matrix.inverse.MultiplyPoint3x4(p));
            }
        }
    }

    private Hit Project(Vector3 p, Entry entry, Pose pose, ref float best)
    {
        var hit = new Hit { Owner = entry.Owner };
        float before = best;
        switch (entry.Shape.type)
        {
            case ColliderShape.ShapeType.TriangleMesh:
                var skin = Skin(entry.Owner);
                if (skin == null) Mesh(p, entry.Shape, pose, ref best, ref hit);
                else if (pose != entry.Now || skin.Bounds.SqrDistance(p) <= best)
                {
                    var t = skin.Triangles;
                    var v = skin.World;
                    bool moved = pose != entry.Now;
                    var atCrossing = moved ? pose.Matrix * entry.Now.Matrix.inverse : Matrix4x4.identity;
                    for (int n = 0; n < t.Length; n += 3)
                    {
                        int i = t[n], j = t[n+1], k = t[n+2];
                        if (moved)
                            Triangle(p, atCrossing.MultiplyPoint3x4(v[i]), atCrossing.MultiplyPoint3x4(v[j]),
                                atCrossing.MultiplyPoint3x4(v[k]), ref best, ref hit);
                        else Triangle(p, v[i], v[j], v[k], ref best, ref hit);
                    }
                }
                break;
            case ColliderShape.ShapeType.Heightmap: Terrain(p, entry, pose, ref best, ref hit); break;
            case ColliderShape.ShapeType.EdgeMesh: Edges(p, entry.Shape, pose, ref best, ref hit); break;
            default: Primitive(p, entry.Shape, pose, ref best, ref hit); break;
        }
        return best < before ? hit : default;
    }

    private static float4 V4(Vector4 p) => new(p.x, p.y, p.z, p.w);
    private static Vector3 V3(float4 p) => new(p.x, p.y, p.z);
    private void Primitive(Vector3 p, ColliderShape s, Pose pose, ref float best, ref Hit hit)
    {
        var shape = new BurstColliderShape
        {
            center = V4(s.center),
            size = V4(s.size),
            type = s.type,
            flags = s.flags,
            dataIndex = s.dataIndex
        };
        var q = pose.Rotation;
        var frame = new BurstAffineTransform(V4(pose.Position), new quaternion(q.x, q.y, q.z, q.w), V4(pose.Scale));
        var point = V4(p);
        var projection = new BurstLocalOptimization.SurfacePoint();
        // Rank the actual faces. Obi's collision padding is not a visible surface.
        switch (s.type)
        {
            case ColliderShape.ShapeType.Box:
                new BurstBox
                {
                    shape = shape,
                    colliderToSolver = frame
                }.Evaluate(point, default, quaternion.identity, ref projection);
                break;
            case ColliderShape.ShapeType.Sphere:
                new BurstSphere
                {
                    shape = shape,
                    colliderToSolver = frame
                }.Evaluate(point, default, quaternion.identity, ref projection);
                break;
            case ColliderShape.ShapeType.Capsule:
                new BurstCapsule
                {
                    shape = shape,
                    colliderToSolver = frame
                }.Evaluate(point, default, quaternion.identity, ref projection);
                break;
            case ColliderShape.ShapeType.SignedDistanceField:
                if (s.dataIndex < 0)
                    return;
                var fields = world.distanceFieldContainer;
                new BurstDistanceField
                {
                    shape = shape,
                    colliderToSolver = frame,
                    distanceFieldHeaders = fields.headers.AsNativeArray<DistanceFieldHeader>(),
                    dfNodes = fields.dfNodes.AsNativeArray<BurstDFNode>()
                }.Evaluate(point, default, quaternion.identity, ref projection);
                break;
            default:
                return;
        }

        var foot = V3(projection.point);
        var normal = V3(projection.normal).normalized;
        float d = (foot - p).sqrMagnitude;
        if (d < best && normal.sqrMagnitude > 0)
        {
            best = d;
            hit.Point = foot;
        }
    }

    private void Mesh(Vector3 p, ColliderShape shape, Pose pose, ref float best, ref Hit hit)
    {
        var mesh = world.triangleMeshContainer;
        if ((uint)shape.dataIndex >= mesh.headers.count)
            return;
        var h = mesh.headers[shape.dataIndex];
        if (h.nodeCount == 0)
            return;
        var m = pose.Matrix;
        var local = m.inverse.MultiplyPoint3x4(p);
        var tree = mesh.bihNodes;
        var triangles = mesh.triangles;
        var vertices = mesh.vertices;
        nodes.Clear();
        nodes.Push(0);
        while (nodes.Count > 0)
        {
            var node = tree[h.firstNode + nodes.Pop()];
            if (node.firstChild >= 0)
            {
                int axis = node.axis;
                float left = Math.Max(0, local[axis] - node.min) * Math.Abs(pose.Scale[axis]);
                float right = Math.Max(0, node.max - local[axis]) * Math.Abs(pose.Scale[axis]);
                bool nearerLeft = left <= right;
                if ((nearerLeft ? right * right : left * left) <= best)
                    nodes.Push(node.firstChild + (nearerLeft ? 1 : 0));
                if ((nearerLeft ? left * left : right * right) <= best)
                    nodes.Push(node.firstChild + (nearerLeft ? 0 : 1));
                continue;
            }

            for (int n = node.start; n < node.start + node.count; n++)
            {
                var t = triangles[h.firstTriangle + n];
                var a = m.MultiplyPoint3x4(vertices[h.firstVertex + t.i1]);
                var b = m.MultiplyPoint3x4(vertices[h.firstVertex + t.i2]);
                var c = m.MultiplyPoint3x4(vertices[h.firstVertex + t.i3]);
                Triangle(p, a, b, c, ref best, ref hit);
            }
        }
    }

    private static bool Triangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c, ref float best, ref Hit hit)
    {
        var face = Vector3.Cross(b - a, c - a);
        if (face.sqrMagnitude == 0)
            return false;
        ObiUtils.NearestPointOnTri(ref a, ref b, ref c, ref p, out var foot);
        float d = (p - foot).sqrMagnitude;
        if (d >= best)
            return false;
        hit.Point = foot;
        best = d;
        return true;
    }

    private void Edges(Vector3 p, ColliderShape shape, Pose pose, ref float best, ref Hit hit)
    {
        var mesh = world.edgeMeshContainer;
        if ((uint)shape.dataIndex >= mesh.headers.count)
            return;
        var h = mesh.headers[shape.dataIndex];
        var m = pose.Matrix;
        for (int n = 0; n < h.edgeCount; n++)
        {
            var e = mesh.edges[h.firstEdge + n];
            var a = m.MultiplyPoint3x4(mesh.vertices[h.firstVertex + e.i1]);
            var b = m.MultiplyPoint3x4(mesh.vertices[h.firstVertex + e.i2]);
            var ab = b - a;
            if (ab.sqrMagnitude == 0)
                continue;
            var foot = a + ab * Mathf.Clamp01(Vector3.Dot(p - a, ab) / ab.sqrMagnitude);
            float d = (p - foot).sqrMagnitude;
            if (d >= best)
                continue;
            hit.Point = foot;
            best = d;
        }
    }

    private static void Terrain(Vector3 p, Entry e, Pose pose, ref float best, ref Hit hit)
    {
        var terrain = e.Owner.TryCast<ObiCollider>()?.sourceCollider?.TryCast<TerrainCollider>()?.terrainData;
        if (terrain == null)
            return;
        var m = pose.Matrix;
        var local = m.inverse.MultiplyPoint3x4(p);
        int cells = terrain.heightmapResolution - 1;
        var spacing = terrain.heightmapScale;
        int X(float x) => Math.Clamp((int)Math.Floor(x / spacing.x), 0, cells - 1);
        int Z(float z) => Math.Clamp((int)Math.Floor(z / spacing.z), 0, cells - 1);
        Vector3 V(int x, int z) => m.MultiplyPoint3x4(new(x * spacing.x, terrain.GetHeight(x, z), z * spacing.z));
        void Cell(int x, int z, ref float bound, ref Hit result)
        {
            var a = V(x, z);
            var b = V(x, z + 1);
            var c = V(x + 1, z);
            var d = V(x + 1, z + 1);
            Triangle(p, a, b, c, ref bound, ref result);
            Triangle(p, c, b, d, ref bound, ref result);
        }

        Cell(X(local.x), Z(local.z), ref best, ref hit);
        float radius = Mathf.Sqrt(best);
        float rx = radius / Math.Abs(pose.Scale.x), rz = radius / Math.Abs(pose.Scale.z);
        int lastX = X(local.x + rx), lastZ = Z(local.z + rz);
        for (int z = Z(local.z - rz); z <= lastZ; z++)
            for (int x = X(local.x - rx); x <= lastX; x++)
                Cell(x, z, ref best, ref hit);
    }
}
