using AL.H;
using Character;

namespace AL_FluidContinuity;

internal static class SceneActors
{
    internal static HActor Find(HScene scene, Human human)
    {
        // Native GetActor dereferences every array slot, including empty slots in smaller casts.
        var actors = scene.Actors;
        if (actors == null) return null;
        for (int i = 0; i < actors.Length; i++)
        {
            var actor = actors[i];
            if (actor?.Human?.Pointer == human.Pointer) return actor;
        }
        return null;
    }
}
