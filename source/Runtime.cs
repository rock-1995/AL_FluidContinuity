using AL.H;
using Character;
using UnityEngine;
using Random = System.Random;
using Parts = Character.HumanCloth.Define.TransparencyParts;

namespace AL_FluidContinuity;

internal sealed class PersonState
{
    internal Human Human;
    internal string Key;
    internal bool Persistent, InWater;
    internal readonly byte[] Stains = new byte[5];
    internal readonly float[] ClothWets = new float[4], Transparencies = new float[4];
    internal float Wet, Sweat;
    internal readonly bool[] Residual = new bool[2];
    internal readonly double[] Due = new double[2];
    internal double WetDue;
    internal PersonState(Human human) { Human = human; Key = "instance:" + human.Pointer; }
    internal void ObserveAndRestore(bool restore = true)
    {
        var s = Human.FileStatus;
        if (s == null) return;
        for (int i = 0; i < Stains.Length; i++)
        {
            var current = s.siruLv[i];
            Stains[i] = Math.Max(Stains[i], current);
            if (restore && current != Stains[i]) Human.SetSiruFlags((Human.Define.SiruParts)i, (Human.SiruLv)Stains[i]);
        }
        Wet = Rules.Retain(Wet, s.wetRate); Sweat = Rules.Retain(Sweat, s.sweatRate);
        if (restore && s.wetRate != Wet) Human.ChangeWet(Wet);
        if (restore && s.sweatRate != Sweat) Human.ChangeSweat(Sweat);
        for (int i = 0; i < 4; i++)
        {
            ClothWets[i] = Rules.Retain(ClothWets[i], s.ClothWets[i]);
            Transparencies[i] = Rules.Retain(Transparencies[i], s.ClothTransparencies[i]);
            if (restore && s.ClothWets[i] != ClothWets[i]) Human.Cloth.ChangeWet((Parts)i, ClothWets[i]);
            if (restore && s.ClothTransparencies[i] != Transparencies[i]) Human.Cloth.ChangeTransparency((Parts)i, Transparencies[i]);
        }
    }
}

internal static class Runtime
{
    internal static Transform Root = null!;
    internal static bool Clearing;
    internal static readonly HTransition Transition = new();
    internal static bool Ending => Transition.Ending;
    internal static bool Entering => Transition.Entering;
    internal static bool Transitioning => Transition.Busy;
    internal static readonly Dictionary<IntPtr, PersonState> People = new();
    private static readonly Dictionary<string, PersonState> Actors = new();
    private static readonly Random Rng = new();
    private static double _next;
    private static readonly TimeObserver Clock = new();
    private static bool _wasEnabled = true;
    private static double _transitionStarted;
    private static bool _pendingReported;
    private static string _loadStage = "";
    internal static PersonState Register(Human human)
    {
        if (!People.TryGetValue(human.Pointer, out var p)) People[human.Pointer] = p = new(human);
        return p;
    }
    internal static bool Alive(Human human) => human != null && !human.Disposed && human.Component != null;
    private static void BindActor(Human human, AL.User.ActorData data)
    {
        if (!Alive(human) || data == null) return;
        string key = "actor:" + data.UniqueID + ":" + data.DataID;
        if (Actors.TryGetValue(key, out var state))
        {
            // Keep the old instance as an alias while native high/low models overlap during a transition.
            state.Human = human;
            People[human.Pointer] = state;
        }
        else
        {
            state = Register(human);
            // Keep its original cache key so a first world binding doesn't invalidate textures.
            state.Persistent = true;
            Actors[key] = state;
        }
    }
    internal static void Discover()
    {
        if (!Plugin.Active) return;
        if (Manager.Game.Instance != null)
        {
            var game = Manager.Game.Instance;
            var heroines = game._heroines;
            if (heroines != null) for (int i = 0; i < heroines.Count; i++)
                if (heroines[i] != null) BindActor(heroines[i].Human, heroines[i].BaseData);
            if (game.Player != null) BindActor(game.Player.CharacterGrid?.Chara, game.Player.BaseData);
        }
        if (!Ending && HScene.Instance != null && HScene.Instance.Actors != null)
        {
            var cast = HScene.Instance.Actors;
            for (int i = 0; i < cast.Length; i++)
                if (cast[i]?.Actor != null) BindActor(cast[i].Human, cast[i].Actor.BaseData);
        }
        var humans = Human._list;
        if (humans == null) return;
        WearSurfaces.BeginDiscovery();
        for (int i = 0; i < humans.Count; i++)
        {
            var human = humans[i];
            if (!Alive(human)) continue;
            var p = Register(human);
            if (p.Human.Pointer == human.Pointer && !human.IsReloading) WaterScope.Observe(p);
            if (!p.InWater)
            {
                if (Plugin.Keep) p.ObserveAndRestore(!Transitioning && !human.IsReloading);
                CanvasStore.Discover(p);
            }
            try { WearSurfaces.Discover(p); }
            catch (Exception ex) { Plugin.Error("Discover hair", ex); }
            try { if (!human.IsReloading) VisibleSurface.Prepare(human); }
            catch (Exception ex) { Plugin.Error("Queue attachment preparation", ex); }
        }
        WearSurfaces.EndDiscovery();
        VisibleSurface.ReleaseInvalid();
    }
    internal static void Tick()
    {
        MassageScope.Poll();
        if (MassageScope.Active) return;
        if (!Plugin.Enabled.Value)
        {
            if (_wasEnabled) { SlimeMaterial.SetEnabled(false); CanvasStore.RestoreEffects(); Clear("disabled", false); Transition.Reset(); }
            _wasEnabled = false; return;
        }
        if (!_wasEnabled) SlimeMaterial.SetEnabled(true);
        _wasEnabled = true;
        // Run before the transition gate and before any retention can restore stale state.
        var save = Manager.Game.Instance?.SaveData;
        if (save?.Cycle != null)
        {
            var change = Clock.Observe(save.Pointer.ToInt64(), save.Cycle.TimeZone);
            if (change == TimeObserver.Change.Save) { Clear("save changed", false); Transition.Reset(); }
            else if (change == TimeObserver.Change.Time) Clear("time zone changed to " + save.Cycle.TimeZone);
        }
        // The native pool is already registered before H finishes loading. Its
        // independent empty display can warm during those loading frames, without
        // reading a character that is still being rebuilt.
        bool preparedDisplay = false;
        try { preparedDisplay = AdhesionSolver.PrepareNext(); }
        catch (Exception ex) { Plugin.Error("Prepare attachment display", ex); }
        if (Transitioning) { ReportPending(); return; }
        NativeSlime.Poll();
        try { if (!preparedDisplay && !WearSurfaces.PrepareNext()) VisibleSurface.PrepareNext(); }
        catch (Exception ex) { Plugin.Error("Prepare attachment surface", ex); }
        PhysicsCarry.Tick();
        try { PhysicalDrips.Tick(); }
        catch (Exception ex) { Plugin.Error("Tick native withdrawal", ex); }
        try { WearSurfaces.Tick(); }
        catch (Exception ex) { Plugin.Error("Update hair", ex); }
        if (Time.timeAsDouble < _next) return;
        _next = Time.timeAsDouble + .25;
        Discover();
        HScene scene = (HScene.Instance != null) ? HScene.Instance : null;
        bool inH = Transition.Ready && scene != null && !scene.IsEnded && !scene.IsDisposed;
        foreach (var p in People.Values.Distinct().ToArray())
        {
            if (!Alive(p.Human))
            {
                if (!p.Persistent) CanvasStore.ReleasePerson(p);
                foreach (var key in People.Where(x => ReferenceEquals(x.Value, p)).Select(x => x.Key).ToArray()) People.Remove(key);
                continue;
            }
            if (p.InWater || p.Human.IsReloading || !p.Human.Component.gameObject.activeInHierarchy) continue;
            // A missing native clothing component must not abort residual scheduling.
            try { CanvasStore.ApplyEffects(p); }
            catch (Exception ex) { Plugin.Error("Apply native fluid effects", ex); }
            if (Plugin.Leak.Value)
                for (int route = 0; route < 2; route++)
                    CheckResidual(p, route, Time.timeAsDouble);
            if (inH && Plugin.Arousal.Value && Time.timeAsDouble >= p.WetDue)
            {
                var actor = SceneActors.Find(scene, p.Human);
                var gauge = actor?.GetGauge();
                var sliders = scene.GaugeController?._sliders;
                float percent = gauge != null && sliders != null && gauge._index >= 0 && gauge._index < sliders.Length && sliders[gauge._index] != null
                    ? 100 * sliders[gauge._index].NormalizedValue : 0;
                if (actor != null && actor.Active && actor.Sex == 1 && percent >= Plugin.Threshold.Value)
                {
                    p.WetDue = Time.timeAsDouble + Plugin.ArousalInterval.Value;
                    ApplyOutletEffects(p, false, true);
                }
            }
        }
    }
    private static void Schedule(PersonState p, int route) => p.Due[route] = Time.timeAsDouble + Rules.NextDelay(Plugin.LeakMin.Value, Plugin.LeakMax.Value, Rng.NextDouble());
    private static void CheckResidual(PersonState p, int route, double now)
    {
        bool linked = route == 0 && PregnancyResidual.Enabled;
        if (!linked && !p.Residual[route]) return;
        if (p.Due[route] == 0) { Schedule(p, route); return; }
        if (now < p.Due[route]) return;
        Schedule(p, route);
        float scale = linked ? PregnancyResidual.For(p.Human) : 1f;
        if (Rules.ShouldDrip(Plugin.LeakChance.Value, scale, Rng.NextDouble()))
            ApplyOutletEffects(p, route == 1, false, scale);
    }
    internal static void Inside(Counter counter, Counter.Target target, Counter.Kind kind)
    {
        if (!Plugin.Active || !Plugin.Leak.Value || !Rules.IsInsideEvent((int)target, (int)kind) || !(HScene.Instance != null)) return;
        var scene = HScene.Instance;
        if (scene.Counter?.Pointer != counter.Pointer || scene.Controller == null) return;
        var controller = scene.Controller;
        bool anal = Rules.IsAnal((int)kind, controller.GetInsetType() == PostureSubSelecter.ChangeData.Insert.Anal);
        var actors = controller._actors;
        if (actors == null) return;
        // _actors belongs to the currently executing motion, unlike the scene's full cast.
        // It excludes the idle observer in the game's normal one-at-a-time 3P motions.
        for (int i = 0; i < actors.Length; i++)
        {
            var a = actors[i];
            if (a == null || !a.Active || a.Sex != 1 || a.IsMan || (a.IsPC && a.IsFutanari)) continue;
            var p = Register(a.Human);
            int route = anal ? 1 : 0;
            bool linked = route == 0 && PregnancyResidual.Enabled;
            if (!p.Residual[route] && !linked) Schedule(p, route);
            p.Residual[route] = true;
            if (linked) continue; // Keep event history for the toggle. Only a positive residual roll needs an emitter.
            try { PhysicalDrips.Prepare(p, route); }
            catch (Exception ex) { Plugin.Error("Prepare native withdrawal", ex); }
            if (Plugin.Debug.Value) Plugin.Trace($"Residual armed: actor={a.Index}, route={route}, kind={kind}");
        }
    }
    private static void ApplyOutletEffects(PersonState p, bool anal, bool arousal, float residualScale = 1f)
    {
        if (!Plugin.Active) return;
        var human = p.Human;
        if (human.GetRefTransform(anal ? Table.RefObjKey.a_n_ana : Table.RefObjKey.a_n_kokan) == null) return;
        if (!arousal)
            try { PhysicalDrips.Request(p, anal ? 1 : 0, residualScale); }
            catch (Exception ex) { Plugin.Error("Request native withdrawal", ex); }
        var part = anal ? Parts.BackDown : Parts.FrontDown;
        int index = (int)part;
        var status = human.FileStatus;
        human.Cloth.ChangeWet(part, Math.Max(status.ClothWets[index], Plugin.ClothWet.Value));
        human.Cloth.ChangeTransparency(part, Math.Max(status.ClothTransparencies[index], Plugin.ClothTransparency.Value));
        if (Plugin.Keep) p.ObserveAndRestore();
        if (Plugin.Debug.Value) Plugin.Trace($"{(arousal ? "Arousal" : "Leak")}: person={human.Pointer}, part={part}");
    }
    internal static void BeginH(AL.H.Parameter parameter, out int ticket)
    {
        ticket = 0;
        if (!Plugin.Active) return;
        ticket = Transition.Begin();
        _transitionStarted = Time.realtimeSinceStartupAsDouble;
        _pendingReported = false;
        LoadStage("InitializeParameter entered; regular effect updates suspended");
        var humans = parameter.Humans;
        if (humans != null) for (int i = 0; i < humans.Length; i++) if (Alive(humans[i]))
        {
            var p = Register(humans[i]);
            if (Plugin.Keep) p.ObserveAndRestore(false);
        }
        PhysicsCarry.BeforeEntry();
        LoadStage("entry state captured; waiting for native initialization task");
    }
    internal static void EndH(out int ticket)
    {
        ticket = 0;
        if (!Plugin.Active || Ending) return;
        bool wasReady = Transition.Ready;
        ticket = Transition.End();
        _transitionStarted = Time.realtimeSinceStartupAsDouble;
        _pendingReported = false;
        var timer = Plugin.Debug.Value ? System.Diagnostics.Stopwatch.StartNew() : null;
        if (Plugin.Debug.Value) Plugin.Trace("H end: preserving participant surfaces before native cleanup.");
        if (Plugin.Active)
        {
            var actors = HScene.Instance?.Actors;
            if (Plugin.Keep && actors != null) for (int i = 0; i < actors.Length; i++)
            {
                var actor = actors[i];
                if (actor == null || !Alive(actor.Human)) continue;
                try
                {
                    if (actor.Actor != null) BindActor(actor.Human, actor.Actor.BaseData);
                    var p = Register(actor.Human);
                    p.ObserveAndRestore(false);
                    CanvasStore.CaptureHExit(p, actor.Human);
                }
                catch (Exception ex) { Plugin.Error("Preserve H participant on exit", ex); }
            }
            if (Plugin.Debug.Value) Plugin.Trace($"H end: participant state saved ({timer.ElapsedMilliseconds} ms).");
            try { PhysicalDrips.PrepareForExit(); }
            catch (Exception ex) { Plugin.Error("Prepare residual at H exit", ex); }
            if (wasReady && Plugin.Keep && Plugin.Physics.Value)
            {
                if (Plugin.Debug.Value) Plugin.Trace("H end: physical carry begin.");
                PhysicsCarry.Boundary();
                if (Plugin.Debug.Value) Plugin.Trace($"H end: physical carry complete ({timer.ElapsedMilliseconds} ms total).");
            }
            else PhysicalDrips.ClearGame();
        }
        if (Plugin.Debug.Value) Plugin.Trace($"H end: preservation prefix complete ({timer.ElapsedMilliseconds} ms); returning to native cleanup.");
    }
    internal static void BeginCompleted(int ticket)
    {
        if (!Transition.CompleteBegin(ticket)) return;
        if (Plugin.Debug.Value) Plugin.Trace("H begin: native initialization task completed; regular effect updates resumed.");
    }
    internal static void EndCompleted(int ticket)
    {
        if (!Transition.CompleteEnd(ticket)) return;
        if (Plugin.Debug.Value) Plugin.Trace("H end: native cleanup task completed; regular effect updates resumed.");
    }
    internal static void LoadStage(string stage)
    {
        if (!Entering) return;
        _loadStage = stage;
        if (Plugin.Debug.Value) Plugin.Trace("H begin: " + stage + ".");
    }
    private static void ReportPending()
    {
        if (_pendingReported || Time.realtimeSinceStartupAsDouble - _transitionStarted < 15) return;
        _pendingReported = true;
        // Read-only diagnostic. Never complete or cancel the game's task on a timer.
        var scene = HScene.Instance;
        Plugin.Logger.LogWarning($"H transition still pending: entering={Entering}, stage={_loadStage}, loaded={scene?.Loaded}, disposed={scene?.IsDisposed}, ended={scene?.IsEnded}, nativeDecalPresent={AL.H.FFDecalProc.IsInstance()}.");
    }

    internal static void WashCharacter(Human human, string reason)
    {
        if (!Plugin.Enabled.Value || Clearing || !Alive(human)) return;
        TrailPhysics.FinishPendingSimulation();
        var person = Register(human);
        var models = new List<Human> { human };
        var live = Human._list;
        // A character can still have both its world and H models during a handoff.
        for (int i = 0; live != null && i < live.Count; i++)
        {
            var other = live[i];
            if (Alive(other) && other.Pointer != human.Pointer &&
                People.TryGetValue(other.Pointer, out var owner) && owner == person) models.Add(other);
        }

        Clearing = true;
        try
        {
            Array.Clear(person.Stains);
            Array.Clear(person.ClothWets);
            Array.Clear(person.Transparencies);
            Array.Clear(person.Due);
            person.Wet = person.Sweat = 0;
            PhysicalDrips.Wash(person);
            foreach (var model in models)
            {
                if (model.FileStatus != null)
                    for (int i = 0; i < person.Stains.Length; i++)
                        if (model.FileStatus.siruLv[i] != 0)
                            model.SetSiruFlags((Human.Define.SiruParts)i, Human.SiruLv.None);
                AdhesionSolver.Wash(model.Transform);
                TrailPhysics.Wash(model.Transform);
                PhysicsCarry.Wash(model);
            }
            WearSurfaces.Wash(person);
            CanvasStore.Wash(person, models);
            Plugin.Trace($"Cleared character fluid: {person.Key}, {reason}.");
        }
        finally { Clearing = false; }
    }

    internal static void Clear(string reason, bool cleanLive = true)
    {
        if (Clearing) return;
        Clearing = true;
        try
        {
            if (cleanLive)
            {
                    var humans = new Dictionary<IntPtr, Human>();
                    foreach (var p in People.Values) if (Alive(p.Human)) humans[p.Human.Pointer] = p.Human;
                    var live = Human._list;
                    if (live != null) for (int i = 0; i < live.Count; i++) if (Alive(live[i])) humans[live[i].Pointer] = live[i];
                    foreach (var h in humans.Values)
                    try
                    {
                        for (int i = 0; i < 5; i++) h.SetSiruFlags((Human.Define.SiruParts)i, Human.SiruLv.None);
                        h.ChangeWet(0); h.ChangeSweat(0);
                        for (int i = 0; i < 4; i++) { h.Cloth.ChangeWet((Parts)i, 0); h.Cloth.ChangeTransparency((Parts)i, 0); }
                        CanvasStore.ClearHuman(h);
                    }
                    catch (Exception ex) { Plugin.Error("Clear person", ex); }
            }
            CanvasStore.Clear(cleanLive);
            AdhesionSolver.Clear();
            WearSurfaces.Clear();
            PhysicalDrips.Clear();
            if (cleanLive) PhysicsCarry.ClearLive();
            PhysicsCarry.Clear();
            People.Clear();
            Actors.Clear();
            if (!cleanLive) Clock.Reset();
            if (Plugin.Debug.Value) Plugin.Trace("Cleared fluid state: " + reason);
        }
        finally { Clearing = false; }
    }
}
