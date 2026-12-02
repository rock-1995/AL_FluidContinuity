using AL.H;
using BepInEx.Configuration;
using HarmonyLib;
using Obi;
using UnityEngine;

namespace AL_FluidContinuity;

// One entry follows a droplet from its native slot to its attached display.
// Native actor indices can swap during recycling, so key by solver slot instead.
internal sealed class ParticleBudget
{
    internal sealed class Particle
    {
        internal ObiEmitter Emitter;
        internal IntPtr EmitterKey;
        internal int Id;
        internal AdhesionSolver.Pin Pin;
        internal LinkedListNode<Particle> Node;
        internal LinkedListNode<Particle> SharedNode;
    }
    private sealed class Emission
    {
        internal ParticleBudget Owner;
        internal int Remaining = -1;
    }
    private static readonly Dictionary<IntPtr, Emission> owners = new();
    private static readonly Dictionary<(IntPtr, int), Particle> airborne = new();
    private static readonly ObiEmitter.EmitterParticleCallback emitted = (Action<ObiEmitter, int>)Emitted;
    private readonly LinkedList<Particle> particles = new();
    private readonly ConfigEntry<int> limit;
    private readonly ParticleBudget shared;
    internal int Count => particles.Count;
    internal ParticleBudget(ConfigEntry<int> limit, ParticleBudget shared = null)
    { this.limit = limit; this.shared = shared; }

    internal static void Install(Harmony harmony) => harmony.Patch(
        AccessTools.Method(typeof(ObiEmitter), nameof(ObiEmitter.EmitParticles)),
        prefix: new HarmonyMethod(typeof(ParticleBudget), nameof(BeforeEmission)),
        postfix: new HarmonyMethod(typeof(ParticleBudget), nameof(AfterEmission)));

    internal void Bind(ObiEmitterCtrl ctrl)
    {
        foreach (var info in ctrl._emitterInfos)
        {
            var emitter = info.Emitter;
            if (!owners.ContainsKey(emitter.Pointer)) emitter.add_OnEmitParticle(emitted);
            owners[emitter.Pointer] = new Emission { Owner = this };
        }
    }

    internal void Begin(ObiEmitterCtrl ctrl)
    {
        Bind(ctrl);
        foreach (var info in ctrl._emitterInfos)
            owners[info.Emitter.Pointer].Remaining = (int)info.Emitter.emitterBlueprint.capacity;
    }

    internal static void Unbind(ObiEmitterCtrl ctrl)
    {
        if (ctrl._emitterInfos == null) return;
        foreach (var info in ctrl._emitterInfos)
        {
            var emitter = info.Emitter;
            if (emitter != null && owners.Remove(emitter.Pointer)) emitter.remove_OnEmitParticle(emitted);
        }
    }

    private static void BeforeEmission(ObiEmitter __instance)
    {
        if (!Plugin.ParticlesActive || !owners.TryGetValue(__instance.Pointer, out var emission) || emission.Remaining < 0) return;
        // Recycling frees native pool slots. It must not extend this emission.
        // Trim queued spawn points before native activation, not live particles.
        var points = __instance.emitPoints;
        if (points != null && points.count > emission.Remaining) points.count = emission.Remaining;
    }

    private static void AfterEmission(ObiEmitter __instance)
    {
        if (!Plugin.ParticlesActive || !owners.TryGetValue(__instance.Pointer, out var emission) || emission.Remaining != 0) return;
        __instance.speed = 0;
        __instance.isEmitting = false;
    }

    private static void Emitted(ObiEmitter emitter, int index)
    {
        if (!Plugin.ParticlesActive || !owners.TryGetValue(emitter.Pointer, out var emission)) return;
        int id = emitter.solverIndices[index];
        Recycle(emitter, id);
        var particle = new Particle { Emitter = emitter, EmitterKey = emitter.Pointer, Id = id };
        particle.Node = emission.Owner.particles.AddLast(particle);
        // Keep both emission orders so switching modes can trim droplets that are already live.
        if (emission.Owner.shared != null) particle.SharedNode = emission.Owner.shared.particles.AddLast(particle);
        airborne[(emitter.Pointer, id)] = particle;
        if (emission.Remaining > 0) emission.Remaining--;
    }

    internal static void Transfer(ObiEmitter emitter, int id, AdhesionSolver.Pin pin)
    {
        if (!airborne.Remove((emitter.Pointer, id), out var particle)) return;
        particle.Emitter = null;
        particle.EmitterKey = IntPtr.Zero;
        particle.Pin = pin;
        pin.BudgetParticle = particle;
    }

    internal static void Release(Particle particle)
    {
        if (particle == null || particle.Node?.List == null) return;
        if (particle.EmitterKey != IntPtr.Zero) airborne.Remove((particle.EmitterKey, particle.Id));
        particle.Node.List.Remove(particle.Node);
        particle.SharedNode?.List?.Remove(particle.SharedNode);
        particle.Node = null;
        particle.SharedNode = null;
    }

    internal static void Recycle(ObiEmitter emitter, int id)
    {
        if (airborne.Remove((emitter.Pointer, id), out var particle)) Release(particle);
    }

    internal static void Unload(ObiActor actor)
    {
        var emitter = actor.TryCast<ObiEmitter>();
        if (emitter == null || emitter.solverIndices == null) return;
        for (int i = 0; i < emitter.activeParticleCount; i++) Recycle(emitter, emitter.solverIndices[i]);
    }

    internal static void Destroy(ObiEmitter emitter)
    {
        Unload(emitter);
        if (owners.Remove(emitter.Pointer)) emitter.remove_OnEmitParticle(emitted);
    }

    internal void Trim()
    {
        double now = Time.timeAsDouble;
        for (var node = particles.First; node != null;)
        {
            var next = node.Next;
            var particle = node.Value;
            if (particle.Pin != null)
            {
                if (!particle.Pin.Alive || particle.Pin.IsExpired(now))
                { particle.Pin.Alive = false; Release(particle); }
            }
            else if (particle.Emitter == null || !particle.Emitter.isLoaded) Release(particle);
            node = next;
        }
        while (particles.Count > limit.Value)
        {
            var particle = particles.First.Value;
            var solver = particle.Emitter != null ? particle.Emitter.solver : null;
            // Completion may change ownership or reduce the count below the limit.
            if (solver != null && solver.simulationInFlight) { solver.CompleteSimulation(); continue; }
            if (particle.Pin != null) particle.Pin.Alive = false;
            else if (solver != null && particle.Emitter != null && particle.Emitter.isLoaded)
            {
                var location = solver.particleToActor[particle.Id];
                if (location?.actor == particle.Emitter && location.indexInActor < particle.Emitter.activeParticleCount)
                    particle.Emitter.DeactivateParticle(location.indexInActor);
            }
            Release(particle);
        }
    }

    internal void ForgetAll()
    {
        while (particles.First is { } first) Release(first.Value);
    }
}
