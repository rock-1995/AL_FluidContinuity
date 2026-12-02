using AL.H;
using HarmonyLib;
using Obi;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AL_FluidContinuity;

// Camera pour retains its native launch and free-flight renderer. Only the
// droplets transferred onto a surface join the plugin's appearance pipeline.
internal static class CameraPour
{
    private static readonly Dictionary<IntPtr,
        (ObiFluidRenderingPass Surface, ObiFluidRenderingPass Flight)> sources = new();

    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(FluidFlowManager), nameof(FluidFlowManager.Setup)),
            prefix: new HarmonyMethod(typeof(CameraPour), nameof(Begin)));
        harmony.Patch(AccessTools.Method(typeof(ObiEmitter), nameof(ObiEmitter.OnDestroy)),
            prefix: new HarmonyMethod(typeof(CameraPour), nameof(Destroy)));
    }

    internal static bool NativeFlight(ObiFluidSurfaceMesher mesher) =>
        mesher != null && sources.ContainsKey(mesher.Pointer);

    internal static ObiFluidRenderingPass SurfacePass(ObiFluidSurfaceMesher mesher) =>
        mesher != null && sources.TryGetValue(mesher.Pointer, out var source) ? source.Surface : mesher?.pass;

    private static void Begin(FluidFlowManager __instance)
    {
        try
        {
            var mesher = __instance._emitter?.GetComponent<ObiFluidSurfaceMesher>();
            if (mesher == null || mesher.pass == null || NativeFlight(mesher)) return;
            var surface = mesher.pass;
            // A pass can be shared with ordinary H emitters. Give camera flight
            // an independent native pass so their appearance settings cannot
            // change it. This creates no emitter, particles or physics solver.
            var flight = SlimeMaterial.CopyNativePass(surface);
            sources.Add(mesher.Pointer, (surface, flight));
            bool enabled = mesher.enabled;
            mesher.enabled = false;
            mesher.pass = flight;
            mesher.enabled = enabled;
        }
        catch (Exception ex) { Plugin.Error("Camera pour native appearance", ex); }
    }

    private static void Destroy(ObiEmitter __instance)
    {
        var mesher = __instance.GetComponent<ObiFluidSurfaceMesher>();
        if (mesher == null || !sources.Remove(mesher.Pointer, out var source)) return;
        mesher.enabled = false;
        mesher.pass = source.Surface;
        source.Flight.DisposeOfFluidMaterial();
        Object.Destroy(source.Flight);
    }
}
