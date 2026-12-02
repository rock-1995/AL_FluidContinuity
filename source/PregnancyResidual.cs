using System.Reflection;
using BepInEx.Unity.IL2CPP;
using Character;

namespace AL_FluidContinuity;

internal static class PregnancyResidual
{
    internal const string PluginId = "local.al.pregnancy.preview";
    private static readonly Lazy<Func<Human, float>> Reader = new(Bind);

    internal static bool Enabled => Plugin.ScaleByPregnancyResidual.Value && Reader.Value != null;

    internal static float For(Human human)
    {
        try { return Reader.Value(human); }
        catch (Exception ex)
        {
            Plugin.Error("Read AL Pregnancy residual for current character", ex);
            return 0f;
        }
    }

    private static Func<Human, float> Bind()
    {
        if (IL2CPPChainloader.Instance.Plugins.TryGetValue(PluginId, out var plugin) && plugin.Instance != null)
        {
            var runtime = plugin.Instance.GetType().Assembly.GetType("ALPregnancy.PregnancyRuntime");
            var find = runtime?.GetMethod("FindVisualRecord", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                null, new[] { typeof(Human) }, null);
            var residual = find?.ReturnType.GetProperty("Residual");
            if (residual?.PropertyType == typeof(double))
            {
                // The provider resolves both world and H actors against its current save.
                try
                {
                    var findRecord = find.CreateDelegate<Func<Human, object>>();
                    return human => findRecord(human) is { } record ? (float)(double)residual.GetValue(record) : 0f;
                }
                catch (ArgumentException ex) { Plugin.Error("Bind AL Pregnancy residual reader", ex); }
            }
        }
        Plugin.Logger.LogWarning("AL Pregnancy residual lookup is unavailable. Vaginal flow uses the in-game event for the current time period.");
        return null;
    }
}
