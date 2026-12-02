using AL.H;
using BepInEx.Configuration;
using HarmonyLib;
using Obi;
using UnityEngine;
using N3 = System.Numerics.Vector3;

namespace AL_FluidContinuity;
internal sealed class TrailPhysics
{
    private const float DefaultRangeRatio = 1.2f;
    private const float DefaultSurfaceWidth = 5f;
    private static readonly Dictionary<IntPtr, TrailPhysics> solvers = new();
    private static readonly HashSet<ObiColliderBase> floors = new();
    private static ConfigEntry<float> range, groundThreshold, surfaceWidth;
    internal static float SurfaceScale => (float.IsFinite(surfaceWidth.Value) ? surfaceWidth.Value : DefaultSurfaceWidth) * .01f;
    private readonly ObiSolver solver;
    private readonly bool cameraPour;
    private ObiNativeContactList cameraSkinContacts;
    private readonly TrailSurfaces surfaces = new();
    private readonly TrailStep step = new();
    private readonly List<AdhesionSolver.Pin> deposits = new();
    // Native solvers may advance at different rates while sharing the same trail.
    private Dictionary<AdhesionSolver.Pin, Vector3> previousPinWorld = new(), currentPinWorld = new();
    private readonly List<(int id, ObiEmitter actor)> transfers = new();
    private readonly record struct WetFootprint(IntPtr Owner, Vector3 Point, float Radius, VisibleSurface Face, IntPtr Emitter, int Particle);
    private List<WetFootprint> wetFootprints = new(), lastFootprints = new();
    private int firstDeposit;
    private readonly ObiSolver.SolverStepCallback beginCallback;
    private readonly ObiSolver.CollisionCallback endCallback;
    private readonly ObiSolver.SolverCallback teardownCallback;
    private struct Contact
    {
        internal ObiColliderBase Owner;
        internal float Time;
        internal Vector3 SurfacePoint;
    }

    private struct Slot
    {
        internal bool PendingTransfer, FollowingSurface, OnCharacter;
        internal ObiColliderBase TraceOwner;
        internal Vector3 TraceLocal;
        internal VisibleSurface TraceFace, ContactFace;
        internal Vector3 Velocity;
        internal Contact Body, Floor;
        internal float Radius, Volume, Push;
        internal IntPtr RestingFloor;
    }

    private Slot[] slots = Array.Empty<Slot>();
    private Matrix4x4 localToWorld, worldToLocal;
    private float duration, substepTime, sourceScale, worldRadiusScale;
    private bool captured;
    internal static void ConfigureSettings(ConfigEntry<float> width, ConfigEntry<float> radius, ConfigEntry<float> settling)
    { surfaceWidth = width; range = radius; groundThreshold = settling; }

    internal static void Install(ConfigFile config, Harmony harmony)
    {
        void Patch(Type type, string name, string patch, bool before, Type[] args = null)
        {
            var method = AccessTools.Method(type, name, args) ?? throw new MissingMethodException(type.Name, name);
            var hook = new HarmonyMethod(typeof(TrailPhysics), patch);
            harmony.Patch(method, before ? hook : null, before ? null : hook);
        }

        Patch(typeof(ObiEmitter), "LoadBlueprint", nameof(EmitterReady), false);
        Patch(typeof(ObiFluidSurfaceMesher), "OnEnable", nameof(MesherReady), false);
        // HScene's native state machine inlines Initialize(HScene), so a hook
        // on that overload never sees real entry. The parameterless virtual
        // initializer creates the pool through SingletonInitializer instead.
        Patch(typeof(ObiFluid), nameof(ObiFluid.Initialize), nameof(GameSolverReady), false, Type.EmptyTypes);
        Patch(typeof(FluidFlowManager), nameof(FluidFlowManager.Setup), nameof(PourReady), false);
        Patch(typeof(AL.H.Flow.ObiCollision), "OnCollision", nameof(BeforeGamePaint), true);
        var runNative = new HarmonyMethod(typeof(AdhesionSolver), nameof(AdhesionSolver.RunNative));
        harmony.Patch(AccessTools.Method(typeof(ObiSolver), nameof(ObiSolver.StartSimulation)), prefix: runNative);
        harmony.Patch(AccessTools.Method(typeof(ObiSolver), nameof(ObiSolver.Render)), prefix: runNative);
        Patch(typeof(ObiSolver), nameof(ObiSolver.CompleteSimulation), nameof(AfterSimulation), false);
        Patch(typeof(ObiEmitter), nameof(ObiEmitter.DeactivateParticle), nameof(Recycle), true);
        Patch(typeof(ObiActor), "UnloadBlueprint", nameof(Unload), true);
        Patch(typeof(ObiSolver), "OnDestroy", nameof(Destroy), true);
    }

    private static void PourReady(FluidFlowManager __instance)
    {
        try
        {
            // Camera pour owns a separate emitter. Register that explicit source
            // without suspending the effects already present on the participants.
            var emitter = __instance._emitter;
            if (emitter == null) return;
            var solver = emitter.solver ?? emitter.GetComponentInParent<ObiSolver>(true);
            NativeSlime.Register(solver);
            WearSurfaces.Watch(solver);
            Runtime.Discover();
            StaticStains.Refresh();
        }
        catch (Exception ex) { Plugin.Error("Camera pour registration", ex); }
    }

    private static void GameSolverReady(ObiFluid __instance)
    {
        if (MassageScope.Active) return;
        try
        {
            // In HScene the sibling named Ground owns the native floor BoxCollider.
            var ground = __instance.transform.parent?.Find("Ground")?.GetComponent<ObiCollider>();
            floors.RemoveWhere(c => c == null);
            if (ground != null)
                floors.Add(ground);
            var prefabs = __instance._objPrefab;
            if (prefabs != null && prefabs.Length > 0 && prefabs[0] != null)
                NativeSlime.RegisterOrdinaryPool(prefabs[0].GetComponentInParent<ObiSolver>(true));
        }
        catch (Exception e)
        {
            Plugin.Error("Trail solver registration", e);
        }
    }

    internal static void EmitterReady(ObiEmitter __instance)
    {
        try
        {
            var solver = __instance.solver ?? __instance.GetComponentInParent<ObiSolver>(true);
            if (MassageScope.Active || !NativeSlime.Contains(solver)) return;
            EmissionVariation.Watch(__instance);
            AdhesionSolver.Observe(__instance);
            Watch(solver);
            AdhesionSolver.Prepare(__instance);
        }
        catch (Exception e) { Plugin.Error("Native fluid emitter registration", e); }
    }

    private static void MesherReady(ObiFluidSurfaceMesher __instance)
    {
        var emitter = __instance.GetComponent<ObiEmitter>();
        // Pooled actors can load their blueprint while their mesher is still
        // disabled. Finish display preparation when its renderer becomes ready.
        if (emitter != null && emitter.isLoaded) EmitterReady(emitter);
    }

    // Take the transfer snapshot before AL paints and consumes a contact.
    // Hair proxies belong to the plugin's hair canvas. Give only the native
    // callback a copy without those contacts and keep the solver event intact.
    private static void BeforeGamePaint(AL.H.Flow.ObiCollision __instance, ref ObiNativeContactList __1)
    {
        var solver = __instance._solver;
        if (solver == null || !solvers.TryGetValue(solver.Pointer, out var state)) return;
        if (state.captured) state.End(solver, __1);
        if (!state.cameraPour || !Plugin.ParticlesActive || __1.count == 0) return;
        try { __1 = state.WithoutHairContacts(__1); }
        catch (Exception e) { Plugin.Error("Camera pour skin contacts", e); }
    }

    private ObiNativeContactList WithoutHairContacts(ObiNativeContactList contacts)
    {
        var handles = ObiColliderWorld.GetInstance().colliderHandles;
        ObiNativeContactList filtered = null;
        for (int i = 0, count = contacts.count; i < count; i++)
        {
            var contact = contacts[i];
            if ((uint)contact.bodyB < handles.Count && WearSurfaces.OwnsHairCollider(handles[contact.bodyB]?.owner))
            {
                if (filtered != null) continue;
                filtered = cameraSkinContacts ??= new ObiNativeContactList(count, 16);
                filtered.Clear();
                for (int j = 0; j < i; j++) filtered.Add(contacts[j]);
            }
            else filtered?.Add(contact);
        }
        return filtered ?? contacts;
    }

    private static void AfterSimulation(ObiSolver __instance)
    {
        if (!solvers.TryGetValue(__instance.Pointer, out var state) || state.transfers.Count == 0) return;
        try
        {
            var owners = __instance.particleToActor;
            while (state.transfers.Count > 0)
            {
                int last = state.transfers.Count - 1;
                var (id, actor) = state.transfers[last];
                state.transfers.RemoveAt(last);
                if (!state.slots[id].PendingTransfer) continue;
                state.slots[id].PendingTransfer = false;
                if (actor == null || !actor.isLoaded || actor.solver != __instance || (uint)id >= owners.Length) continue;
                var current = owners[id];
                if (current != null && current.actor == actor && (uint)current.indexInActor < actor.activeParticleCount &&
                    actor.solverIndices[current.indexInActor] == id)
                    actor.DeactivateParticle(current.indexInActor);
            }
        }
        catch (Exception e) { Plugin.Error("Transfer physical particle", e); }
    }

    internal static bool IsCameraPour(ObiSolver solver) =>
        solver != null && (solver.GetComponentInParent<AL.H.FluidFlowManager>(true) != null ||
            solver.GetComponentInChildren<AL.H.FluidFlowManager>(true) != null);

    internal static TrailPhysics ForDisplay(ObiSolver solver) => solvers.GetValueOrDefault(solver.Pointer);
    internal bool TouchesCharacter(int id) => (uint)id < slots.Length && slots[id].OnCharacter;

    internal static void Watch(ObiSolver solver)
    {
        if (!MassageScope.Active && NativeSlime.Contains(solver) && !solvers.ContainsKey(solver.Pointer))
            solvers.Add(solver.Pointer, new TrailPhysics(solver));
    }

    internal static bool IsWatched(ObiSolver solver) => solver != null && solvers.ContainsKey(solver.Pointer);

    internal static void FinishPendingSimulation()
    {
        foreach (var state in solvers.Values)
            if (state.solver != null && state.solver.simulationInFlight) state.solver.CompleteSimulation();
    }

    internal static void Wash(Transform root)
    {
        foreach (var state in solvers.Values)
        {
            var owners = state.solver != null ? state.solver.particleToActor : null;
            if (owners == null) continue;
            int count = Math.Min(state.slots.Length, owners.Count);
            for (int id = 0; id < count; id++)
            {
                ref var slot = ref state.slots[id];
                if (!slot.OnCharacter || !VisibleSurface.BelongsTo(root, slot.TraceFace, slot.TraceOwner)) continue;
                var location = owners[id];
                var emitter = location?.actor?.TryCast<ObiEmitter>();
                if (emitter != null && (uint)location.indexInActor < emitter.activeParticleCount)
                    emitter.DeactivateParticle(location.indexInActor);
            }
        }
    }

    private TrailPhysics(ObiSolver solver)
    {
        this.solver = solver;
        cameraPour = IsCameraPour(solver);
        beginCallback = (Action<ObiSolver, float, float>)Begin;
        endCallback = (Action<ObiSolver, ObiNativeContactList>)End;
        teardownCallback = (Action<ObiSolver>)(_ => Reset());
        solver.add_OnCollisionDetectionStart(beginCallback);
        solver.add_OnCollision(endCallback);
        solver.add_OnTeardown(teardownCallback);
    }

    private static bool Lookup(ObiActor actor, out TrailPhysics state)
    {
        state = null;
        var s = actor.solver;
        return s != null && solvers.TryGetValue(s.Pointer, out state);
    }

    private static void Recycle(ObiEmitter __instance, int actorIndex)
    {
        if ((uint)actorIndex < __instance.activeParticleCount)
            ParticleBudget.Recycle(__instance, __instance.solverIndices[actorIndex]);
        if (Lookup(__instance, out var s) && (uint)actorIndex < __instance.activeParticleCount)
            s.Forget(__instance.solverIndices[actorIndex]);
    }

    private static void Unload(ObiActor __instance)
    {
        ParticleBudget.Unload(__instance);
        if (!Lookup(__instance, out var s))
            return;
        var indices = __instance.solverIndices;
        if (indices == null)
            return;
        for (int i = 0; i < __instance.activeParticleCount; i++)
            s.Forget(indices[i]);
    }

    private static void Destroy(ObiSolver __instance)
    {
        if (!solvers.Remove(__instance.Pointer, out var s))
            return;
        __instance.remove_OnCollisionDetectionStart(s.beginCallback);
        __instance.remove_OnCollision(s.endCallback);
        __instance.remove_OnTeardown(s.teardownCallback);
        s.cameraSkinContacts?.Dispose();
        s.Reset();
    }

    private void Reset()
    {
        captured = false;
        slots = Array.Empty<Slot>();
        step.Reset(0);
        surfaces.Clear();
        transfers.Clear();
        deposits.Clear();
        wetFootprints.Clear(); lastFootprints.Clear();
        previousPinWorld.Clear();
        currentPinWorld.Clear();
    }

    private void Forget(int id)
    {
        if ((uint)id >= slots.Length) return;
        slots[id] = default;
        if (captured && step.Contains(id)) step.Remove(id);
    }

    private static N3 N(Vector3 v) => new(v.x, v.y, v.z);
    private static Vector3 U(N3 v) => new(v.X, v.Y, v.Z);
    private static bool IsFloor(ObiColliderBase owner, ColliderShape shape) =>
        floors.Contains(owner) || shape.type == ColliderShape.ShapeType.Heightmap;

    private unsafe void Begin(ObiSolver _, float time, float substep)
    {
        captured = false;
        try
        {
            if (!Plugin.ParticlesActive || solver.backendType != ObiSolver.BackendType.Burst)
            {
                Array.Clear(slots, 0, slots.Length);
                step.Reset(0);
                surfaces.Clear();
                return;
            }
            // Rejoin hair contact tracking if it was cleared while the pour was open.
            if (cameraPour) WearSurfaces.Watch(solver);

            // Pooled emitters can release their low slots while a later
            // emitter still owns high ones. Use the actual indexed storage.
            int capacity = solver.positions.count;
            if (capacity > slots.Length)
                Array.Resize(ref slots, capacity);
            (previousPinWorld, currentPinWorld) = (currentPinWorld, previousPinWorld);
            currentPinWorld.Clear();
            if (solver.activeParticleCount == 0)
            {
                deposits.Clear();
                wetFootprints.Clear(); lastFootprints.Clear();
                step.Reset(0);
                surfaces.Clear();
                return;
            }
            AdhesionSolver.CollectPins(deposits);
            firstDeposit = capacity;
            step.Reset(capacity + deposits.Count);

            duration = time;
            substepTime = substep;
            localToWorld = solver.transform.localToWorldMatrix;
            worldToLocal = localToWorld.inverse;
            sourceScale = localToWorld.GetColumn(0).magnitude;
            worldRadiusScale = Math.Max(sourceScale, Math.Max(localToWorld.GetColumn(1).magnitude, localToWorld.GetColumn(2).magnitude));
            surfaces.Begin();
            var active = (int*)solver.activeParticles.GetIntPtr();
            var phase = (int*)solver.phases.GetIntPtr();
            var filter = (int*)solver.filters.GetIntPtr();
            var mat = (Vector4*)solver.fluidMaterials.GetIntPtr();
            var pos = (Vector4*)solver.positions.GetIntPtr();
            var velocity = (Vector4*)solver.velocities.GetIntPtr();
            var radii = (Vector4*)solver.principalRadii.GetIntPtr();
            for (int n = 0, count = solver.activeParticles.count; n < count; n++)
            {
                int id = active[n], flags = phase[id];
                if ((flags & (int)ObiUtils.ParticleFlags.Fluid) == 0)
                    continue;
                ref var s = ref slots[id];
                s.Body = s.Floor = default;
                s.ContactFace = null;
                s.FollowingSurface = false;
                s.Push = 0;
                s.Radius = radii[id].x;
                float diameter = 2 * s.Radius;
                s.Volume = diameter * diameter * diameter; // AL's native solver is 3D
                Vector3 from = pos[id];
                s.Velocity = velocity[id];
                step.Add(id, new TrailStep.Particle
                {
                    Start = N(from), End = N(from), Phase = flags, Filter = filter[id],
                    Smoothing = mat[id].x, 
                    ContactTime = float.PositiveInfinity
                });
            }

            captured = true;
        }
        catch (Exception e)
        {
            Plugin.Error("Trail step start", e);
        }
    }

    private unsafe void End(ObiSolver _, ObiNativeContactList contacts)
    {
        if (!captured)
            return;
        captured = false;
        try
        {
            var positions = (Vector4*)solver.positions.GetIntPtr();
            surfaces.NextPose();
            VisibleSurface.NextPose();
            foreach (int id in step.Active) step.Particles[id].End = N(positions[id]);
            double now = Time.timeAsDouble;
            for (int n = 0; n < deposits.Count; n++)
            {
                var pin = deposits[n];
                var previous = previousPinWorld.GetValueOrDefault(pin,pin.World);
                if (!pin.Read(now)) continue;
                currentPinWorld[pin] = pin.World;
                var start = worldToLocal.MultiplyPoint3x4(previous);
                var end = worldToLocal.MultiplyPoint3x4(pin.World);
                step.Add(firstDeposit+n, new TrailStep.Particle {
                    Start = N(start), End = N(end), Phase = pin.Phase, Filter = pin.Filter,
                    Smoothing = pin.Smoothing / sourceScale, Attached = true
                });
            }
            var (body, floor) = ReadContacts(contacts);
            (lastFootprints, wetFootprints) = (wetFootprints, lastFootprints);
            wetFootprints.Clear();
            body |= FollowContacts();
            bool trackBody = step.HasAnchors || body;
            if (trackBody || floor) ReadPairs(trackBody, floor);
            if (trackBody)
            {
                surfaces.Sample();
                float fraction = range.Value;
                step.Solve(float.IsFinite(fraction) ? Math.Max(0, fraction) : DefaultRangeRatio, Deposit);
            }
            foreach (int id in step.Active)
            {
                if (id >= firstDeposit) continue;
                ref var slot = ref slots[id];
                ref var particle = ref step.Particles[id];
                if (!particle.Attached) TraceContact(id, ref slot);
                var floorOwner = slot.Floor.Owner;
                IntPtr resting = !particle.Attached && floorOwner != null && slot.Push < groundThreshold.Value
                    ? floorOwner.Pointer : IntPtr.Zero;
                if (resting != IntPtr.Zero && resting == slot.RestingFloor)
                {
                    var face = VisibleSurface.Ground(floorOwner, slot.Floor.SurfacePoint);
                    Transfer(id, face, floorOwner, true);
                }
                slot.RestingFloor = resting;
            }
        }
        catch (Exception e)
        {
            Plugin.Error("Trail collision step", e);
        }
    }

    // Obi may stop reporting impulses on a grazing drop. Keep its contact
    // only while the droplet still intersects the actual drawn surface.
    private bool FollowContacts()
    {
        bool following = false;
        foreach (int id in step.Active)
        {
            if (id >= firstDeposit) continue;
            ref var s = ref slots[id];
            if (s.Body.Owner != null || s.TraceOwner == null || s.Floor.Owner != null ||
                !surfaces.Usable(s.TraceOwner, out _)) continue;
            ref var p = ref step.Particles[id];
            var center = localToWorld.MultiplyPoint3x4(U(p.End));
            float radius = (s.Radius + ContactEpsilon(s.Radius)) * worldRadiusScale;
            var face = s.TraceFace != null ? s.TraceFace.Touching(center, radius, p.Start == p.End) : VisibleSurface.Bind(s.TraceOwner, center, radius);
            if (face == null || !face.Read(out var point)) continue;
            s.ContactFace = face;
            s.Body = new Contact { Owner = s.TraceOwner, Time = 1, SurfacePoint = point };
            s.FollowingSurface = true;
            following = true;
        }
        return following;
    }

    private unsafe (bool body, bool floor) ReadContacts(ObiNativeContactList contacts)
    {
        var world = ObiColliderWorld.GetInstance();
        var handles = world.colliderHandles;
        var simplices = solver.simplices;
        var counts = solver.simplexCounts;
        bool anyFloor = false, anyBody = false;
        float threshold = groundThreshold.Value;
        var parameters = solver.parameters;
        float sleepSpeedSq = 2 * Math.Max(0, parameters.sleepThreshold);
        var velocities = (Vector4*)solver.velocities.GetIntPtr();
        for (int n = 0, count = contacts.count; n < count; n++)
        {
            var c = contacts[n];
            int first = counts.GetSimplexStartAndSize(c.bodyA, out int size);
            if (size != 1 || (uint)c.bodyB >= handles.Count)
                continue;
            int id = simplices[first];
            if (!step.Contains(id) || step.Particles[id].Attached)
                continue;
            var owner = handles[c.bodyB]?.owner;
            if (!surfaces.Usable(owner, out var shape))
                continue;
            ref var s = ref slots[id];
            ref var p = ref step.Particles[id];
            bool floor = IsFloor(owner, shape);
            if (floor && threshold <= 0) continue;
            if (!floor && c.distance > parameters.surfaceCollisionTolerance && c.normalImpulse == 0) continue;
            Vector3 foot = c.pointB, normal = ((Vector3)c.normal).normalized;
            if (normal.sqrMagnitude == 0)
                continue;
            float gap = Vector3.Dot(U(p.Start) - foot, normal) - s.Radius;
            float travel = Math.Max(-Vector3.Dot(s.Velocity, normal) * duration, Vector3.Dot(U(p.Start - p.End), normal));
            float t = gap <= 0 ? 0 : travel > 0 ? Mathf.Clamp01(gap / travel) : 1;
            Vector3 surfacePoint;
            if (floor)
            {
                // Use the native sleep energy (mass-normalized), and allow the
                // same numerical roundoff used for positional contact. An isolated
                // low-pressure drop can still be sliding quickly along the floor.
                float epsilon = ContactEpsilon(s.Radius);
                float quietSpeedSq = Math.Max(sleepSpeedSq, duration > 0 ? epsilon*epsilon/(duration*duration) : 0);
                if (N(velocities[id]).LengthSquared() > quietSpeedSq ||
                    (p.End-p.Start).LengthSquared() > quietSpeedSq*duration*duration + epsilon*epsilon) continue;
                var surface = surfaces.On(owner, localToWorld.MultiplyPoint3x4(U(p.End)));
                if (!Touches(surface, U(p.End), s.Radius)) continue;
                anyFloor = true;
                surfacePoint = surface.Point;
            }
            else
            {
                anyBody = true;
                surfacePoint = localToWorld.MultiplyPoint3x4(foot) - worldToLocal.transpose.MultiplyVector(normal).normalized * shape.contactOffset;
            }

            ref Contact best = ref (floor ? ref s.Floor : ref s.Body);
            if (best.Owner != null && (best.Time < t || (best.Time == t && best.Owner.shapeHandle.index < c.bodyB)))
                continue;
            best = new Contact
            {
                Owner = owner,
                Time = t,
                SurfacePoint = surfacePoint,
            };
            if (!floor)
                p.ContactTime = s.TraceOwner != owner ? t : float.PositiveInfinity;
        }

        return (anyBody, anyFloor);
    }

    private unsafe void ReadPairs(bool trackBody, bool measureGround)
    {
        var burst = solver.implementation.Cast<BurstSolverImpl>();
        var pairs = burst.fluidInteractions;
        if (pairs is null || pairs.m_Length == 0)
            return;
        // This NativeArray is owned by Burst and is valid until the next collision detection.
        var interactions = new ReadOnlySpan<FluidInteraction>(pairs.m_Buffer, pairs.m_Length);
        var pressure = (Vector4*)solver.fluidData.GetIntPtr();
        var materials = (Vector4*)solver.fluidMaterials.GetIntPtr();
        var positions = (Vector4*)solver.positions.GetIntPtr();
        var density = solver.densityConstraintParameters;
        foreach (ref readonly var pair in interactions)
        {
            int a = pair.particleA, b = pair.particleB;
            if (!step.Contains(a) || !step.Contains(b))
                continue;
            if (trackBody) step.NativePair(a, b);
            if (!measureGround || !density.enabled || (slots[a].Floor.Owner is null && slots[b].Floor.Owner is null))
                continue;
            float force = PairPush(pair, slots[a].Volume, slots[b].Volume, positions[a], positions[b],
                materials[a], materials[b], pressure[a], pressure[b], density.SORFactor, substepTime, localToWorld);
            slots[a].Push += force;
            slots[b].Push += force;
        }
    }

    internal static float PairPush(FluidInteraction pair, float volumeA, float volumeB, Vector4 pa, Vector4 pb,
        Vector4 matA, Vector4 matB, Vector4 dataA, Vector4 dataB, float sor, float dt, Matrix4x4 frame)
    {
        if (pair.avgGradient == 0 || dt <= 0)
            return 0;
        // Mirrors BurstDensityConstraintsBatch.ApplyDensityConstraintsJob, sampled at
        // the final density iteration. Divide the pair's position correction by
        // inverse mass and dt^2 to obtain its equivalent force. Count outward terms only.
        float d = ((Vector3)(pa - pb)).magnitude;
        var kernel = new CohesionKernel();
        float cohesion = (kernel.W(d, 1.4f * matA.x) + kernel.W(d, 1.4f * matB.x)) * 0.5f;
        float polarity = (matA.y + matB.y) * 0.5f * (1 - Mathf.Clamp01(Math.Abs(matA.y - matB.y)));
        float attraction = 0.2f * polarity * cohesion;
        const float minNormal = 1.17549435e-38f;
        float a = dataA.y - attraction / (pa.w * dataA.w + minNormal);
        float b = dataB.y - attraction / (pb.w * dataB.w + minNormal);
        float outward = (a * volumeB + b * volumeA) * pair.avgGradient * sor;
        if (outward <= 0)
            return 0;
        var dir = pair.gradient;
        return outward * frame.MultiplyVector(new(dir.x, dir.y, dir.z)).magnitude / (dt * dt);
    }

    private bool Deposit(int id, int reference, float time, N3 at, out N3 end)
    {
        ref var p = ref step.Particles[id];
        ref var s = ref slots[id];
        end = p.End;
        var local = U(at);
        var world = localToWorld.MultiplyPoint3x4(local);
        float reach = (s.Radius + ContactEpsilon(s.Radius)) * worldRadiusScale;
        var hit = reference == TrailStep.OriginalContact
            ? new TrailSurfaces.Hit { Owner = s.Body.Owner, Point = s.Body.SurfacePoint }
            : surfaces.Nearest(world, time, p.Filter, deposits[reference-firstDeposit].ContactOwner, reach);
        if (!surfaces.Usable(hit.Owner, out var shape) || IsFloor(hit.Owner, shape)) return false;
        if (reference >= 0 && !Touches(hit, local, s.Radius)) return false;
        var face = reference == TrailStep.OriginalContact ? s.ContactFace : null;
        face ??= VisibleSurface.Bind(hit.Owner, reference < 0 ? hit.Point : hit.QueryInCurrentPose,
            reference < 0 ? float.PositiveInfinity : reach);
        if (face == null) return false;
        if (reference == TrailStep.OriginalContact)
        {
            s.ContactFace = face;
            // Two adjacent body colliders can cover the same drawn skin.
            if (s.TraceOwner != null && face.SameMesh(s.TraceFace)) return false;
        }
        var pin = Transfer(id, face, hit.Owner, false);
        if (pin == null) return false;
        currentPinWorld[pin] = pin.World;
        end = N(worldToLocal.MultiplyPoint3x4(pin.World));
        try
        {
            PaintContact(id, ref s, hit.Owner, hit.Point, face, pin.World, pin.Visual.Radii.x, reference == TrailStep.OriginalContact);
        }
        catch (Exception e) { Plugin.Error("Paint attached surface", e); }
        return true;
    }

    private void TraceContact(int id, ref Slot slot)
    {
        var owner = slot.Body.Owner;
        if (owner == null)
        {
            slot.TraceOwner = null; slot.TraceFace = null; slot.OnCharacter = false;
            return;
        }
        var tr = owner.transform;
        var point = slot.Body.SurfacePoint;
        float radius = slot.Radius * worldRadiusScale;
        bool continuing = slot.TraceOwner == owner;
        float brush = StrokeRadius(radius);
        if (continuing && (point - tr.TransformPoint(slot.TraceLocal)).sqrMagnitude < brush * brush) return;
        bool nativeHair = !slot.FollowingSurface && WearSurfaces.VisibleRenderer(owner) != null;
        var face = slot.ContactFace;
        // A connected stream can graze several places within a step. Each
        // distinct brush footprint can get wet while the group keeps flowing.
        bool painted = !continuing && slot.TraceOwner == null && face != null && !slot.FollowingSurface;
        if (!continuing && !nativeHair && !painted)
        {
            foreach (var hit in wetFootprints)
                if (hit.Owner == owner.Pointer && (hit.Point - point).sqrMagnitude < hit.Radius * hit.Radius)
                { painted = true; break; }
        }
        if (!nativeHair && !painted)
        {
            face ??= VisibleSurface.Bind(owner, point, float.PositiveInfinity);
            if (face != null && face.Read(out var center))
            {
                PaintContact(id, ref slot, owner, point, face, center, radius, false);
            }
        }
        if (!continuing) slot.OnCharacter = nativeHair || (face?.OnCharacter ?? VisibleSurface.BelongsToCharacter(tr));
        slot.TraceFace = face;
        slot.TraceOwner = owner;
        slot.TraceLocal = tr.InverseTransformPoint(point);
    }

    internal static float StrokeRadius(float grain) => grain * .5f;

    private void PaintContact(int id, ref Slot slot, ObiColliderBase owner, Vector3 contact, VisibleSurface face, Vector3 center, float radius, bool native)
    {
        bool hair = WearSurfaces.VisibleRenderer(owner) != null;
        // The camera's native collision callback paints skin and clothing.
        if (cameraPour && !hair) return;

        var from = center;
        var prior = slot.TraceFace;
        if (prior == null && slot.TraceOwner == owner)
            prior = VisibleSurface.Bind(owner, owner.transform.TransformPoint(slot.TraceLocal), float.PositiveInfinity);
        var emitter = solver.particleToActor[id].actor.Pointer;
        if (prior != null && face.SameMesh(prior) && prior.Read(out var previous)) from = previous;
        else if (!hair)
        {
            float reach = step.Particles[id].Smoothing * sourceScale;
            float best = reach * reach;
            // Neighboring drops from the same emission can touch at
            // different slots. Join only consecutive, nearby wet samples.
            NearestWet(lastFootprints, id, emitter, face, center, ref best, ref from);
            NearestWet(wetFootprints, id, emitter, face, center, ref best, ref from);
        }
        bool slime = AdhesionSolver.IsSlimeSource(emitter);
        if (hair)
            WearSurfaces.WetAdhesion(solver, owner, from, center, radius, native, slot.PendingTransfer, slime);
        else
            CanvasStore.WetContact(face.Renderer, from, center, radius, slot.PendingTransfer, slime);
        wetFootprints.Add(new(owner.Pointer, contact, radius, face, emitter, id));
    }

    private static void NearestWet(List<WetFootprint> samples, int id, IntPtr emitter, VisibleSurface face, Vector3 center, ref float best, ref Vector3 from)
    {
        foreach (var sample in samples)
        {
            if (sample.Particle == id || sample.Emitter != emitter || !face.SameMesh(sample.Face) || !sample.Face.Read(out var position)) continue;
            float squared = (position - center).sqrMagnitude;
            if (squared >= best) continue;
            best = squared;
            from = position;
        }
    }

    private AdhesionSolver.Pin Transfer(int id, VisibleSurface face, ObiColliderBase owner, bool floor)
    {
        var pin = AdhesionSolver.Transfer(solver, id, face, owner, floor);
        if (pin != null)
        {
            slots[id].PendingTransfer = true;
            transfers.Add((id,solver.particleToActor[id].actor.Cast<ObiEmitter>()));
        }
        return pin;
    }

    // This allowance is for floating-point roundoff, independent of Obi's
    // speculative collision tolerance and the much larger fluid neighborhood R.
    private static float ContactEpsilon(float radius) => 1e-5f * Math.Max(1, radius);
    private bool Touches(in TrailSurfaces.Hit hit, Vector3 center, float radius)
    {
        if (hit.Owner == null) return false;
        float physicalRadius = radius + ContactEpsilon(radius);
        return (center - worldToLocal.MultiplyPoint3x4(hit.Point)).sqrMagnitude <= physicalRadius * physicalRadius;
    }

}
