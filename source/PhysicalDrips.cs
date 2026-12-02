using AL.H;
using AL.H.List;
using Character;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Obi;
using UnityEngine;

namespace AL_FluidContinuity;

internal static class PhysicalDrips
{
    private sealed class Flow
    {
        internal ObiEmitterCtrl Ctrl;
        internal double Started;
        internal Transform GameAnchor;
        internal IntPtr GameSource;
        internal ObiEmitterCtrl Original;
        internal bool Reported, Playing;
    }
    private sealed class Outlet
    {
        internal PersonState Person;
        internal int Route;
        internal float PendingScale;
        internal bool MissingReported;
        internal Transform Anchor;
        internal Vector3 Offset;
        internal Quaternion Rotation;
        internal ObiFluid.PoolManager Pool;
        internal WorldDripSource World;
        internal SetupInfo Setup;
        internal ObiEmitterCtrl Source;
        internal string PatternName;
        internal Il2CppReferenceArray<EmitterParameterInfo> Pattern;
        // On each start the controller moves to the end, so active batches are oldest first.
        internal readonly List<Flow> Flows = new();
        internal readonly List<Flow> GameFlows = new();
        internal readonly ParticleBudget LeakageBudget;
        internal readonly ParticleBudget GameBudget = new(Plugin.GameMaxParticles);
        internal Outlet(PersonState person, int route)
        {
            Person = person;
            Route = route;
            LeakageBudget = new(Plugin.NativeMaxParticles, SharedLeakageBudgets[route]);
        }
    }
    private static readonly Dictionary<(PersonState, int), Outlet> Outlets = new();
    private static readonly ParticleBudget[] SharedLeakageBudgets = { new(Plugin.NativeMaxParticles), new(Plugin.NativeMaxParticles) };
    private readonly record struct Configuration(IntPtr Template, float Amount, float Speed, float Lifetime);
    private static readonly Dictionary<IntPtr, Configuration> configurations = new();
    internal static void ForgetConfiguration(ObiEmitterCtrl ctrl) => configurations.Remove(ctrl.Pointer);
    internal static bool HasResources => Outlets.Values.Any(d => (d.Pool != null && d.World == null) || d.GameFlows.Count > 0);
    private static Outlet GetOutlet(PersonState person, int route)
    {
        if (!Outlets.TryGetValue((person, route), out var outlet))
            Outlets[(person, route)] = outlet = new(person, route);
        return outlet;
    }
    internal static void Prepare(PersonState person, int route)
    {
        if (!Plugin.ParticlesActive || Plugin.NativeAmount.Value == 0) return;
        var d = GetOutlet(person, route);
        if (d.World != null) return;
        if (d.Pool != null) return;
        var fluid = ObiFluid.Instance;
        if (fluid == null) return;
        var map = fluid._objFluidCtrls;
        if (map == null || !map.TryGetValue(person.Human, out var own) || own?.Infos == null) return;
        // Native recipient outlets 0/1 use Inside=true withdrawal animation events.
        if (!own.Infos.TryGetValue(route, out var info) || info?.Info == null || own.Ctrls == null || route >= own.Ctrls.Length) return;
        var source = own.Ctrls[route];
        var origin = Origin(person, route);
        if (!NativeSlime.Contains(source) || source._parent == null || source._scene == null || source._scene.IsDisposed || source._scene.IsEnded ||
            source._poolManager == null || source._parameterInfos == null || source._parameterInfos.Length == 0 || origin == null) return;
        if (d.Pool == null)
        {
            d.Setup = info.Info.Param.SetupInfo;
            d.Pattern = source._parameterInfos;
            d.Offset = origin.InverseTransformPoint(source._parent.position);
            d.Rotation = Quaternion.Inverse(origin.rotation) * source._parent.rotation;
            d.Anchor = new GameObject("FluidContinuity native outlet").transform;
            d.Anchor.SetParent(Runtime.Root, false);
            d.Anchor.SetPositionAndRotation(source._parent.position, source._parent.rotation);
            d.Pool = source._poolManager;
        }
        // Capture the recipe now. Controller construction is spread over ticks,
        // outside the native action / animation event callback.
        d.Source = source; d.PatternName = info.Info.Param.EmitterPtn.Asset;
        var emitters = source._emitterInfos;
        if (emitters != null) for (int i = 0; i < emitters.Length; i++)
        {
            var emitter = emitters[i].Emitter;
            var solver = emitter?.solver ?? emitter?.GetComponentInParent<ObiSolver>();
            if (solver != null) PhysicsCarry.Reparent(solver.transform);
        }
        if (Plugin.Debug.Value) Plugin.Trace($"Native withdrawal recipe captured: route={route}, blueprint={d.Setup.EmitterInfo.Asset}, pattern={info.Info.Param.EmitterPtn.Asset}, localOffset={d.Offset}, localRotation={d.Rotation.eulerAngles}.");
    }
    private static Transform Origin(PersonState p, int route) => p.Human.GetRefTransform(route == 1 ? Table.RefObjKey.a_n_ana : Table.RefObjKey.a_n_kokan);

    internal static void PrepareForExit()
    {
        if (!Plugin.ParticlesActive) return;
        // An inside event can be immediately followed by H teardown, before
        // LateUpdate had a chance to construct even the first residual slot.
        // Keep one usable controller before the native resource table disappears.
        foreach (var d in Outlets.Values)
            if (d.World == null && d.Flows.Count == 0 && d.Source?._scene != null && !d.Source._scene.IsDisposed)
                d.Flows.Add(new Flow { Ctrl = CreateController(d.Source._scene, d.PatternName, d.Pool, d.Anchor,
                    d.Setup, d.Pattern, Plugin.NativeAmount.Value, Plugin.NativeSpeed.Value, Plugin.DripLifetime.Value) });
    }

    // Empty pattern makes the native constructor return without creating emitters.
    // Use its real scene and pattern, then adjust only our independent controller.
    internal static ObiEmitterCtrl CreateController(HScene scene, string pattern, ObiFluid.PoolManager pool, Transform anchor, SetupInfo setup,
        Il2CppReferenceArray<EmitterParameterInfo> template, float amount, float speed, float lifetime)
    {
        // Dispose destroys its parent GameObject: each controller must own a child,
        // never the shared outlet anchor or another controller's attachment.
        var ownedParent = new GameObject("FluidContinuity native emitter anchor").transform;
        ownedParent.SetParent(anchor, false);
        ObiEmitterCtrl ctrl = null;
        try
        {
            ctrl = new ObiEmitterCtrl(scene, ownedParent, pool, 0, ref setup, ref pattern);
            Configure(ctrl, template, amount, speed, lifetime);
            ctrl.OnFixedUpdate(); ctrl._scene = null; return ctrl;
        }
        catch
        {
            if (ctrl != null) ctrl.Dispose();
            else UnityEngine.Object.Destroy(ownedParent.gameObject);
            throw;
        }
    }
    internal static float NativeLifetime(float seconds) => seconds == 0 ? float.PositiveInfinity : seconds;

    internal static void Configure(ObiEmitterCtrl ctrl, Il2CppReferenceArray<EmitterParameterInfo> template, float amount, float speed, float lifetime)
    {
        string stage = "copy native pattern";
        try
        {
            var settings = new Configuration(template.Pointer, amount, speed, lifetime);
            if (configurations.TryGetValue(ctrl.Pointer, out var previous) && previous.Template == settings.Template &&
                previous.Amount == amount && previous.Speed == speed)
            {
                if (previous.Lifetime != lifetime)
                    foreach (var info in ctrl._emitterInfos) info.Emitter.lifespan = NativeLifetime(lifetime);
                configurations[ctrl.Pointer] = settings;
                return;
            }
            var patterns = new Il2CppReferenceArray<EmitterParameterInfo>(template.Length);
            for (int g = 0; g < template.Length; g++)
            {
                var input = template[g].Params;
                var output = new Il2CppReferenceArray<EmitterParameterInfo.Param>(input.Length);
                for (int i = 0; i < input.Length; i++)
                {
                    var p = input[i]; var speeds = p.Speeds.ToArray();
                    for (int j = 0; j < speeds.Length; j++) speeds[j] *= speed;
                    output[i] = new EmitterParameterInfo.Param(Math.Max(1, Mathf.RoundToInt(p.Num * amount)), p.Wait, speeds);
                }
                patterns[g] = new EmitterParameterInfo(output);
            }
            ctrl._parameterInfos = patterns;
            stage = "configure native emitter pool";
            var infos = ctrl._emitterInfos;
            if (infos == null) throw new InvalidOperationException("Native constructor returned no emitter list.");
            for (int i = 0; i < infos.Length; i++)
            {
                var emitter = infos[i].Emitter;
                if (emitter == null || emitter.emitterBlueprint == null) throw new InvalidOperationException("Native constructor returned an emitter without its blueprint.");
                uint capacity = (uint)patterns[0].Params[i].Num;
                if (emitter.emitterBlueprint.capacity != capacity)
                {
                    if (emitter.solver?.simulationInFlight == true) emitter.solver.CompleteSimulation();
                    emitter.enabled = false;
                    emitter.emitterBlueprint.capacity = capacity;
                    emitter.emitterBlueprint.GenerateImmediate();
                }
                emitter.lifespan = NativeLifetime(lifetime);
                TrailPhysics.EmitterReady(emitter);
            }
            configurations[ctrl.Pointer] = settings;
        }
        catch (Exception ex) { throw new InvalidOperationException("Native withdrawal configuration failed at " + stage, ex); }
    }
    internal static void Request(PersonState person, int route, float scale)
    {
        if (!Plugin.ParticlesActive || Plugin.NativeAmount.Value == 0 || scale <= 0) return;
        Prepare(person, route);
        var d = Outlets[(person, route)];
        if (d.Pool == null && route == 0 && PregnancyResidual.Enabled)
        {
            var world = WorldDripSource.Get();
            d.World = world;
            d.Pool = world.Pool;
            d.Pattern = world.Pattern;
            d.Offset = world.Offset;
            d.Rotation = world.Rotation;
            d.Anchor = new GameObject("FluidContinuity native outlet").transform;
            d.Anchor.SetParent(world.Solver.transform, false);
        }
        d.PendingScale = scale;
    }
    internal static void PlayGame(PersonState person, int route, ObiEmitterCtrl source, SiruObiInfo recipe, Action<ObiEmitterCtrl> play)
    {
        var outlet = GetOutlet(person, route);
        var anchor = source._parent;
        var settings = recipe.Info.Param;
        var flow = outlet.GameFlows.Find(f => !f.Playing && f.Ctrl._cancellation == null &&
            f.Ctrl._parent != null && f.Original?.Pointer == source.Pointer && f.GameAnchor == anchor);
        if (flow == null)
            flow = new Flow { Ctrl = CreateController(source._scene, settings.EmitterPtn.Asset, source._poolManager, Runtime.Root,
                settings.SetupInfo, source._parameterInfos, Plugin.GameAmount.Value, Plugin.GameSpeed.Value, Plugin.GameLifetime.Value),
                GameAnchor = anchor, GameSource = source.Pointer, Original = source };
        else Configure(flow.Ctrl, source._parameterInfos, Plugin.GameAmount.Value, Plugin.GameSpeed.Value, Plugin.GameLifetime.Value);
        var ctrl = flow.Ctrl;
        try
        {
            FollowGame(flow);
            if (Plugin.Keep && Plugin.Physics.Value)
            {
                foreach (var info in ctrl._emitterInfos)
                {
                    var solver = info.Emitter.GetComponentInParent<ObiSolver>(true);
                    if (solver != null) PhysicsCarry.Reparent(solver.transform);
                }
            }
            outlet.GameBudget.Begin(ctrl);
            play(ctrl);
            flow.Playing = true;
            flow.Started = Time.realtimeSinceStartupAsDouble;
            outlet.GameFlows.Remove(flow);
            outlet.GameFlows.Add(flow);
            if (Plugin.Debug.Value) Plugin.Trace($"Game flow started: route={route}, pattern={settings.EmitterPtn.Asset}, owner={person.Key}.");
        }
        catch { outlet.GameFlows.Remove(flow); Stop(flow, true); ctrl.Dispose(); throw; }
    }

    private static void FollowGame(Flow flow)
    {
        if (flow.GameAnchor == null) return;
        flow.Ctrl._parent.SetPositionAndRotation(flow.GameAnchor.TransformPoint(Plugin.GameOffset), flow.GameAnchor.rotation);
        flow.Ctrl.OnFixedUpdate();
    }

    internal static void GameStopped(ObiEmitterCtrl source)
    {
        foreach (var outlet in Outlets.Values)
            foreach (var flow in outlet.GameFlows)
                if (flow.GameSource == source.Pointer && flow.Ctrl._cancellation != null)
                {
                    // Stop new emission when the native animation stops. Already
                    // emitted particles continue to live for their configured lifetime.
                    flow.Ctrl._cancellation.Cancel();
                    foreach (var info in flow.Ctrl._emitterInfos) if (info.Emitter != null) info.Emitter.speed = 0;
                }
    }

    private static void TickGame(Outlet outlet)
    {
        for (int i = outlet.GameFlows.Count - 1; i >= 0; --i)
        {
            var flow = outlet.GameFlows[i];
            if (flow.Ctrl._parent != null && flow.Ctrl._emitterInfos?[0]?.Emitter != null)
            {
                if (flow.Ctrl._cancellation != null) { FollowGame(flow); continue; }
                if (flow.Playing && Count(flow.Ctrl) > 0) continue;
                flow.Playing = false;
                if (flow.GameAnchor != null && !outlet.GameFlows.Skip(i + 1).Any(f => !f.Playing &&
                    f.GameAnchor == flow.GameAnchor && f.GameSource == flow.GameSource)) continue;
                flow.Ctrl.Dispose();
            }
            else if (flow.Ctrl._parent != null) UnityEngine.Object.Destroy(flow.Ctrl._parent.gameObject);
            outlet.GameFlows.RemoveAt(i);
        }
    }
    internal static void Tick()
    {
        if (!Plugin.ParticlesActive) return;
        TrimBudgets();
        bool constructed = false;
        foreach (var d in Outlets.Values)
        {
            TickGame(d);
            if (d.World != null && d.World.Solver == null)
            {
                d.World = null; d.Pool = null; d.Anchor = null; d.Flows.Clear();
            }
            foreach (var flow in d.Flows)
            {
                if (!flow.Playing) continue;
                int active = Count(flow.Ctrl);
                if (!flow.Reported && active > 0)
                { if (Plugin.Debug.Value) Plugin.Trace($"Native withdrawal particles active: route={d.Route}, count={active}."); flow.Reported = true; }
                if (!flow.Reported && Time.realtimeSinceStartupAsDouble - flow.Started > 5)
                {
                    var e = flow.Ctrl._emitterInfos[0].Emitter;
                    if (Plugin.Debug.Value) Plugin.Trace($"Native withdrawal has no active particles yet: route={d.Route}, loaded={e?.isLoaded}, enabled={e?.enabled}, speed={e?.speed}, solverActive={e?.solver?.isActiveAndEnabled}, objectActive={e?.gameObject.activeInHierarchy}.");
                    flow.Reported = true;
                }
                if (active == 0 && flow.Ctrl._cancellation == null)
                    flow.Playing = false;
            }
            // Retain one idle controller. Active controllers are limited by their
            // actual particles, and deposits no longer occupy a native controller.
            bool idle = false;
            for (int i = d.Flows.Count - 1; i >= 0; i--)
            {
                var flow = d.Flows[i];
                if (flow.Playing || flow.Ctrl._cancellation != null) continue;
                if (!idle) { idle = true; continue; }
                flow.Ctrl.Dispose(); d.Flows.RemoveAt(i);
            }
            if (!Plugin.Leak.Value || Plugin.NativeAmount.Value == 0) { d.PendingScale = 0; continue; }
            if (d.Pool == null && d.PendingScale == 0 && d.Flows.Count == 0) continue;
            if (!Runtime.Alive(d.Person.Human) || d.Person.Human.IsReloading || !d.Person.Human.Component.gameObject.activeInHierarchy) continue;
            if (d.World == null && !idle) Prepare(d.Person, d.Route);
            if (!constructed && d.World == null && !idle &&
                d.Source?._scene != null && !d.Source._scene.IsDisposed && !d.Source._scene.IsEnded)
            {
                d.Flows.Add(new Flow { Ctrl = CreateController(d.Source._scene, d.PatternName, d.Pool, d.Anchor,
                    d.Setup, d.Pattern, Plugin.NativeAmount.Value, Plugin.NativeSpeed.Value, Plugin.DripLifetime.Value) });
                constructed = true;
            }
            var origin = Origin(d.Person, d.Route);
            if (d.Pool == null || origin == null)
            {
                if (d.PendingScale > 0 && !d.MissingReported)
                { if (Plugin.Debug.Value) Plugin.Trace($"Waiting for the recipient's native withdrawal recipe: route={d.Route}."); d.MissingReported = true; }
                continue;
            }
            d.Anchor.SetPositionAndRotation(origin.TransformPoint(d.Offset + Plugin.DripOffset), origin.rotation * d.Rotation);
            if (d.PendingScale > 0 && d.Flows.All(f => f.Playing || f.Ctrl._cancellation != null))
            {
                // The H resource table may already be gone. A world recipe can
                // create another native controller without erasing a live burst.
                d.World ??= WorldDripSource.Get();
                d.Flows.Add(new Flow { Ctrl = d.World.CreateController(d.Anchor) });
            }
            foreach (var flow in d.Flows)
                if (flow.Playing || flow.Ctrl._cancellation != null) flow.Ctrl.OnFixedUpdate();
            if (d.PendingScale > 0 && d.Flows.Count > 0) PlayNext(d);
        }
    }

    private static void PlayNext(Outlet outlet)
    {
        var flow = outlet.Flows.Find(f => !f.Playing && f.Ctrl._cancellation == null);
        if (flow == null) return; // The cancelled native task will release its controller on the player loop.
        var ctrl = flow.Ctrl;
        Configure(ctrl, outlet.Pattern, Plugin.NativeAmount.Value * outlet.PendingScale, Plugin.NativeSpeed.Value, Plugin.DripLifetime.Value);
        ctrl.OnFixedUpdate();
        outlet.LeakageBudget.Begin(ctrl);
        try { ctrl.Play(new Il2CppSystem.Nullable<float>(.5f)); }
        catch { Stop(flow); throw; }
        flow.Playing = true;
        flow.Reported = false;
        flow.Started = Time.realtimeSinceStartupAsDouble;
        outlet.Flows.Remove(flow);
        outlet.Flows.Add(flow);
        outlet.PendingScale = 0;
        if (Plugin.Debug.Value) Plugin.Trace($"Native withdrawal Play: route={outlet.Route}, particles={ctrl._parameterInfos[0].Params[0].Num}, speed={ctrl._parameterInfos[0].Params[0].Speed(.5f)}.");
    }

    internal static void TrimBudgets()
    {
        bool shared = Plugin.ShareLeakageLimit.Value;
        if (shared) foreach (var budget in SharedLeakageBudgets) budget.Trim();
        foreach (var outlet in Outlets.Values)
        {
            if (!shared) outlet.LeakageBudget.Trim();
            outlet.GameBudget.Trim();
        }
    }

    private static void Stop(Flow flow, bool disableEmitters = false)
    {
        // PlayAsync finishes by calling CancelShoot on the controller's current token.
        // Let it clear its own token before reusing this controller for another burst.
        if (disableEmitters) flow.Ctrl.CancelShoot();
        else flow.Ctrl._cancellation?.Cancel();
        var infos = flow.Ctrl._emitterInfos;
        if (infos != null) for (int i = 0; i < infos.Length; i++)
        {
            var emitter = infos[i].Emitter;
            PhysicsCarry.EraseEmitter(emitter);
            if (disableEmitters && emitter != null) emitter.enabled = false;
        }
        flow.Playing = false;
    }

    private static int Count(ObiEmitterCtrl ctrl)
    {
        int count = 0;
        var infos = ctrl._emitterInfos;
        if (infos != null) for (int i = 0; i < infos.Length; i++) if (infos[i].Emitter != null) count += infos[i].Emitter.activeParticleCount;
        return count;
    }
    internal static void Wash(PersonState person)
    {
        for (int route = 0; route < SharedLeakageBudgets.Length; route++)
        {
            if (!Outlets.TryGetValue((person, route), out var outlet)) continue;
            outlet.PendingScale = 0;
            foreach (var flow in outlet.Flows) Stop(flow);
            foreach (var flow in outlet.GameFlows) Stop(flow);
        }
    }
    internal static void Clear()
    {
        ClearGame();
        foreach (var d in Outlets.Values)
        {
            if (d.World != null && d.World.Solver == null) continue;
            foreach (var flow in d.Flows)
            {
                Stop(flow, disableEmitters: true);
                flow.Ctrl.Dispose();
            }
            if (d.Anchor != null) UnityEngine.Object.Destroy(d.Anchor.gameObject);
        }
        foreach (var budget in SharedLeakageBudgets) budget.ForgetAll();
        Outlets.Clear();
        configurations.Clear();
        WorldDripSource.Clear();
    }
    internal static void ClearGame()
    {
        foreach (var outlet in Outlets.Values)
        {
            foreach (var flow in outlet.GameFlows)
            {
                if (flow.Ctrl._parent == null) continue;
                if (flow.Ctrl._emitterInfos?[0]?.Emitter == null) UnityEngine.Object.Destroy(flow.Ctrl._parent.gameObject);
                else { Stop(flow, true); flow.Ctrl.Dispose(); }
            }
            outlet.GameFlows.Clear();
        }
    }
}
