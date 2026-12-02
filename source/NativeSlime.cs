using Obi;

namespace AL_FluidContinuity;

// The game explicitly supplies its semen pool at ObiFluid._objPrefab[0].
// The three standard emission routes borrow actors from this pool. Camera
// pour supplies its own explicit emitter through FluidFlowManager. Object names and
// shader names are not evidence that an arbitrary effect belongs to it.
internal static class NativeSlime
{
    // Native liquid setting: 0 = Normal, 1 = Simple, 2 = None.
    internal static bool Normal => Manager.Config.HData?.SiruDraw == 0;
    private static bool lastNormal = true;
    internal static void Poll()
    {
        bool normal = Normal;
        if (normal == lastNormal) return;
        lastNormal = normal;
        // Drop the plugin's display-only copies when switching representation;
        // the game's own emitters and settings remain owned by the game.
        if (!normal)
        {
            PhysicalDrips.Clear();
            AdhesionSolver.Clear();
            WearSurfaces.Suspend();
        }
        SlimeMaterial.SetEnabled(Plugin.ParticlesActive);
    }
    private static readonly Dictionary<IntPtr, ObiSolver> solvers = new();
    private static readonly Dictionary<IntPtr, (ObiFluidRenderingPass Pass, bool OrdinaryPool)> passes = new();

    internal static bool Contains(ObiSolver solver) => solver != null &&
        solvers.TryGetValue(solver.Pointer, out var registered) && registered != null && registered == solver;

    internal static bool Contains(ObiFluidRenderingPass pass) => pass != null &&
        passes.TryGetValue(pass.Pointer, out var registered) && registered.Pass != null && registered.Pass == pass;

    internal static bool FromOrdinaryPool(ObiFluidRenderingPass pass) => pass != null &&
        passes.TryGetValue(pass.Pointer, out var registered) && registered.OrdinaryPool && registered.Pass == pass;

    internal static bool Contains(AL.H.ObiEmitterCtrl controller)
    {
        if (controller?._kind != 0 || controller._emitterInfos == null) return false;
        foreach (var info in controller._emitterInfos)
            if (info?.Emitter != null && Contains(info.Emitter.solver ?? info.Emitter.GetComponentInParent<ObiSolver>(true))) return true;
        return false;
    }

    internal static void Register(ObiSolver solver) => RegisterSolver(solver, ordinaryPool: false);

    internal static void RegisterOrdinaryPool(ObiSolver solver) => RegisterSolver(solver, ordinaryPool: true);

    private static void RegisterSolver(ObiSolver solver, bool ordinaryPool)
    {
        if (solver == null || Contains(solver)) return;
        foreach (var key in solvers.Where(p => p.Value == null).Select(p => p.Key).ToArray()) solvers.Remove(key);
        foreach (var key in passes.Where(p => p.Value.Pass == null).Select(p => p.Key).ToArray()) passes.Remove(key);
        solvers[solver.Pointer] = solver;
        foreach (var mesher in solver.GetComponentsInChildren<ObiFluidSurfaceMesher>(true))
        {
            var pass = CameraPour.SurfacePass(mesher);
            if (pass != null)
                passes[pass.Pointer] = (pass, ordinaryPool || passes.GetValueOrDefault(pass.Pointer).OrdinaryPool);
        }
        TrailPhysics.Watch(solver);
        foreach (var emitter in solver.GetComponentsInChildren<ObiEmitter>(true))
            TrailPhysics.EmitterReady(emitter);
    }
}
