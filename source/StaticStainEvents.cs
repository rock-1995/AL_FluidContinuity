using System.Reflection;
using System.Runtime.InteropServices;
using AL.H;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;

namespace AL_FluidContinuity;

internal static class StaticStainEvents
{
    // Nullable<int> is passed as one eight-byte register on Windows x64.
    // Keep the native ABI when forwarding the camera-pour contact path.
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void PasteCall(IntPtr owner, IntPtr collider, ulong stage, IntPtr method);
    private static readonly PasteCall Entry = Paste;
    private static PasteCall original;
    private static INativeDetour hook;

    internal static void Install(Harmony harmony)
    {
        // Normal H enters Proc, which scans the contact list. Camera pour calls
        // Paste directly. Both paths serve static decals only; dynamic texture
        // painting, wetness and transparency run in separate native code.
        harmony.Patch(AccessTools.Method(typeof(SiruPasteCtrl), nameof(SiruPasteCtrl.Proc)),
            prefix: new HarmonyMethod(typeof(StaticStainEvents), nameof(ProcessContacts)));
        var field = typeof(SiruPasteCtrl).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Single(f => f.Name.StartsWith("NativeMethodInfoPtr_Paste_", StringComparison.Ordinal));
        hook = INativeDetour.CreateAndApply(Marshal.ReadIntPtr((IntPtr)field.GetValue(null)), Entry, out original);
    }

    private static bool ProcessContacts() => !StaticStains.Hidden;
    private static void Paste(IntPtr owner, IntPtr collider, ulong stage, IntPtr method)
    {
        if (!StaticStains.Hidden) original(owner, collider, stage, method);
    }
}
