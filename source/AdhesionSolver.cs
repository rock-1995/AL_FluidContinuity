using Obi;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AL_FluidContinuity;

// Independent material-point solver. Its only position input is the drawn face.
// An Obi backend is used as storage for the game's surface mesher. It never
// starts a simulation, receives collision simplices or steps any constraints.
internal static class AdhesionSolver
{
    internal sealed class Pin
    {
        internal VisibleSurface Face;
        internal ObiColliderBase ContactOwner;
        internal Vector3 World;
        internal float Smoothing;
        internal int Filter, Phase;
        internal bool Alive = true, OnFloor;
        internal double Expires, SettledAt;
        internal ParticleBudget.Particle BudgetParticle;
        internal bool IsExpired(double now) => OnFloor
            ? Plugin.GroundLifetime.Value > 0 && now - SettledAt >= Plugin.GroundLifetime.Value
            : now >= Expires;
        internal Appearance Visual;
        private int revision = -1;
        internal bool Read(double now)
        {
            if (!Alive || IsExpired(now))
            { ParticleBudget.Release(BudgetParticle); return Alive = false; }
            if (revision == VisibleSurface.Revision) return true;
            revision = VisibleSurface.Revision;
            if (Face.Read(out var next)) World = next;
            else Alive = Face.Exists;
            if (!Alive) ParticleBudget.Release(BudgetParticle);
            return Alive;
        }
    }

    internal struct Appearance
    {
        internal Vector4 Radii, Material, Velocity, AngularVelocity, Normal, FluidData;
        internal Color Color;
        internal Quaternion Rotation;
        internal void Narrow(float width, float minimumSupport)
        {
            // The native surface needs neighboring voxel samples. Preserve
            // two cells of kernel support even with a very thin drawn strand.
            float source = Material.x;
            if (source <= minimumSupport) return;
            Material.x = Mathf.Lerp(minimumSupport, source, width);
            float scale = Material.x / source;
            Radii.x *= scale;
            Radii.y *= scale;
            Radii.z *= scale;
            // For a 3D Poly6 kernel, W(0,h) is proportional to 1 / h^3.
            FluidData.x /= scale * scale * scale;
        }
    }

    // Each pointer is acquired after Obi has completed its work and used only
    // during this call. Emission/pooling can resize the native arrays later.
    private readonly unsafe ref struct DrawBuffers
    {
        private readonly Vector4* positions, radii, material, velocity, angularVelocity, normals, fluidData;
        private readonly Color* colors;
        private readonly Quaternion* rotations;
        private readonly Matrix4x4 matrix;
        private readonly Quaternion rotation;
        private readonly Vector3 scale;

        internal DrawBuffers(ObiSolver s, bool interpolated = true)
        {
            positions = (Vector4*)s.renderablePositions.GetIntPtr();
            radii = (Vector4*)(interpolated ? s.renderableRadii : s.principalRadii).GetIntPtr();
            rotations = (Quaternion*)(interpolated ? s.renderableOrientations : s.orientations).GetIntPtr();
            colors = (Color*)s.colors.GetIntPtr();
            velocity = (Vector4*)s.velocities.GetIntPtr();
            angularVelocity = (Vector4*)s.angularVelocities.GetIntPtr();
            normals = (Vector4*)s.normals.GetIntPtr();
            material = (Vector4*)s.fluidMaterials.GetIntPtr();
            fluidData = (Vector4*)s.fluidData.GetIntPtr();
            var tr = s.transform;
            matrix = tr.localToWorldMatrix;
            rotation = tr.rotation;
            var signed = tr.lossyScale;
            scale = new Vector3(Mathf.Abs(signed.x),Mathf.Abs(signed.y),Mathf.Abs(signed.z));
        }

        internal Vector3 Position(int id) => matrix.MultiplyPoint3x4(positions[id]);
        private Vector4 Direction(Vector4 local)
        {
            Vector4 result = rotation * (Vector3)local;
            result.w = local.w;
            return result;
        }
        internal Appearance Read(int id, bool moving)
        {
            var r = radii[id]; r.x *= scale.x; r.y *= scale.y; r.z *= scale.z;
            var mat = material[id]; mat.x *= scale.x;
            return new Appearance {
                Radii = r, Material = mat, Color = colors[id], FluidData = fluidData[id],
                Velocity = moving ? Direction(velocity[id]) : default,
                AngularVelocity = moving ? Direction(angularVelocity[id]) : default,
                Normal = Direction(normals[id]), Rotation = rotation * rotations[id]
            };
        }
        internal void Write(int id, Vector3 world, in Appearance v)
        {
            positions[id] = (Vector4)world; radii[id] = v.Radii; material[id] = v.Material;
            rotations[id] = v.Rotation; colors[id] = v.Color; fluidData[id] = v.FluidData;
            velocity[id] = v.Velocity; angularVelocity[id] = v.AngularVelocity; normals[id] = v.Normal;
        }
    }

    private sealed class Source
    {
        internal ObiFluidSurfaceMesher Mesher;
        internal ObiEmitter Emitter;
        internal bool Redirected, Slime, NativeFlight;
    }

    private static readonly Dictionary<IntPtr,Source> sources = new();
    private static readonly Dictionary<IntPtr,Display> displays = new();
    private static readonly Dictionary<IntPtr,Display> prepared = new();
    private static readonly Queue<ObiEmitter> preparation = new();
    private static readonly HashSet<IntPtr> queued = new();
    private static Display warming;
    private static IntPtr warmingPass;
    private static int warmStage;
    private static readonly List<IntPtr> expired = new();
    private static readonly List<ObiSolver> inFlight = new();
    private static readonly HashSet<IntPtr> visualSolvers = new();
    private static readonly Poly6Kernel densityKernel = new(false);
    internal static bool IsDisplay(ObiSolver s) => s != null && visualSolvers.Contains(s.Pointer);
    internal static bool RunNative(ObiSolver __instance) => !IsDisplay(__instance) &&
        !(MassageScope.Active && TrailPhysics.IsWatched(__instance));

    private static readonly List<ObiFluidSurfaceMesher> massageHidden = new();
    internal static void SuspendForMassage()
    {
        foreach (var source in sources.Values)
            if (source.Mesher != null && source.Mesher.enabled)
            { massageHidden.Add(source.Mesher); source.Mesher.enabled = false; }
    }
    internal static void ResumeAfterMassage()
    {
        foreach (var mesher in massageHidden) if (mesher != null) mesher.enabled = true;
        massageHidden.Clear();
    }

    internal static void CollectPins(List<Pin> result)
    {
        result.Clear();
        foreach (var display in displays.Values) result.AddRange(display.BodyPins);
    }

    internal static void Wash(Transform root)
    {
        foreach (var display in displays.Values)
            foreach (var pin in display.BodyPins)
                if (pin.Alive && VisibleSurface.BelongsTo(root, pin.Face, pin.ContactOwner))
                {
                    pin.Alive = false;
                    ParticleBudget.Release(pin.BudgetParticle);
                }
    }

    internal static void Observe(ObiEmitter emitter)
    {
        if (MassageScope.Active || !NativeSlime.Contains(emitter.solver ?? emitter.GetComponentInParent<ObiSolver>(true))) return;
        var m = emitter.GetComponent<ObiFluidSurfaceMesher>();
        if (m != null && (!sources.TryGetValue(emitter.Pointer, out var existing) || existing.Mesher == null))
        {
            var pass = CameraPour.SurfacePass(m);
            sources[emitter.Pointer] = new Source { Mesher = m, Emitter = emitter,
                Slime = SlimeMaterial.Matches(pass), NativeFlight = CameraPour.NativeFlight(m) };
            SlimeMaterial.Observe(pass);
        }
    }

    internal static bool IsSlimeSource(IntPtr emitter) => sources.TryGetValue(emitter, out var source) && source.Slime;

    internal static void Prepare(ObiEmitter emitter)
    {
        var mesher = emitter.GetComponent<ObiFluidSurfaceMesher>();
        if (!Plugin.ParticlesActive || mesher == null || emitter.emitterBlueprint == null) return;
        var pass = CameraPour.SurfacePass(mesher);
        if (!SlimeMaterial.Matches(pass) || displays.ContainsKey(pass.Pointer) || prepared.ContainsKey(pass.Pointer) || !queued.Add(pass.Pointer)) return;
        preparation.Enqueue(emitter);
    }

    // Never run native display construction or meshing inside emitter enable /
    // blueprint callbacks. Split the three native stages over player frames.
    internal static bool PrepareNext()
    {
        if (!Plugin.ParticlesActive) return false;
        if (warming != null)
        {
            if (prepared.TryGetValue(warmingPass, out var idle) && ReferenceEquals(idle, warming))
            {
                try
                {
                    if (warmStage++ == 0) warming.PrepareRenderer();
                    else { warming.PrepareEmptySurface(); warming = null; }
                }
                catch { warming.Dispose(); prepared.Remove(warmingPass); warming = null; throw; }
                return true;
            }
            warming = null; // A contact already claimed it; Draw initializes what it needs.
        }
        while (preparation.TryDequeue(out var emitter))
        {
            if (emitter == null) continue;
            var mesher = emitter.GetComponent<ObiFluidSurfaceMesher>();
            var pass = CameraPour.SurfacePass(mesher);
            if (pass == null) continue;
            queued.Remove(pass.Pointer);
            if (displays.ContainsKey(pass.Pointer) || prepared.ContainsKey(pass.Pointer) || emitter.emitterBlueprint == null) continue;
            warming = new Display(pass, emitter.emitterBlueprint);
            warmingPass = pass.Pointer; warmStage = 0;
            prepared.Add(warmingPass, warming);
            return true;
        }
        queued.Clear();
        return false;
    }

    internal static Pin Transfer(ObiSolver solver, int id, VisibleSurface face, ObiColliderBase owner, bool floor)
    {
        var actor = solver.particleToActor[id]?.actor?.TryCast<ObiEmitter>();
        var mesher = actor?.GetComponent<ObiFluidSurfaceMesher>();
        if (mesher == null || mesher.pass == null ||
            (!mesher.enabled && !(sources.TryGetValue(actor.Pointer, out var previous) && previous.Redirected)) ||
            !face.Read(out var world)) return null;
        Observe(actor);
        var pass = CameraPour.SurfacePass(mesher);
        if (!displays.TryGetValue(pass.Pointer, out var display))
        {
            if (!prepared.Remove(pass.Pointer, out display))
                display = new Display(pass, actor.emitterBlueprint);
            displays.Add(pass.Pointer, display);
        }
        double now = Time.timeAsDouble;
        if (!floor && display.Covered(face, world, now)) return null;
        var appearance = new DrawBuffers(solver,false).Read(id,false);
        // Obi meshes W(r,h) / density. A deposit no longer has the neighbors
        // that compressed it in the source solver. Use the native self density
        // so it still produces a surface after the surrounding drop flows away.
        appearance.FluidData.x = densityKernel.W(0, appearance.Material.x);
        var pin = new Pin {
            Face = face, ContactOwner = owner, World = world, OnFloor = floor,
            Smoothing = appearance.Material.x, Filter = solver.filters[id], Phase = solver.phases[id],
            Expires = now + solver.life[id], SettledAt = now, Visual = appearance
        };
        display.Add(pin);
        ParticleBudget.Transfer(actor, id, pin);
        return pin;
    }

    internal static void Draw()
    {
        if (!Plugin.ParticlesActive || displays.Count == 0) return;
        // Completion can transfer particles and register new displays. Finish
        // it before enumerating either collection for meshing.
        inFlight.Clear();
        foreach (var source in sources.Values)
        {
            var s = source.Emitter != null ? source.Emitter.solver : null;
            if (s != null && s.simulationInFlight && !inFlight.Contains(s)) inFlight.Add(s);
        }
        foreach (var s in inFlight) s.CompleteSimulation();
        PhysicalDrips.TrimBudgets();
        VisibleSurface.NextPose();
        expired.Clear();
        double now = Time.timeAsDouble;
        foreach (var (key,display) in displays)
        {
            display.Pins.RemoveAll(p => !p.Read(now));
            display.BodyPins.RemoveAll(static p => !p.Alive);
            if (display.Pins.Count == 0) { expired.Add(key); continue; }
            display.Draw();
        }
        foreach (var key in expired)
        {
            var idle = displays[key];
            idle.ResetIdle();
            prepared[key] = idle;
            displays.Remove(key);
        }
        foreach (var source in sources.Values)
            if (source.Redirected && source.Mesher != null &&
                (source.Mesher.pass == null || !displays.ContainsKey(source.Mesher.pass.Pointer)))
            { source.Mesher.enabled = true; source.Redirected = false; }
        foreach (var key in sources.Where(pair => pair.Value.Mesher == null).Select(pair=>pair.Key).ToArray())
            sources.Remove(key);
    }

    private sealed class Display : IDisposable
    {
        internal readonly List<Pin> Pins = new(), BodyPins = new();
        internal readonly ObiSolver Solver;
        private readonly ObiFluidRenderingPass pass;
        private readonly bool slime;
        private readonly ObiEmitterBlueprintBase blueprint;
        private readonly List<ObiEmitter> pages = new();
        private readonly List<(Vector3 position, Appearance visual)> points = new();
        private readonly List<Source> redirect = new();
        private readonly List<ObiEmitter> flowing = new();
        private GroundMesh groundMesh;
        private int drawnCount = -1;
        private readonly Dictionary<(int x, int y, int z), int> cells = new();
        private readonly List<(Pin pin, int next)> footprints = new();
        private float largestRadius;
        private int indexedPose = -1;

        internal void Add(Pin pin)
        {
            Pins.Add(pin);
            if (pin.OnFloor) return;
            BodyPins.Add(pin);
            if (pin.Visual.Radii.x > largestRadius)
            {
                largestRadius = pin.Visual.Radii.x;
                indexedPose = -1;
            }
            if (indexedPose == VisibleSurface.Revision && largestRadius > 0) Index(pin);
        }

        private (int x, int y, int z) Cell(Vector3 p) =>
            ((int)MathF.Floor(p.x/largestRadius), (int)MathF.Floor(p.y/largestRadius), (int)MathF.Floor(p.z/largestRadius));

        private void Index(Pin pin)
        {
            var cell = Cell(pin.World);
            footprints.Add((pin, cells.GetValueOrDefault(cell, -1)));
            cells[cell] = footprints.Count - 1;
        }

        internal bool Covered(VisibleSurface face, Vector3 at, double now)
        {
            // Low-resolution character collision can sit outside the drawn skin.
            // Test the actual footprint as well as the solver's anchor neighborhood.
            if (largestRadius <= 0) return false;
            if (indexedPose != VisibleSurface.Revision)
            {
                cells.Clear();
                footprints.Clear();
                foreach (var pin in BodyPins)
                    if (pin.Read(now)) Index(pin);
                indexedPose = VisibleSurface.Revision;
            }
            var center = Cell(at);
            for (int x = -1; x <= 1; x++)
            for (int y = -1; y <= 1; y++)
            for (int z = -1; z <= 1; z++)
            {
                int i = cells.GetValueOrDefault((center.x+x, center.y+y, center.z+z), -1);
                for (; i >= 0; i = footprints[i].next)
                {
                    var pin = footprints[i].pin;
                    if (!pin.Alive || !face.SameMesh(pin.Face)) continue;
                    var p = pin.World;
                    float dx = at.x-p.x, dy = at.y-p.y, dz = at.z-p.z, r = pin.Visual.Radii.x;
                    if (dx*dx + dy*dy + dz*dz <= r*r) return true;
                }
            }
            return false;
        }
        internal Display(ObiFluidRenderingPass pass, ObiEmitterBlueprintBase template)
        {
            this.pass = pass;
            slime = SlimeMaterial.Matches(pass);
            // The emitting actor already generated this blueprint. Display
            // actors share the asset and get independent slots from their solver.
            blueprint = template;
            var root = new GameObject("AL adhesion display");
            root.SetActive(false);
            Object.DontDestroyOnLoad(root);
            Solver = root.AddComponent<ObiSolver>();
            visualSolvers.Add(Solver.Pointer);
            try
            {
                Solver.backendType = ObiSolver.BackendType.Burst;
                Solver.simulateWhenInvisible = true;
                Solver.gravity = Vector3.zero;
                root.SetActive(true);
                AddPage();
                PhysicsCarry.PreserveCollisionWorld(Solver);
            }
            catch { Dispose(); throw; }
        }
        private void AddPage()
        {
            var go = new GameObject("AL fluid draw points");
            go.SetActive(false); go.transform.SetParent(Solver.transform,false);
            var emitter = go.AddComponent<ObiEmitter>();
            emitter.emitterBlueprint = blueprint; emitter.speed = 0;
            var mesher = go.AddComponent<ObiFluidSurfaceMesher>();
            mesher.pass = pass;
            go.SetActive(true);
            // Native actor registration normally drains this queue in StartSimulation.
            // Only allocate its rendering buffers. The physics entry point is bypassed.
            while (Solver.addBuffer.Count > 0) Solver.InsertBufferedActor(Solver.addBuffer.Dequeue());
            if (!emitter.isLoaded || emitter.solverIndices.count == 0)
                throw new InvalidOperationException("The adhesion display could not allocate its render points.");
            pages.Add(emitter);
        }
        internal void PrepareEmptySurface()
        {
            // Initialize the native meshing jobs while the emitter loads.
            // One render sample with zero effective density produces an empty
            // surface. It never enters the physical solver or becomes a pin.
            pages[0].CacheEmissionData();
            var data = pages[0].emissionData;
            var sample = new Appearance {
                Radii = new Vector4(data.radius, data.radius, data.radius, 1),
                Material = data.fluidMaterial,
                FluidData = new Vector4(float.MaxValue, 0, 0, 0),
                Rotation = Quaternion.identity, Normal = Vector3.forward, Color = Color.white
            };
            points.Add((Vector3.zero, sample));
            try { RenderPoints(); }
            finally
            {
                points.Clear();
                foreach (var page in pages) page.activeParticleCountBuffer[0] = 0;
                UpdateDrawIndices();
                var fluid = Solver.GetRenderSystem(Oni.RenderingSystemType.Fluid).Cast<BurstFluidMesherSystem>();
                for (int i = 0; i < fluid.batchCount; i++) fluid.batchList[i].mesh?.Clear();
            }
        }
        internal unsafe void Draw()
        {
            flowing.Clear(); redirect.Clear();
            foreach (var source in sources.Values)
            {
                if (source.NativeFlight) continue;
                var m = source.Mesher; var e = source.Emitter;
                if (m == null || m.pass != pass || (!source.Redirected && !m.enabled) || e == null ||
                    !e.isActiveAndEnabled || !e.isLoaded) continue;
                if (e.solver == null) continue;
                if (e.activeParticleCount > 0) flowing.Add(e);
                if (!source.Redirected) redirect.Add(source);
            }
            bool settledOnly = BodyPins.Count == 0 && flowing.Count == 0;
            if (settledOnly && Solver.dirtyRendering == 0 && groundMesh?.SubmitIfUnchanged(Solver, pass, Pins) == true)
            {
                RedirectSources();
                return;
            }
            points.Clear();
            float width = slime ? TrailPhysics.SurfaceScale : 1f;
            float minimumSupport = 2f * pass.voxelSize;
            foreach (var pin in Pins)
            {
                var visual = pin.Visual;
                if (width < 1f && pin.Face.OnCharacter) visual.Narrow(width, minimumSupport);
                points.Add((pin.World,visual));
            }
            foreach (var e in flowing)
            {
                var sourceSolver = e.solver;
                var contacts = width < 1f ? TrailPhysics.ForDisplay(sourceSolver) : null;
                var buffers = new DrawBuffers(sourceSolver);
                var indices = (int*)e.solverIndices.GetIntPtr();
                for (int i = 0, count = e.activeParticleCount; i < count; i++)
                {
                    int id = indices[i];
                    var center = buffers.Position(id);
                    // One undefined native position makes Obi's bounds and the
                    // entire shared surface empty, including otherwise valid pins.
                    if (!VisibleSurface.Finite(center)) continue;
                    var visual = buffers.Read(id,true);
                    if (contacts?.TouchesCharacter(id) == true) visual.Narrow(width, minimumSupport);
                    points.Add((center,visual));
                }
            }
            RenderPoints();
            if (settledOnly) (groundMesh ??= new GroundMesh()).Remember(Solver, pass, Pins);
            else groundMesh = null;
            RedirectSources();
        }
        private unsafe void RenderPoints()
        {
            int capacity = pages[0].solverIndices.count;
            while ((long)pages.Count * capacity < points.Count) AddPage();
            var bounds = new Bounds(points[0].position,Vector3.zero);
            float margin = 0;
            int next = 0;
            var output = new DrawBuffers(Solver);
            foreach (var page in pages)
            {
                int count = Math.Min(page.solverIndices.count, points.Count-next);
                if (count != page.activeParticleCount)
                    page.activeParticleCountBuffer[0] = count;
                var indices = (int*)page.solverIndices.GetIntPtr();
                for (int i = 0; i < count; i++)
                {
                    int id = indices[i];
                    var (world,v) = points[next++];
                    output.Write(id,world,v);
                    bounds.Encapsulate(world);
                    margin = Math.Max(margin, Math.Max(v.Material.x, v.Radii.x));
                }
            }
            bounds.Expand(2 * margin);
            Solver.m_Bounds = Solver.m_BoundsWS = bounds;
            var burst = Solver.implementation.Cast<BurstSolverImpl>();
            if (burst.reducedBounds is null || burst.reducedBounds.m_Buffer == null)
                burst.reducedBounds = new NativeArray<BurstAabb>(1,Allocator.Persistent,NativeArrayOptions.UninitializedMemory);
            ((BurstAabb*)burst.reducedBounds.m_Buffer)[0] = new BurstAabb(
                new float4(bounds.min.x,bounds.min.y,bounds.min.z,0),new float4(bounds.max.x,bounds.max.y,bounds.max.z,0));
            PrepareRenderer();
            Solver.m_RenderSystems.Render();
        }
        internal void PrepareRenderer()
        {
            if (Solver.dirtyRendering != 0)
            {
                Solver.m_RenderSystems.Setup(Solver.dirtyRendering);
                Solver.dirtyRendering = 0;
                drawnCount = -1;
            }
            if (drawnCount != points.Count) UpdateDrawIndices();
        }
        private void RedirectSources()
        {
            foreach (var source in redirect) { source.Mesher.enabled=false; source.Redirected=true; }
        }
        private unsafe void UpdateDrawIndices()
        {
            // Obi normally submits every slot in the blueprint. This solver
            // owns render points only, so submit just the populated page ranges.
            var fluid = Solver.GetRenderSystem(Oni.RenderingSystemType.Fluid).Cast<BurstFluidMesherSystem>();
            var list = fluid.activeParticles;
            list.ResizeUninitialized(points.Count);
            var indices = (int*)list.GetIntPtr();
            int next = 0;
            for (int b = 0; b < fluid.batchCount; b++)
            {
                var batch = fluid.batchList[b];
                batch.firstParticle = next;
                for (int r = 0; r < batch.rendererCount; r++)
                {
                    var actor = fluid.renderers[batch.firstRenderer + r].actor;
                    int count = actor.activeParticleCount;
                    if (count == 0) continue;
                    Buffer.MemoryCopy((void*)actor.solverIndices.GetIntPtr(), indices + next,
                        (long)(points.Count - next) * sizeof(int), (long)count * sizeof(int));
                    next += count;
                }
                batch.particleCount = next - batch.firstParticle;
            }
            drawnCount = next;
        }
        public void Dispose()
        {
            foreach (var p in Pins) { p.Alive = false; ParticleBudget.Release(p.BudgetParticle); }
            Pins.Clear();
            BodyPins.Clear();
            if (Solver != null)
            {
                Solver.gameObject.SetActive(false);
                visualSolvers.Remove(Solver.Pointer);
                Object.Destroy(Solver.gameObject);
            }
        }

        internal void ResetIdle()
        {
            BodyPins.Clear(); points.Clear(); cells.Clear(); footprints.Clear();
            largestRadius = 0; indexedPose = -1; groundMesh = null;
            foreach (var page in pages) page.activeParticleCountBuffer[0] = 0;
            drawnCount = -1;
        }
    }

    internal static void Clear()
    {
        warming = null; preparation.Clear(); queued.Clear();
        foreach (var d in prepared.Values) d.Dispose();
        prepared.Clear();
        foreach (var d in displays.Values) d.Dispose();
        displays.Clear();
        foreach (var source in sources.Values)
            if (source.Redirected && source.Mesher != null) { source.Mesher.enabled=true; source.Redirected=false; }
        VisibleSurface.Clear();
    }
}
