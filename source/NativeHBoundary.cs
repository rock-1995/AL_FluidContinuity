using System.Reflection;
using System.Runtime.InteropServices;
using AL.H;
using BepInEx.Unity.IL2CPP.Hook;
using Cysharp.Threading.Tasks;
using Il2CppInterop.Runtime;

namespace AL_FluidContinuity;

// Windows x64: UniTask (16 bytes) returns through a hidden first argument;
// Parameter (48 bytes) is passed by address; CancellationToken (8 bytes) is
// passed BY VALUE as its source pointer. The installed Harmony bridge boxes
// that last value as though it were an address, replacing source with source->klass.
// Keep this ABI adaptation local to the two H boundaries; don't change the loader.
internal static class NativeHBoundary
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr BeginCall(IntPtr result, IntPtr scene, IntPtr parameter, IntPtr tokenSource, IntPtr method);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate IntPtr EndCall(IntPtr result, IntPtr scene, IntPtr tokenSource, IntPtr method);

    private static INativeDetour _beginHook, _endHook;
    private static BeginCall _beginOriginal;
    private static EndCall _endOriginal;
    private static readonly BeginCall BeginEntry = Begin;
    private static readonly EndCall EndEntry = End;
    private const int TaskBytes = 16;

    internal static void Install()
    {
        uint align = 0;
        if (IntPtr.Size != 8 ||
            IL2CPP.il2cpp_class_value_size(Il2CppClassPointerStore<UniTask>.NativeClassPtr, ref align) != TaskBytes ||
            IL2CPP.il2cpp_class_value_size(Il2CppClassPointerStore<Il2CppSystem.Threading.CancellationToken>.NativeClassPtr, ref align) != 8 ||
            IL2CPP.il2cpp_class_value_size(Il2CppClassPointerStore<Parameter>.NativeClassPtr, ref align) != 48)
            throw new NotSupportedException("H boundary ABI does not match this Windows x64 game build.");
        try
        {
            _beginHook = INativeDetour.CreateAndApply(Address(nameof(HScene.InitializeParameter)), BeginEntry, out _beginOriginal);
            _endHook = INativeDetour.CreateAndApply(Address(nameof(HScene.OnEnd)), EndEntry, out _endOriginal);
        }
        catch
        {
            _endHook?.Dispose(); _endHook = null;
            _beginHook?.Dispose(); _beginHook = null;
            throw;
        }
    }

    private static IntPtr Address(string name)
    {
        var field = typeof(HScene).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Single(f => f.Name.StartsWith("NativeMethodInfoPtr_" + name + "_", StringComparison.Ordinal));
        return Marshal.ReadIntPtr((IntPtr)field.GetValue(null));
    }

    private static IntPtr Begin(IntPtr result, IntPtr scene, IntPtr parameter, IntPtr tokenSource, IntPtr method)
    {
        int ticket = 0;
        try
        {
            // Oil can hand off to H in the same frame as its disposal.
            MassageScope.Poll();
            if (Plugin.Active)
            {
                var boxed = new Parameter(IL2CPP.il2cpp_value_box(Il2CppClassPointerStore<Parameter>.NativeClassPtr, parameter));
                Runtime.BeginH(boxed, out ticket);
            }
        }
        catch (Exception ex) { Plugin.Error("H begin", ex); }
        // Forward all native arguments unchanged, including a null (uncancelable) token.
        var returned = _beginOriginal(result, scene, parameter, tokenSource, method);
        if (ticket != 0)
            try { ContinueSuccess(returned, () => Runtime.BeginCompleted(ticket)); }
            catch (Exception ex) { Plugin.Error("H begin continuation", ex); }
        return returned;
    }

    private static IntPtr End(IntPtr result, IntPtr scene, IntPtr tokenSource, IntPtr method)
    {
        int ticket = 0;
        try { Runtime.EndH(out ticket); }
        catch (Exception ex) { Plugin.Error("H end", ex); }
        var returned = _endOriginal(result, scene, tokenSource, method);
        if (ticket != 0)
            try { ContinueSuccess(returned, () => Runtime.EndCompleted(ticket)); }
            catch (Exception ex) { Plugin.Error("H end continuation", ex); }
        return returned;
    }

    // The game awaits this replacement. ContinueWith is the sole consumer of the
    // original task and propagates faults/cancellation; no second await/GetResult.
    internal static unsafe void ContinueSuccess(IntPtr taskBuffer, Action completed)
    {
        var task = new UniTask(IL2CPP.il2cpp_value_box(Il2CppClassPointerStore<UniTask>.NativeClassPtr, taskBuffer));
        Il2CppSystem.Action callback = completed;
        var replacement = UniTaskExtensions.ContinueWith(task, callback);
        Buffer.MemoryCopy(IL2CPP.il2cpp_object_unbox(replacement.Pointer).ToPointer(), taskBuffer.ToPointer(), TaskBytes, TaskBytes);
        GC.KeepAlive(replacement);
    }
}
