using UnityEngine;

namespace AL_FluidContinuity;

internal static class FluidShader
{
    internal static Shader Load(string name)
    {
        using var stream = typeof(FluidShader).Assembly.GetManifestResourceStream("AL_FluidContinuity." + name);
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        var bundle = AssetBundle.LoadFromMemory(bytes.ToArray());
        if (bundle == null) throw new InvalidOperationException("Cannot load shader bundle " + name);
        try
        {
            var shader = bundle.LoadAsset<Shader>("assets/" + name + ".shader");
            if (shader == null || !shader.isSupported) throw new InvalidOperationException("Unsupported shader " + name);
            shader.hideFlags = HideFlags.DontUnloadUnusedAsset;
            return shader;
        }
        finally { bundle.Unload(false); }
    }
}
