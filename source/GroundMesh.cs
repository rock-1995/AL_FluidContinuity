using Obi;
using UnityEngine;

namespace AL_FluidContinuity;

// Burst normally builds the fluid mesh and submits it in the same Render call.
// For an unchanged floor use that same batch mesh, bounds, materials and shader
// inputs. Obi's camera volume/surface passes still have their original batches.
internal sealed class GroundMesh
{
    private readonly record struct Geometry(float Voxel, float Iso, uint Descent, float DescentIso,
        float DescentSpeed, uint Smoothing, float SmoothingIntensity, float Bevel)
    {
        internal static Geometry Of(ObiFluidRenderingPass p) => new(p.voxelSize, p.isosurface, p.descentIterations,
            p.descentIsosurface, p.descentSpeed, p.smoothingIterations, p.smoothingIntensity, p.bevel);
    }
    private Geometry settings;
    private readonly List<(AdhesionSolver.Pin pin, Vector3 position)> inputs = new();
    private readonly List<Mesh> batches = new();
    private readonly MaterialPropertyBlock properties = new();

    internal void Remember(ObiSolver solver, ObiFluidRenderingPass pass, List<AdhesionSolver.Pin> pins)
    {
        settings = Geometry.Of(pass);
        inputs.Clear();
        foreach (var pin in pins) inputs.Add((pin, pin.World));
        batches.Clear();
        var fluid = solver.GetRenderSystem(Oni.RenderingSystemType.Fluid).Cast<BurstFluidMesherSystem>();
        for (int i = 0; i < fluid.batchCount; i++)
        {
            var batch = fluid.batchList[i];
            if (batch.particleCount > 0 && batch.mesh != null) batches.Add(batch.mesh);
        }
    }

    internal bool SubmitIfUnchanged(ObiSolver solver, ObiFluidRenderingPass pass, List<AdhesionSolver.Pin> pins)
    {
        if (inputs.Count != pins.Count || batches.Count == 0 || settings != Geometry.Of(pass)) return false;
        for (int i = 0; i < inputs.Count; i++)
        {
            var (previous, p) = inputs[i];
            var current = pins[i];
            var q = current.World;
            if (previous != current || p.x != q.x || p.y != q.y || p.z != q.z) return false;
        }
        foreach (var mesh in batches) if (mesh == null) return false;

        var parameters = pass.renderParameters.ToRenderParams();
        parameters.worldBounds = solver.m_BoundsWS;
        properties.Clear();
        if (pass.diffuseMap != null) properties.SetTexture("_Texture", pass.diffuseMap);
        if (pass.normalMap != null) properties.SetTexture("_NormalMap", pass.normalMap);
        if (pass.reflectionCubemap != null) properties.SetTexture("_ReflectionCubemap", pass.reflectionCubemap);
        if (pass.noiseMap != null) properties.SetTexture("_AdvectionNoise", pass.noiseMap);
        properties.SetFloat("_NormalMapIntensity", pass.normalMapIntensity);
        properties.SetVector("_NormalMapVelRange", pass.normalMapVelocityRange);
        properties.SetFloat("_NoiseMapIntensity", pass.noiseMapIntensity);
        properties.SetFloat("_NoiseMapTiling", pass.noiseMapTiling);
        properties.SetFloat("_Tiling", pass.tiling);
        properties.SetFloat("_TriplanarBlend", pass.triplanarBlend);
        properties.SetFloat("_Timescale", pass.advectTimescale);
        properties.SetVector("_Jump", pass.advectJump);
        properties.SetFloat("_Offset", pass.advectOffset);
        properties.SetFloat("_Smoothness", pass.smoothness);
        properties.SetFloat("_Metallic", pass.metallic);
        properties.SetFloat("_Thickness", pass.thickness);
        properties.SetFloat("_Refraction", pass.indexOfRefraction);
        properties.SetColor("_Turbidity", pass.turbidity);
        properties.SetColor("_DiffuseColor", pass.diffuseColor);
        properties.SetFloat("_SimulationTime", solver.timeSinceSimulationStart);
        parameters.matProps = properties;
        var matrix = solver.transform.localToWorldMatrix;
        var previousMatrix = new Il2CppSystem.Nullable<Matrix4x4>(matrix);
        foreach (var mesh in batches)
        {
            if (pass.underwaterRendering && pass.underwaterMaterial != null)
            {
                parameters.material = pass.underwaterMaterial;
                Graphics.RenderMesh(ref parameters, mesh, 0, matrix, previousMatrix);
            }
            parameters.material = pass.fluidMaterial;
            Graphics.RenderMesh(ref parameters, mesh, 0, matrix, previousMatrix);
        }
        return true;
    }
}
