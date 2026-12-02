using System.Reflection;
using System.Runtime.InteropServices;
using AL.Oil;
using AL;
using AL.H;
using HarmonyLib;
using BepInEx.Unity.IL2CPP.Hook;
using Character;
using Cysharp.Threading.Tasks;
using Il2CppInterop.Runtime;
using Obi;

namespace AL_FluidContinuity;

internal static class MassageScope
{
    internal static bool Active { get; private set; }
    private static OilScene scene;
    private static WaterGunScene waterGun;
    // UniTask returns through a hidden buffer. OilScene.Parameter is exactly
    // one Human pointer (8 bytes), passed by value like CancellationToken.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr BeginCall(IntPtr result, IntPtr owner, IntPtr human, IntPtr token, IntPtr method);
    private static readonly BeginCall entry = Begin;
    private static BeginCall original;
    private static INativeDetour hook;

    internal static void Install(Harmony harmony)
    {
        uint alignment = 0;
        if (IL2CPP.il2cpp_class_value_size(Il2CppClassPointerStore<OilScene.Parameter>.NativeClassPtr, ref alignment) != 8 ||
            IL2CPP.il2cpp_class_value_size(Il2CppClassPointerStore<UniTask>.NativeClassPtr, ref alignment) != 16)
            throw new NotSupportedException("Massage boundary ABI does not match this game build.");
        var field = typeof(OilScene).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Single(f => f.Name.StartsWith("NativeMethodInfoPtr_InitializeParameter_", StringComparison.Ordinal));
        hook = INativeDetour.CreateAndApply(Marshal.ReadIntPtr((IntPtr)field.GetValue(null)), entry, out original);
        harmony.Patch(AccessTools.Method(typeof(WaterGunScene), nameof(WaterGunScene.OpenExe)),
            prefix: new HarmonyMethod(typeof(MassageScope), nameof(EnterWaterGun)));
    }

    private static IntPtr Begin(IntPtr result, IntPtr owner, IntPtr human, IntPtr token, IntPtr method)
    {
        try
        {
            scene = new OilScene(owner);
            Suspend();
            if (human != IntPtr.Zero) Runtime.WashCharacter(new Human(human), "massage started");
        }
        catch (Exception ex) { Plugin.Error("Suspend for massage", ex); }
        return original(result, owner, human, token, method);
    }

    internal static bool IsOil(ObiSolver solver) => solver != null &&
        (solver.GetComponent<OilCollision>() != null || solver.GetComponentInParent<OilScene>(true) != null);

    private static void EnterWaterGun(WaterGunScene __instance)
    { waterGun = __instance; try { Suspend(); } catch (Exception ex) { Plugin.Error("Suspend for water gun", ex); } }

    private static void Suspend()
    {
        if (Active) return;
        // Finish the old H step before native massage initializes its surfaces;
        // its deferred collision callbacks must not paint into the new oil state.
        TrailPhysics.FinishPendingSimulation();
        Active = true;
        CanvasStore.RestoreEffects();
        SlimeMaterial.SetEnabled(false);
        StaticStains.Refresh();
        WearSurfaces.Suspend();
        AdhesionSolver.SuspendForMassage();
        if (Plugin.Debug.Value) Plugin.Trace("Native liquid mode: original effects restored; plugin updates suspended.");
    }

    internal static void Poll()
    {
        if (!Active) return;
        if (scene != null && scene.IsDisposed) scene = null;
        // OpenExe activates the object before its first await; CloseExeAsync
        // deactivates it only after native liquid and UI cleanup has finished.
        if (waterGun != null && !waterGun.gameObject.activeSelf) waterGun = null;
        if (scene != null || waterGun != null) return;
        Active = false;
        scene = null;
        AdhesionSolver.ResumeAfterMassage();
        SlimeMaterial.SetEnabled(Plugin.Active);
        StaticStains.Refresh();
        if (Plugin.Debug.Value) Plugin.Trace("Native liquid mode ended: plugin updates resumed.");
    }
}
