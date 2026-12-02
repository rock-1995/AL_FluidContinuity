using UnityEngine;

namespace AL_FluidContinuity;

internal static class TextureCopy
{
    internal static void Unbind(RenderTexture texture)
    {
        if (RenderTexture.active == texture) RenderTexture.active = null;
    }
    internal static void Copy(RenderTexture source, RenderTexture destination)
    {
        // Blit changes the global active render target. Never leave a disposable backup bound.
        var previous = RenderTexture.active;
        try { Graphics.Blit(source, destination); }
        finally { RenderTexture.active = previous; }
    }
}
