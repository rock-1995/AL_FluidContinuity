using AL.H;
using AL.H.List;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using Obi;
using UnityEngine;
using Object = UnityEngine.Object;

namespace AL_FluidContinuity;

// A world character can have a saved pregnancy residual before any H scene exists.
// Clone the game's single semen solver branch, including its original surface renderer.
internal sealed class WorldDripSource
{
    private static WorldDripSource current;
    private const string SceneBundle = "h/scene/hscene.unity3d";
    internal readonly ObiSolver Solver;
    internal readonly ObiFluid.PoolManager Pool;
    private readonly HScene lookup;
    private readonly string patternName;
    internal readonly Il2CppReferenceArray<EmitterParameterInfo> Pattern;
    internal readonly SetupInfo Setup;
    internal readonly Vector3 Offset;
    internal readonly Quaternion Rotation;

    internal static WorldDripSource Get()
    {
        if (current?.Solver == null) current = new WorldDripSource();
        return current;
    }

    private WorldDripSource()
    {
        var recipe = ReadTable<SiruObiInfoTable>("h/list/siru/obi/000_01.unity3d", "som_00", "lib000_01").Table[1][0].Info;
        recipe.Initialize(.5f);
        var info = recipe.Param;
        Setup = info.SetupInfo;
        Offset = recipe.OffsetPos.Value;
        Rotation = Quaternion.Euler(recipe.OffsetRot.Value);
        var pattern = info.EmitterPtn;
        patternName = pattern.Asset;
        Pattern = ReadTable<EmitterParameterInfoTable>(pattern.Bundle, pattern.Asset, pattern.Manifest).Data;
        var prefab = AssetBundleManager.LoadAsset<GameObject>(SceneBundle, "hscene", null)?.GetAsset();
        try
        {
            if (prefab == null) throw new InvalidOperationException("Could not load the native HScene prefab for world drips.");
            var nativeEmitter = prefab.GetComponentInChildren<ObiFluid>(true)._objPrefab[0];
            var nativeSolver = nativeEmitter.GetComponentInParent<ObiSolver>(true);
            Solver = Object.Instantiate(nativeSolver);
            Solver.name = "FluidContinuity world solver";
            NativeSlime.RegisterOrdinaryPool(Solver);
            var emitter = Solver.GetComponentInChildren<ObiEmitter>(true);
            Pool = new ObiFluid.PoolManager(new Il2CppReferenceArray<GameObject>(new[] { emitter.gameObject }));

            // The native controller reads this instance field only in its constructor.
            // Keep the table holder inactive for its entire lifetime so HScene never starts.
            var holder = new GameObject("FluidContinuity withdrawal parameters");
            holder.SetActive(false);
            holder.transform.SetParent(Solver.transform, false);
            lookup = holder.AddComponent<HScene>();
            lookup._sResource = new HScene.Resource();
            lookup.ResourceData.EmitterParameterInfoTable[patternName] = Pattern;
        }
        catch
        {
            if (Solver != null) Object.Destroy(Solver.gameObject);
            throw;
        }
        finally { AssetBundleManager.UnloadAssetBundle(SceneBundle, false, null); }
    }

    private static T ReadTable<T>(string bundle, string asset, string manifest)
    {
        var data = AssetBundleManager.LoadAsset<TextAsset>(bundle, asset, manifest)?.GetAsset();
        try
        {
            if (data == null) throw new InvalidOperationException($"Missing withdrawal table {bundle}/{asset}.");
            return MemoryPack.MemoryPackSerializer.Deserialize<T>(new Il2CppSystem.ReadOnlySpan<byte>(data.bytes), null);
        }
        finally { AssetBundleManager.UnloadAssetBundle(bundle, false, manifest); }
    }

    internal ObiEmitterCtrl CreateController(Transform anchor) =>
        PhysicalDrips.CreateController(lookup, patternName, Pool, anchor, Setup, Pattern,
            Plugin.NativeAmount.Value, Plugin.NativeSpeed.Value, Plugin.DripLifetime.Value);

    internal static void Clear()
    {
        if (current?.Solver != null) Object.Destroy(current.Solver.gameObject);
        current = null;
    }
}
