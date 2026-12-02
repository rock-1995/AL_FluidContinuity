using AL.H;
using Character;
using FluidFlow;
using Obi;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AL_FluidContinuity;

internal static class WearSurfaces
{
    // Total collision budget for one character, shared by every native hair slot.
    internal const int HairFaceBudget = 1024;
    internal const float HairStampRadiusScale = 1f / 3f;
    private sealed class Item
    {
        internal GameObject Root;
        internal PersonState Person;
        internal readonly List<Target> Targets = new();
        internal int Seen;
    }
    internal sealed class Target : IDisposable
    {
        internal Renderer Source;
        internal PersonState Person;
        internal string Key;
        internal int FaceBudget, OriginalFaces;
        internal int SourceQueue, DepthQueue = 3001, ColorQueue = 3002;
        internal SurfaceGeometry Geometry;
        internal SurfaceCanvas Layer;
        internal GameObject ContactObject;
        internal ObiCollider Collider;
        internal MeshCollider Shape;
        internal bool Failed;
        private float nextShape;
        internal bool Visible => Source != null && Source.enabled && !Source.forceRenderingOff &&
            Source.gameObject.activeInHierarchy && Plugin.HairFlow.Value;

        internal void Prepare()
        {
            PrepareGeometry();
            ContactObject = new GameObject("FluidContinuity low-poly contact");
            ContactObject.SetActive(false);
            ContactObject.layer = 2; // Ignore Raycast in Unity. Obi has its own filter.
            ContactObject.transform.SetParent(Source.transform, false);
            Shape = ContactObject.AddComponent<MeshCollider>();
            Shape.excludeLayers = ~0;
            Shape.sharedMesh = Geometry.Collision;
            Collider = ContactObject.AddComponent<ObiCollider>();
            Collider.sourceCollider = Shape;
            Collider.Filter = ObiUtils.MakeFilter(ObiUtils.CollideWithEverything, 2);
            ByCollider[Collider.Pointer] = this;
            ContactObject.SetActive(true);
        }
        internal void PrepareGeometry() => Geometry ??= new SurfaceGeometry(Source, FaceBudget);
        internal void Update(bool needCollision)
        {
            needCollision &= FaceBudget > 0;
            bool visible = Visible;
            if (ContactObject != null && ContactObject.activeSelf != (visible && needCollision))
                ContactObject.SetActive(visible && needCollision);
            if (!visible || Failed) { Layer?.Show(false); return; }
            if (ContactObject == null && needCollision) Prepare();
            if (Layer == null && Saved.ContainsKey(Key)) EnsureLayer();
            if (Geometry == null) return;
            if (Layer != null)
            {
                Layer.Show(true);
                Geometry.Bake();
                Layer.Refresh();
            }
            if (needCollision && Time.time >= nextShape)
            {
                nextShape = Time.time + .12f;
                if (Geometry.UpdateCollision())
                {
                    Shape.sharedMesh = Geometry.Collision;
                    Collider.Tracker?.TryCast<ObiMeshShapeTracker>()?.UpdateMeshData();
                }
            }
        }
        private bool EnsureLayer()
        {
            if (Layer != null) return true;
            var body = Person.Human?.FluidFlow?.List?.Get(HumanFluidFlow.GroupList.Group.Body);
            if (body == null) return false;
            Geometry ??= new SurfaceGeometry(Source, FaceBudget);
            Layer = SurfaceCanvas.FromBody(Geometry, body);
            if (Layer == null) return false;
            Layer.SetQueues(DepthQueue, ColorQueue);
            ByCanvas[Layer.Canvas.Pointer] = this;
            if (!ExitLayers.Contains(Key)) RestoreSaved();
            return true;
        }
        internal void RestoreSaved()
        {
            if (!Saved.TryGetValue(Key, out var saved) || Layer == null || !Layer.BindLiveTexture()) return;
            TextureCopy.Copy(saved, Layer.Texture);
            Layer.Canvas.OnTextureChannelUpdated.Invoke(Layer.Effect.targetTextureChannel ?? (TextureChannel)Layer.Effect.TextureChannelReference);
            Saved.Remove(Key);
            ExitLayers.Remove(Key);
            Discard(saved);
        }
        internal void RestoreHExit()
        {
            if (ExitLayers.Contains(Key) && Visible && !Person.Human.IsReloading && EnsureLayer()) RestoreSaved();
        }
        internal void Land(Vector3 point, float radius, float film)
        {
            if (radius <= 0 || Failed || !Visible || !EnsureLayer()) return;
            PaintStroke(point, point, radius, Color.white, film + CanvasStore.RetainedVolume(Layer.Simulator));
        }
        internal void PaintStroke(Vector3 from, Vector3 point, float radius, Color color, float amount)
        {
            if (radius <= 0 || Failed || !Visible || amount <= 0 || Source.bounds.SqrDistance(point) > radius * radius) return;
            if (!EnsureLayer()) return;
            Geometry.Bake();
            var channel = Layer.Effect.targetTextureChannel ?? (TextureChannel)Layer.Effect.TextureChannelReference;
            var brush = FFBrush.Fluid(color, amount, 1);
            if ((point - from).sqrMagnitude <= 1e-10f)
                BrushExtension.DrawSphere(Layer.Canvas, channel, brush, point, radius, ComponentMask.All);
            else
                BrushExtension.DrawCapsule(Layer.Canvas, channel, brush, from, point, radius, ComponentMask.All);
            Layer.Effect.ResetTimeout();
            Layer.Simulator.ResetTimeout();
        }
        internal void Snapshot()
        {
            if (ExitLayers.Contains(Key) || Layer?.Texture == null || !Layer.Texture.IsCreated() || !Plugin.Keep ||
                !Plugin.HairFlow.Value) return;
            if (!Saved.TryGetValue(Key, out var saved))
            {
                saved = new RenderTexture(Layer.Texture.descriptor) { hideFlags = HideFlags.DontUnloadUnusedAsset };
                if (!saved.Create()) { Object.Destroy(saved); return; }
                Saved.Add(Key, saved);
            }
            TextureCopy.Copy(Layer.Texture, saved);
        }
        internal void ClearLayer()
        {
            if (Layer?.Canvas is not null) ByCanvas.Remove(Layer.Canvas.Pointer);
            Layer?.Dispose(); Layer = null;
        }
        public void Dispose()
        {
            if (Collider is not null) ByCollider.Remove(Collider.Pointer);
            if (ContactObject != null) { ContactObject.SetActive(false); Object.Destroy(ContactObject); }
            ClearLayer();
            Geometry?.Dispose(); Geometry = null;
        }
    }

    private static readonly Dictionary<IntPtr,Item> Items = new();
    private static readonly Dictionary<IntPtr,Target> ByCollider = new(), ByCanvas = new();
    internal static bool OwnsHairCollider(ObiColliderBase collider) => collider != null && ByCollider.ContainsKey(collider.Pointer);
    internal static Renderer VisibleRenderer(ObiColliderBase collider) =>
        ByCollider.TryGetValue(collider.Pointer, out var target) ? target.Source : null;
    internal static void WetAdhesion(ObiSolver solver, ObiColliderBase owner, Vector3 from, Vector3 point, float radius, bool nativeContact, bool landed, bool slime)
    {
        if (!ByCollider.TryGetValue(owner.Pointer, out var target)) return;
        if (slime) radius *= Plugin.HairBrushScale;
        // A registered solver already feeds native hair contacts into QueueStrokes.
        bool queued = nativeContact && Solvers.ContainsKey(solver.Pointer);
        bool moving = !from.Equals(point);
        float stamp = radius * 2 * HairStampRadiusScale;
        if (!queued && (moving || !landed))
            target.PaintStroke(from, point, moving ? TrailPhysics.StrokeRadius(radius) : stamp, Color.white, .16f);
        if (landed) target.Land(point, stamp, queued || moving ? 0 : .16f);
    }
    internal static bool IsFilmRenderer(Renderer renderer) => renderer.name == "FluidContinuity hair film";
    private static readonly Dictionary<string,RenderTexture> Saved = new();
    private static readonly HashSet<string> ExitLayers = new();
    internal static void CaptureHExit(PersonState person, Human human)
    {
        foreach (var item in Items.Values)
        {
            if (item.Person != person || item.Root == null || !item.Root.transform.IsChildOf(human.Transform)) continue;
            foreach (var target in item.Targets)
            {
                target.Snapshot();
                if (Saved.ContainsKey(target.Key)) ExitLayers.Add(target.Key);
            }
        }
    }
    private sealed class ContactHistory
    {
        internal ObiSolver Solver;
        internal Dictionary<(Target target, int particle), (Vector3 local, float life)> Previous = new(), Current = new();
        internal Dictionary<(Target target, Vector3Int cell, bool slime), ContactCell> Cells = new(), LastCells = new();
        internal readonly List<(Target target, Vector3 point, int particle)> Neighbors = new();
    }
    private struct ContactCell
    {
        internal Vector3 Sum, Fresh, From;
        internal int Count, NewCount, Sliding, Particle;
        internal float Radius, Reach, StrokeRadius;
    }
    private readonly record struct Stroke(Target Target, Vector3 From, Vector3 To, float Radius, float Amount);
    private static readonly Dictionary<IntPtr,ContactHistory> Solvers = new();
    private static readonly List<Stroke> Hits = new();
    private static readonly List<IntPtr> deadSolvers = new();
    private static readonly List<Bounds> liveBounds = new();
    private static readonly HashSet<IntPtr> participants = new();
    private static readonly ObiSolver.CollisionCallback Handler = (Action<ObiSolver,ObiNativeContactList>)Contacts;
    private static int generation;

    internal static void Watch(ObiEmitterCtrl ctrl)
    {
        if (!Plugin.HairFlow.Value) return;
        var infos = ctrl._emitterInfos;
        if (infos != null) foreach (var info in infos)
            if (info?.Emitter != null) Watch(info.Emitter.solver ?? info.Emitter.GetComponentInParent<ObiSolver>(true));
    }
    internal static void Watch(ObiSolver solver)
    {
        if (!Plugin.HairFlow.Value || MassageScope.Active || !NativeSlime.Contains(solver) || Solvers.ContainsKey(solver.Pointer)) return;
        solver.add_OnCollision(Handler);
        Solvers.Add(solver.Pointer,new() { Solver = solver });
    }
    internal static void BeginDiscovery() => generation++;
    internal static bool PrepareNext()
    {
        if (!Plugin.ParticlesActive || !Plugin.HairFlow.Value) return false;
        foreach (var item in Items.Values)
            foreach (var target in item.Targets)
            {
                if (!target.Visible || target.Failed || target.FaceBudget <= 0) continue;
                try
                {
                    if (target.Geometry == null) { target.PrepareGeometry(); return true; }
                    if (target.ContactObject == null)
                    {
                        target.Prepare(); target.ContactObject.SetActive(false); return true;
                    }
                }
                catch (Exception ex) { target.Failed = true; target.Dispose(); Plugin.Error("Prepare hair surface", ex); return true; }
            }
        return false;
    }
    internal static void Discover(PersonState person)
    {
        var human = person.Human;
        if (!Plugin.HairFlow.Value || human.IsReloading || !human.Component.gameObject.activeInHierarchy) return;
        var hairs = human.Hair?.Hairs;
        if (hairs == null) return;
        for (int i = 0; i < hairs.Length; i++)
        {
            var hair = hairs[i];
            if (hair?.Obj != null) Add(person, hair.Obj, "hair/" + i + "/" + hair.Info?.Id,
                hair.Cmp?.rendHair ?? hair.Renderers, HairFaceBudget / hairs.Length);
        }
    }
    private static void Add(PersonState person, GameObject root, string id, Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppReferenceArray<Renderer> provided, int budget)
    {
        if (Items.TryGetValue(root.Pointer, out var known) && known.Targets.Count > 0) { known.Seen = generation; return; }
        var item = new Item { Root = root, Person = person, Seen = generation };
        var canvases = root.GetComponentsInChildren<FFCanvas>(true);
        var mapped = new HashSet<IntPtr>();
        foreach (var canvas in canvases)
        {
            bool handlesFluid = false;
            foreach (var channel in canvas.TextureChannelDescriptors)
                if (((TextureChannel)channel.TextureChannelReference)?.name == "Fluid") { handlesFluid = true; break; }
            if (!handlesFluid) continue;
            foreach (var surface in canvas.SurfaceDescriptors)
                if (surface.Renderer != null) mapped.Add(surface.Renderer.Pointer);
        }
        var renderers = provided ?? root.GetComponentsInChildren<Renderer>(true);
        var seen = new HashSet<IntPtr>();
        foreach (var r in renderers)
        {
            if (r == null || mapped.Contains(r.Pointer) || !seen.Add(r.Pointer)) continue;
            var mesh = r.TryCast<SkinnedMeshRenderer>()?.sharedMesh ?? r.GetComponent<MeshFilter>()?.sharedMesh;
            if (mesh == null || r.sharedMaterials.Length == 0) continue;
            string path = r.name;
            for (var parent = r.transform; parent != null && parent.Pointer != root.transform.Pointer; parent = parent.parent)
                path = parent.GetSiblingIndex() + "/" + path;
            int faces = 0;
            for (int i = 0; i < mesh.subMeshCount; i++)
                if (mesh.GetTopology(i) == MeshTopology.Triangles) faces += (int)mesh.GetIndexCount(i) / 3;
            if (faces == 0) continue;
            int queue = r.sharedMaterials.Where(m => m != null).Select(m => m.renderQueue).DefaultIfEmpty(0).Max();
            item.Targets.Add(new() { Source = r, Person = person, OriginalFaces = faces, SourceQueue = queue,
                Key = person.Key + "/" + id + "/" + path + "/" + mesh.name });
        }
        int total = item.Targets.Sum(t => t.OriginalFaces);
        int minimum = item.Targets.Count <= budget ? 1 : 0;
        int weighted = budget - minimum * item.Targets.Count;
        int assigned = 0;
        long cumulative = 0;
        foreach (var t in item.Targets)
        {
            cumulative += t.OriginalFaces;
            int share = (int)(weighted * cumulative / total);
            t.FaceBudget = minimum + share - assigned;
            assigned = share;
        }
        Items[root.Pointer] = item;
    }
    internal static void EndDiscovery()
    {
        foreach (var pair in Items.ToArray())
            if (pair.Value.Seen != generation || pair.Value.Root == null)
            {
                foreach (var target in pair.Value.Targets)
                { target.Snapshot(); target.Dispose(); }
                Items.Remove(pair.Key);
            }
        // Prime every wet part before any part can blend. For exactly
        // coincident surfaces, choose a stable hair slot independently of the
        // camera's transparent-object distance sort.
        var ordered = new List<Target>();
        int depth = 3001;
        foreach (var item in Items.Values)
            foreach (var t in item.Targets)
            {
                ordered.Add(t);
                depth = Math.Max(depth, t.SourceQueue + 1);
            }
        ordered.Sort((left, right) => string.CompareOrdinal(left.Key, right.Key));
        for (int i = 0; i < ordered.Count; i++)
        {
            var t = ordered[i];
            if (ExitLayers.Count != 0 && Plugin.Keep && !Runtime.Transitioning) t.RestoreHExit();
            int color = depth + 1 + i;
            if (t.DepthQueue == depth && t.ColorQueue == color) continue;
            t.DepthQueue = depth;
            t.ColorQueue = color;
            t.Layer?.SetQueues(depth, color);
        }
    }
    private static void Contacts(ObiSolver solver, ObiNativeContactList contacts)
    {
        try
        {
            if (!Plugin.ParticlesActive || Runtime.Transitioning || ByCollider.Count == 0 || !Solvers.TryGetValue(solver.Pointer, out var history)) return;
            var current = history.Current;
            current.Clear();
            history.Cells.Clear();
            var handles = ObiColliderWorld.GetInstance().colliderHandles;
            int handleCount = handles.Count;
            var owners = solver.particleToActor;
            var simplices = solver.simplices;
            var simplexCounts = solver.simplexCounts;
            var radii = solver.principalRadii;
            var lifetimes = solver.life;
            var materials = solver.fluidMaterials;
            var matrix = solver.transform.localToWorldMatrix;
            float solverScale = matrix.MultiplyVector(Vector3.right).magnitude;
            int colliderIndex = -1;
            Target target = null;
            Transform transform = null;
            float cellSize = 0, worldStep = 0;
            for (int i = 0, count = contacts.count; i < count; i++)
            {
                var contact = contacts[i];
                if ((uint)contact.bodyB >= handleCount) continue;
                if (contact.bodyB != colliderIndex)
                {
                    colliderIndex = contact.bodyB;
                    var owner = handles[colliderIndex]?.owner;
                    if (owner == null || !ByCollider.TryGetValue(owner.Pointer, out target) || !target.Visible)
                    {
                        target = null;
                        continue;
                    }
                    transform = target.Source.transform;
                    var scale = transform.lossyScale;
                    cellSize = target.Geometry.CellSize;
                    worldStep = cellSize * MathF.Max(MathF.Abs(scale.x), MathF.Max(MathF.Abs(scale.y), MathF.Abs(scale.z)));
                }
                if (target == null) continue;
                int start = simplexCounts.GetSimplexStartAndSize(contact.bodyA, out _);
                int index = simplices[start];
                float grain = radii[index].x * solverScale;
                if (contact.distance > grain) continue;
                var particle = (target, index);
                if (current.ContainsKey(particle)) continue;
                float radius = MathF.Max(worldStep * .32f, MathF.Max(grain * 2f, .0001f));
                var point = matrix.MultiplyPoint3x4((Vector3)contact.pointB);
                var outside = matrix.MultiplyVector((Vector3)contact.normal).normalized;
                var local = transform.InverseTransformPoint(point + outside * (worldStep * .25f));
                float life = lifetimes[index];
                bool slime = AdhesionSolver.IsSlimeSource(owners[index]?.actor?.Pointer ?? IntPtr.Zero);
                var key = (target, Vector3Int.FloorToInt(local / cellSize / .32f), slime);
                history.Cells.TryGetValue(key, out var cell);
                cell.Sum += local;
                cell.Count++;
                cell.Particle = cell.Count == 1 ? index : -1;
                cell.Radius = Math.Max(cell.Radius, radius);
                cell.StrokeRadius = Math.Max(cell.StrokeRadius, TrailPhysics.StrokeRadius(grain));
                float reach = Math.Min(radius * 2, materials[index].x * solverScale);
                cell.Reach = Math.Max(cell.Reach, reach);
                bool continuing = history.Previous.TryGetValue(particle, out var previous) && life <= previous.life;
                float travel = continuing ? transform.TransformVector(local - previous.local).sqrMagnitude : 0;
                if (continuing && travel < cell.StrokeRadius * cell.StrokeRadius)
                {
                    current[particle] = (previous.local, life);
                }
                else
                {
                    current[particle] = (local, life);
                    cell.Fresh += local;
                    cell.NewCount++;
                    if (continuing) { cell.From += previous.local; cell.Sliding++; }
                }
                history.Cells[key] = cell;
            }
            QueueStrokes(history);
            (history.Cells, history.LastCells) = (history.LastCells, history.Cells);
            history.Current = history.Previous;
            history.Previous = current;
        }
        catch (Exception ex) { Plugin.Error("Obi surface contact", ex); }
    }
    private static void QueueStrokes(ContactHistory history)
    {
        if (!history.Cells.Values.Any(c => c.NewCount > 0)) return;
        var neighbors = history.Neighbors;
        neighbors.Clear();
        void Collect(Dictionary<(Target target, Vector3Int cell, bool slime), ContactCell> cells)
        {
            foreach (var (key, cell) in cells)
                if (key.Item1.Source != null)
                    neighbors.Add((key.Item1, key.Item1.Source.transform.TransformPoint(cell.Sum / cell.Count), cell.Particle));
        }
        Collect(history.LastCells);
        Collect(history.Cells);
        neighbors.Sort((a,b) => a.point.x.CompareTo(b.point.x));
        foreach (var (key, cell) in history.Cells)
        {
            if (cell.NewCount == 0) continue;
            var target = key.Item1;
            var transform = target.Source.transform;
            var local = cell.Fresh / cell.NewCount;
            var world = transform.TransformPoint(local);
            var neighbor = local;
            float best = cell.Reach * cell.Reach;
            int lo = 0, hi = neighbors.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (neighbors[mid].point.x < world.x - cell.Reach) lo = mid + 1; else hi = mid;
            }
            bool joined = false;
            for (int i = lo; i < neighbors.Count && neighbors[i].point.x <= world.x + cell.Reach; i++)
            {
                var other = neighbors[i];
                if (other.target != target || (cell.Particle >= 0 && cell.Particle == other.particle)) continue;
                float d = (other.point - world).sqrMagnitude;
                if (d <= 1e-10f || d >= best) continue;
                neighbor = transform.InverseTransformPoint(other.point);
                best = d; joined = true;
            }
            float scale = key.slime ? Plugin.HairBrushScale : 1f;
            float radius = (cell.Count > 1 ? cell.Radius : cell.Radius * HairStampRadiusScale) * scale;
            float strokeRadius = cell.StrokeRadius * scale;
            float amount = Mathf.Min(1, .16f * cell.NewCount);
            if (cell.Sliding > 0)
                Hits.Add(new(target, cell.From / cell.Sliding, local, strokeRadius, joined ? amount * .5f : amount));
            if (joined || cell.Sliding == 0)
                Hits.Add(new(target, neighbor, local, joined ? strokeRadius : radius, cell.Sliding > 0 ? amount * .5f : amount));
        }
    }
    internal static void Tick()
    {
        if (!Plugin.ParticlesActive) return;
        if (!Plugin.HairFlow.Value) { if (Items.Count + Solvers.Count + Saved.Count > 0) Clear(); return; }
        deadSolvers.Clear(); liveBounds.Clear(); participants.Clear();
        bool haveLive = false;
        foreach (var pair in Solvers)
        {
            var solver = pair.Value.Solver;
            if (solver == null) { deadSolvers.Add(pair.Key); continue; }
            if (!solver.isActiveAndEnabled) continue;
            haveLive = true;
            if (solver.activeParticleCount > 0) liveBounds.Add(solver.bounds);
        }
        foreach (var dead in deadSolvers) Solvers.Remove(dead);
        var cast = HScene.Instance?.Actors;
        if (haveLive && cast != null)
            foreach (var actor in cast)
                if (actor?.Human != null && actor.Active) participants.Add(actor.Human.Pointer);
        // Pre-position colliders for H participants. In the world, only update
        // colliders near simulated liquid, including solvers carried out of H.
        foreach (var item in Items.Values)
        {
            bool inCast = item.Person.Human != null && participants.Contains(item.Person.Human.Pointer);
            foreach (var target in item.Targets)
                try
                {
                    bool near = inCast;
                    if (!near && target.Source != null && liveBounds.Count > 0)
                    {
                        var bounds = target.Source.bounds;
                        foreach (var liquid in liveBounds) if (liquid.Intersects(bounds)) { near = true; break; }
                    }
                    target.Update(near);
                }
                catch (Exception ex) { target.Failed = true; target.Dispose(); Plugin.Error("Surface " + target.Key, ex); }
        }
        foreach (var hit in Hits)
        {
            var target = hit.Target;
            if (!target.Visible || target.Geometry == null) continue;
            try
            {
                var transform = target.Source.transform;
                var point = target.Geometry.SurfacePoint(transform.TransformPoint(hit.To));
                var from = hit.From.Equals(hit.To) ? point : target.Geometry.SurfacePoint(transform.TransformPoint(hit.From));
                target.PaintStroke(from, point, hit.Radius, Color.white, hit.Amount);
            }
            catch (Exception ex) { Plugin.Error("Paint contact " + target.Key, ex); }
        }
        Hits.Clear();
    }
    internal static void Suspend()
    {
        Hits.Clear();
        foreach (var item in Items.Values)
            foreach (var target in item.Targets)
            {
                if (target.ContactObject != null) target.ContactObject.SetActive(false);
                target.Layer?.Show(false);
            }
    }
    internal static void Wash(PersonState person)
    {
        Hits.RemoveAll(hit => hit.Target.Person == person);
        foreach (var item in Items.Values)
            if (item.Person == person)
                foreach (var target in item.Targets) target.ClearLayer();

        string prefix = person.Key + "/";
        foreach (var key in Saved.Keys.Where(key => key.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
        {
            Discard(Saved[key]);
            Saved.Remove(key);
            ExitLayers.Remove(key);
        }
    }
    internal static void BeforeRelease(FFCanvas canvas)
    {
        if (ByCanvas.TryGetValue(canvas.Pointer, out var target))
        {
            target.Snapshot();
            if (target.Layer?.Texture != null) TextureCopy.Unbind(target.Layer.Texture);
        }
    }
    internal static void BeforeInitialize(FFCanvas canvas)
    {
        if (ByCanvas.TryGetValue(canvas.Pointer, out var t) && t.Layer?.Texture != null && canvas.TextureChannels != null &&
            canvas.TextureChannels.TryGetValue((TextureChannel)t.Layer.Effect.TextureChannelReference, out var live) && live == t.Layer.Texture)
            t.Snapshot();
    }
    internal static void AfterInitialize(FFCanvas canvas)
    {
        if (Plugin.Keep && !Runtime.Transitioning && ByCanvas.TryGetValue(canvas.Pointer, out var t) && !ExitLayers.Contains(t.Key))
            t.RestoreSaved();
    }
    private static void Discard(RenderTexture texture)
    {
        if (texture == null) return;
        TextureCopy.Unbind(texture); texture.Release(); Object.Destroy(texture);
    }
    internal static void Clear()
    {
        foreach (var h in Solvers.Values) if (h.Solver != null) h.Solver.remove_OnCollision(Handler);
        Solvers.Clear(); Hits.Clear();
        foreach (var item in Items.Values) foreach (var target in item.Targets) target.Dispose();
        Items.Clear(); ByCollider.Clear(); ByCanvas.Clear();
        foreach (var saved in Saved.Values) Discard(saved);
        Saved.Clear(); ExitLayers.Clear();
    }
}
