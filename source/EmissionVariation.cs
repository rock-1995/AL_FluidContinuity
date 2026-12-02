using BepInEx.Configuration;
using HarmonyLib;
using Obi;
using UnityEngine;
using N3 = System.Numerics.Vector3;

namespace AL_FluidContinuity;

internal static class EmissionVariation
{
    internal static ConfigEntry<float> Angle, Speed;
    private static readonly System.Random random = new();
    private static readonly HashSet<IntPtr> emitters = new();
    private static readonly ObiEmitter.EmitterParticleCallback emitted = (Action<ObiEmitter, int>)OnEmitted;

    internal static void Install(ConfigFile config, Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(ObiEmitter), nameof(ObiEmitter.OnDestroy)),
            prefix: new HarmonyMethod(typeof(EmissionVariation), nameof(Destroy)));
    }

    internal static void Watch(ObiEmitter emitter)
    {
        if (emitter == null || MassageScope.Active || !NativeSlime.Contains(emitter.solver ?? emitter.GetComponentInParent<ObiSolver>(true)) ||
            !SlimeMaterial.Matches(emitter.GetComponent<ObiFluidSurfaceMesher>()?.pass) || !emitters.Add(emitter.Pointer)) return;
        emitter.add_OnEmitParticle(emitted);
    }

    private static void Destroy(ObiEmitter __instance)
    {
        ParticleBudget.Destroy(__instance);
        if (emitters.Remove(__instance.Pointer)) __instance.remove_OnEmitParticle(emitted);
    }

    private static void OnEmitted(ObiEmitter emitter, int index)
    {
        if (!Plugin.ParticlesActive || (Angle.Value == 0 && Speed.Value == 0)) return;
        try
        {
            // Obi calls this after writing the new particle's velocity, before
            // starting simulation. The callback index is local to the emitter.
            var solver = emitter.solver;
            int id = emitter.solverIndices[index];
            var velocities = solver.velocities;
            var v = velocities[id];
            var changed = EmissionMath.Vary(new N3(v.x, v.y, v.z), Angle.Value, Speed.Value,
                (float)random.NextDouble(), (float)random.NextDouble(), (float)random.NextDouble());
            velocities[id] = new Vector4(changed.X, changed.Y, changed.Z, v.w);
        }
        catch (Exception ex) { Plugin.Error("Emission variation", ex); }
    }
}
