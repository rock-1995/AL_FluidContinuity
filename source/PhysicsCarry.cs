using AL.H;
using Character;
using Obi;
using UnityEngine;

namespace AL_FluidContinuity;

// Keep the game's existing solver/emitter objects alive through H teardown.
// No new solver, particle material, or artificial particle lifetime is introduced.
internal static class PhysicsCarry
{
    private sealed class Carry
    {
        internal ObiEmitterCtrl Ctrl = null!;
        internal bool Deferred;
        internal readonly Dictionary<(IntPtr emitter, int particle), IntPtr> ParticleOwners = new();
        internal readonly Dictionary<IntPtr, (Human human, Matrix4x4 matrix)> Owners = new();
    }
    private sealed class Parent
    {
        internal Transform Object = null!;
        internal Transform Original;
    }
    private static readonly Dictionary<IntPtr, Carry> Carries = new();
    private static readonly Dictionary<IntPtr, Parent> Parents = new();
    private static readonly HashSet<IntPtr> PendingMoves = new();
    private static bool _releasing;
    private static bool Enabled => Plugin.Keep && NativeSlime.Normal && Plugin.Physics.Value && !_releasing;
    private static int ParticleCount(ObiEmitterCtrl ctrl)
    {
        int count = 0; var infos = ctrl._emitterInfos;
        if (infos != null) for (int i = 0; i < infos.Length; i++) if (infos[i].Emitter != null) count += infos[i].Emitter.activeParticleCount;
        return count;
    }
    internal static void Boundary()
    {
        if (!Enabled || !(ObiFluid.Instance != null)) return;
        var candidates = new List<Human>();
        var actors = HScene.Instance?.Actors;
        if (actors != null) for (int i = 0; i < actors.Length; i++)
            if (actors[i] != null && actors[i].Active && Runtime.Alive(actors[i].Human)) candidates.Add(actors[i].Human);
        foreach (var carry in Carries.Values)
            foreach (var owner in carry.Owners.ToArray())
                if (Runtime.Alive(owner.Value.human)) carry.Owners[owner.Key] = (owner.Value.human, owner.Value.human.Transform.localToWorldMatrix);
        var fluids = ObiFluid.Instance._objFluidCtrls;
        if (fluids == null) return;
        foreach (var pair in fluids)
        {
            var ctrls = pair.Value?.Ctrls;
            if (ctrls == null) continue;
            for (int i = 0; i < ctrls.Length; i++)
            {
                var ctrl = ctrls[i];
                if (!NativeSlime.Contains(ctrl) || ParticleCount(ctrl) == 0) continue;
                var carry = new Carry { Ctrl = ctrl };
                var infos = ctrl._emitterInfos;
                for (int e = 0; e < infos.Length; e++)
                {
                    var emitter = infos[e].Emitter;
                    if (emitter == null || emitter.solver == null) continue;
                    for (int p = 0; p < emitter.activeParticleCount; p++)
                    {
                        int index = emitter.solverIndices[p];
                        Vector3 position = emitter.solver.transform.TransformPoint((Vector3)emitter.solver.renderablePositions[index]);
                        var owner = ClosestPerson(position, candidates, pair.Key);
                        carry.ParticleOwners[(emitter.Pointer, index)] = owner.Pointer;
                        carry.Owners[owner.Pointer] = (owner, owner.Transform.localToWorldMatrix);
                    }
                }
                Carries[ctrl.Pointer] = carry;
                Protect(ctrl);
            }
        }
    }
    internal static void BeforeEntry()
    {
        // Only remember existing carriers before native placement; do not touch a loading scene's emitters.
        if (!Enabled) return;
        foreach (var carry in Carries.Values)
            foreach (var owner in carry.Owners.ToArray())
                if (Runtime.Alive(owner.Value.human)) carry.Owners[owner.Key] = (owner.Value.human, owner.Value.human.Transform.localToWorldMatrix);
    }
    private static Human ClosestPerson(Vector3 position, List<Human> candidates, Human fallback)
    {
        Human closest = fallback; float best = float.PositiveInfinity;
        foreach (var human in candidates)
        {
            var colliders = human.Body.GetColliders();
            bool usedCollider = false;
            if (colliders != null)
            {
                int count = colliders.Cast<Il2CppSystem.Collections.Generic.IReadOnlyCollection<Collider>>().Count;
                for (int c = 0; c < count; c++)
                {
                    var collider = colliders[c];
                    if (collider == null || !collider.enabled || !collider.gameObject.activeInHierarchy) continue;
                    usedCollider = true;
                    float distance = (collider.ClosestPoint(position) - position).sqrMagnitude;
                    if (distance < best) { best = distance; closest = human; }
                }
            }
            if (!usedCollider)
                foreach (var key in new[] { Table.RefObjKey.HeadParent, Table.RefObjKey.a_n_bust, Table.RefObjKey.a_n_kokan, Table.RefObjKey.a_n_ana })
                {
                    var bone = human.GetRefTransform(key);
                    if (bone == null) continue;
                    float distance = (bone.position - position).sqrMagnitude;
                    if (distance < best) { best = distance; closest = human; }
                }
        }
        return closest;
    }
    internal static void QueueMove(Human human) { if (human != null && Enabled) PendingMoves.Add(human.Pointer); }
    internal static void QueueSceneMoves()
    {
        if (!Runtime.Entering || !Enabled) return;
        foreach (var carry in Carries.Values) foreach (var owner in carry.Owners.Keys) PendingMoves.Add(owner);
    }
    internal static void Reparent(Transform transform)
    {
        if (transform == null || Runtime.Root == null) return;
        PreserveCollisionWorld(transform.GetComponent<ObiSolver>());
        if (Parents.ContainsKey(transform.Pointer)) return;
        Parents[transform.Pointer] = new() { Object = transform, Original = transform.parent };
        transform.SetParent(Runtime.Root, true);
    }
    internal static void PreserveCollisionWorld(ObiSolver solver)
    {
        // A retained solver must not outlive its shared collision data.
        // Keep the grid with our persistent solver hierarchy. DontDestroyOnLoad
        // alone is ineffective when the game has parented it under a manager.
        // Native reference counting still destroys it after the last solver.
        var world = solver?.implementation?.TryCast<BurstSolverImpl>()?.colliderGrid;
        if (world != null && Runtime.Root != null && world.transform.parent != Runtime.Root)
            world.transform.SetParent(Runtime.Root, true);
    }
    private static void Protect(ObiEmitterCtrl ctrl)
    {
        // The solver keeps its native renderer components and world transform.
        var infos = ctrl._emitterInfos;
        if (infos != null) for (int i = 0; i < infos.Length; i++)
        {
            var emitter = infos[i].Emitter;
            if (emitter == null || emitter.activeParticleCount == 0) continue;
            emitter.speed = 0;
            if (emitter.solver != null) Reparent(emitter.solver.transform);
        }
        if (ctrl._parent != null) Reparent(ctrl._parent);
    }
    internal static bool Stop(ObiEmitterCtrl ctrl)
    {
        if (!Enabled || !Carries.ContainsKey(ctrl.Pointer)) return false;
        var infos = ctrl._emitterInfos;
        if (infos != null) for (int i = 0; i < infos.Length; i++) if (infos[i].Emitter != null) infos[i].Emitter.speed = 0;
        return true;
    }
    internal static bool DeferDispose(ObiEmitterCtrl ctrl)
    {
        if (!Enabled || !Carries.TryGetValue(ctrl.Pointer, out var carry) || ParticleCount(ctrl) == 0) return false;
        ctrl.CancelShoot(); Protect(ctrl); carry.Deferred = true;
        return true;
    }
    internal static void Tick()
    {
        if (Carries.Count == 0) return;
        foreach (var pair in Carries.ToArray())
        {
            var carry = pair.Value;
            if (carry.Ctrl._parent == null || ParticleCount(carry.Ctrl) == 0)
            {
                Carries.Remove(pair.Key);
                if (carry.Deferred) Release(carry);
                continue;
            }
            // Only native H placement/disposal requests relocation; ordinary walking is never followed.
            foreach (var anchor in carry.Owners.ToArray())
            {
                var owner = anchor.Value.human;
                if (!PendingMoves.Contains(anchor.Key) || !Runtime.Alive(owner)) continue;
                var current = owner.Transform.localToWorldMatrix;
                if (current != anchor.Value.matrix)
                {
                    var delta = current * anchor.Value.matrix.inverse;
                    var infos = carry.Ctrl._emitterInfos;
                    if (infos != null && Enumerable.Range(0, infos.Length).Any(i => infos[i].Emitter != null && infos[i].Emitter.solver != null && infos[i].Emitter.solver.simulationInFlight)) continue;
                    if (infos != null) for (int e = 0; e < infos.Length; e++)
                    {
                        var emitter = infos[e].Emitter;
                        if (emitter == null || emitter.solver == null) continue;
                        for (int i = 0; i < emitter.activeParticleCount; i++)
                        {
                            int particle = emitter.solverIndices[i];
                            if (!carry.ParticleOwners.TryGetValue((emitter.Pointer, particle), out var particleOwner) || particleOwner != anchor.Key) continue;
                            Vector3 local = emitter.solver.positions[particle];
                            var world = emitter.solver.transform.TransformPoint(local);
                            emitter.TeleportParticle(i, emitter.solver.transform.InverseTransformPoint(delta.MultiplyPoint3x4(world)));
                        }
                    }
                }
                carry.Owners[anchor.Key] = (owner, current);
            }
        }
        foreach (var key in PendingMoves.ToArray())
            if (Carries.Values.All(c => !c.Owners.TryGetValue(key, out var o) || !Runtime.Alive(o.human) || o.matrix == o.human.Transform.localToWorldMatrix)) PendingMoves.Remove(key);
        if (Carries.Count == 0 && !PhysicalDrips.HasResources) RestoreParents();
    }
    private static void Release(Carry carry)
    {
        _releasing = true;
        try { carry.Ctrl.Dispose(); }
        finally { _releasing = false; }
    }
    private static void RestoreParents()
    {
        foreach (var parent in Parents.Values)
            if (parent.Object != null && parent.Original != null) parent.Object.SetParent(parent.Original, true);
        Parents.Clear();
    }
    internal static void Clear()
    {
        _releasing = true;
        try
        {
            foreach (var carry in Carries.Values)
            {
                var infos = carry.Ctrl._emitterInfos;
                if (infos != null) for (int i = 0; i < infos.Length; i++) EraseEmitter(infos[i].Emitter);
                if (carry.Deferred) carry.Ctrl.Dispose();
            }
            Carries.Clear(); PendingMoves.Clear(); RestoreParents();
        }
        finally { _releasing = false; }
    }
    internal static void ClearLive()
    {
        var fluid = ObiFluid.Instance;
        if (fluid == null) return;
        var groups = new Dictionary<IntPtr, FluidCtrl>();
        var map = fluid._objFluidCtrls;
        if (map != null) foreach (var pair in map) if (pair.Value != null) groups[pair.Value.Pointer] = pair.Value;
        var list = fluid._fluidCtrls;
        if (list != null) for (int i = 0; i < list.Count; i++) if (list[i] != null) groups[list[i].Pointer] = list[i];
        foreach (var group in groups.Values)
        {
            var ctrls = group.Ctrls;
            if (ctrls == null) continue;
            for (int j = 0; j < ctrls.Length; j++)
            {
                var ctrl = ctrls[j];
                if (!NativeSlime.Contains(ctrl)) continue;
                ctrl.CancelShoot();
                var infos = ctrl._emitterInfos;
                if (infos == null) continue;
                for (int e = 0; e < infos.Length; e++) EraseEmitter(infos[e].Emitter);
            }
        }
    }
    internal static void Wash(Human human)
    {
        IntPtr key = human.Pointer;
        PendingMoves.Remove(key);
        foreach (var carry in Carries.Values)
        {
            if (!carry.Owners.Remove(key)) continue;
            var infos = carry.Ctrl._emitterInfos;
            if (infos != null) foreach (var info in infos)
            {
                var emitter = info.Emitter;
                if (emitter == null || !emitter.isLoaded) continue;
                for (int i = emitter.activeParticleCount - 1; i >= 0; i--)
                    if (carry.ParticleOwners.TryGetValue((emitter.Pointer, emitter.solverIndices[i]), out var owner) && owner == key)
                        emitter.DeactivateParticle(i);
            }
            foreach (var particle in carry.ParticleOwners.Where(pair => pair.Value == key).Select(pair => pair.Key).ToArray())
                carry.ParticleOwners.Remove(particle);
        }
    }
    internal static void EraseEmitter(ObiEmitter emitter)
    {
        if (emitter == null) return;
        emitter.speed = 0;
        emitter.emitPoints?.Clear();
        var solver = emitter.solver;
        if (!emitter.isLoaded || solver == null) return;
        if (solver.simulationInFlight) solver.CompleteSimulation();
        emitter.KillAll();
        // KillAll only zeros lifetimes. Deactivate through the native emitter API
        // as well, so cleanup works even when simulation is paused during a transition.
        for (int i = emitter.activeParticleCount - 1; i >= 0; i--) emitter.DeactivateParticle(i);
    }
}
