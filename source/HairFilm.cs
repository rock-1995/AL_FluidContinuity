using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace AL_FluidContinuity;

internal sealed class HairFilm : IDisposable
{
    private static Shader shader;
    private readonly Material prepare, depth, color, skip;
    private readonly SkinnedMeshRenderer skin;
    private readonly List<Renderer> draws = new();
    private RenderTexture liquid;
    internal readonly RenderTexture Display;
    private readonly int shapes;
    private int lastFrame = -1;
    private float lastOpacity = -1;

    internal HairFilm(Renderer source, GameObject holder, bool[] paintSlots, RenderTexture liquid)
    {
        this.liquid = liquid;
        try
        {
            var film = LoadShader();
            prepare = new Material(film) { name = "Prepare hair liquid", hideFlags = HideFlags.DontUnloadUnusedAsset };
            prepare.SetTexture("_BaseMap", liquid);
            // Thin edges still need a smooth height gradient at low user opacity.
            Display = new RenderTexture(liquid.width, liquid.height, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                name = "Hair liquid visibility", hideFlags = HideFlags.DontUnloadUnusedAsset, useMipMap = true, autoGenerateMips = true,
                filterMode = FilterMode.Trilinear, wrapMode = liquid.wrapMode
            };
            Display.Create();
            if (!paintSlots.Any(p => p)) return;

            depth = Pass(film, 3001, false);
            color = Pass(film, 3002, true);
            skin = source.TryCast<SkinnedMeshRenderer>();
            var mesh = skin != null ? skin.sharedMesh : source.GetComponent<MeshFilter>().sharedMesh;
            shapes = skin != null ? mesh.blendShapeCount : 0;
            if (paintSlots.Length == 1)
            {
                // Unity draws the last submesh for every extra material. Stock
                // hair has one submesh, so both draws share one skinned pose.
                AddRenderer(holder, source, mesh, new[] { depth, color });
            }
            else
            {
                if (paintSlots.Any(p => !p))
                {
                    skip = new Material(film) { name = "Skip native liquid slot", hideFlags = HideFlags.DontUnloadUnusedAsset };
                    skip.SetTexture("_BaseMap", SurfaceCanvas.Blank());
                    skip.SetShaderPassEnabled("UniversalForward", false);
                }
                AddRenderer(holder, source, mesh, paintSlots.Select(p => p ? depth : skip).ToArray());
                AddRenderer(holder, source, mesh, paintSlots.Select(p => p ? color : skip).ToArray());
            }
        }
        catch { Dispose(); throw; }
    }

    private static Shader LoadShader()
    {
        if (shader != null) return shader;
        return shader = FluidShader.Load("hairfilm");
    }

    private Material Pass(Shader film, int queue, bool visible)
    {
        var material = new Material(film) { name = visible ? "Hair liquid color" : "Hair liquid depth", renderQueue = queue,
            hideFlags = HideFlags.DontUnloadUnusedAsset };
        material.SetTexture("_BaseMap", Display);
        material.SetInt("_ColorMask", visible ? 15 : 0);
        // Prime the nearest wet face before blending. The second draw advances
        // the depth one more unit and uses strict Less, so a coincident second
        // strand cannot blend again at the same depth.
        material.SetInt("_DepthTest", (int)(visible ? CompareFunction.Less : CompareFunction.LessEqual));
        material.SetFloat("_DepthBias", visible ? -2 : -1);
        return material;
    }

    private void AddRenderer(GameObject holder, Renderer source, Mesh mesh, Material[] materials)
    {
        var go = new GameObject("FluidContinuity hair film") { layer = source.gameObject.layer };
        go.transform.SetParent(holder.transform, false);
        Renderer draw;
        if (skin != null)
        {
            var r = go.AddComponent<SkinnedMeshRenderer>();
            r.sharedMesh = mesh;
            r.bones = skin.bones;
            r.rootBone = skin.rootBone;
            r.quality = skin.quality;
            r.localBounds = skin.localBounds;
            r.updateWhenOffscreen = skin.updateWhenOffscreen;
            draw = r;
        }
        else
        {
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            draw = go.AddComponent<MeshRenderer>();
        }
        draw.sharedMaterials = materials;
        draw.shadowCastingMode = ShadowCastingMode.Off;
        draw.receiveShadows = false;
        draw.sortingLayerID = source.sortingLayerID;
        draw.lightProbeUsage = LightProbeUsage.Off;
        draw.reflectionProbeUsage = ReflectionProbeUsage.Off;
        draws.Add(draw);
    }

    internal void SetQueues(int depthQueue, int colorQueue)
    {
        if (depth == null) return;
        depth.renderQueue = depthQueue;
        color.renderQueue = colorQueue;
    }

    internal void Refresh()
    {
        float opacity = Plugin.HairOpacity.Value;
        if (lastOpacity != opacity)
        {
            prepare.SetColor("_BaseColor", new Color(1, 1, 1, opacity));
            if (depth != null)
            {
                var tint = new Color(.92f, .94f, .97f, opacity);
                depth.SetColor("_BaseColor", tint);
                color.SetColor("_BaseColor", tint);
            }
            foreach (var draw in draws) draw.enabled = opacity > 0;
        }
        else if (opacity == 0 || lastFrame == Time.frameCount) return;
        lastOpacity = opacity;
        lastFrame = Time.frameCount;
        var previous = RenderTexture.active;
        try { Graphics.Blit(liquid, Display, prepare, 1); }
        finally { RenderTexture.active = previous; }
        if (shapes == 0 || opacity == 0) return;
        foreach (var draw in draws)
        {
            var target = draw.Cast<SkinnedMeshRenderer>();
            for (int i = 0; i < shapes; i++)
                target.SetBlendShapeWeight(i, skin.GetBlendShapeWeight(i));
        }
    }
    internal void Bind(RenderTexture source)
    {
        liquid = source;
        prepare.SetTexture("_BaseMap", source);
        lastFrame = -1;
    }

    public void Dispose()
    {
        foreach (var draw in draws) if (draw != null) { draw.enabled = false; Object.Destroy(draw.gameObject); }
        draws.Clear();
        if (Display != null) { TextureCopy.Unbind(Display); Display.Release(); Object.Destroy(Display); }
        if (prepare != null) Object.Destroy(prepare);
        if (depth != null) Object.Destroy(depth);
        if (color != null) Object.Destroy(color);
        if (skip != null) Object.Destroy(skip);
    }
}
