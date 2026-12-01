using SharpGLTF.Schema2;
using System.Numerics;
using TM_GenericMapping.Items.FbxGbxConversion.Importing;

namespace TM_GenericMapping.Items.FbxGbxConversion.Exporting;

/// <summary>Writes an <see cref="ImportedScene"/> to a file format. Counterpart of <see cref="ISceneImporter"/>.</summary>
public interface ISceneExporter
{
    void Export(ImportedScene scene, Stream output);
}

/// <summary>
/// ImportedScene -> binary glTF (.glb) via SharpGLTF. Geometry and names only: materials are flat-colored
/// placeholders named like their MaterialConfig, everything else lives in the ItemConfig.
///
/// No axis conversion: the converter's target space and glTF space are the same. Blender's glTF importer maps glTF
/// (x, y, z) to Blender (x, -z, y), and the FBX path maps Blender (x, y, z) to target (x, z, -y)
/// (SilkAssimpSceneImporter.BlenderToTarget), so glTF -> Blender -> FBX -> target is the identity.
/// </summary>
public class SharpGltfSceneExporter : ISceneExporter
{
    static readonly Vector4 DefaultBaseColor = new(0.8f, 0.8f, 0.8f, 1f);
    static readonly Quaternion BlenderLightCorrection = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);

    public void Export(ImportedScene scene, Stream output)
    {
        var model = ModelRoot.CreateModel();
        var gltfScene = model.UseScene("Scene");

        var materials = scene.Materials
            .Select(m => model.CreateMaterial(m.Name).WithDefault(m.BaseColor ?? DefaultBaseColor))
            .ToList();
        var meshes = scene.Meshes.Select(m => CreateMesh(model, m, materials)).ToList();

        // glTF meshes are attached to nodes 1:1, a node with several scene meshes gets one glTF mesh per scene mesh
        // under a child node. The forward converter matches by node name, so only the top node keeps the name.
        foreach (var node in scene.RootNode.Children)
            AddNode(gltfScene.CreateNode(node.Name), node, meshes);
        foreach (var light in scene.Lights)
            AddLight(model, gltfScene.CreateNode(light.NodeName), light);

        model.WriteGLB(output);
    }

    static void AddNode(Node gltfNode, ImportedNode node, List<Mesh> meshes)
    {
        gltfNode.LocalMatrix = node.LocalTransform;
        if (node.MeshIndices.Count == 1)
            gltfNode.Mesh = meshes[node.MeshIndices[0]];
        else if (node.MeshIndices.Count > 1)
            gltfNode.Mesh = MergePrimitives(gltfNode.LogicalParent, node.MeshIndices.Select(i => meshes[i]), node.Name);

        foreach (var child in node.Children)
            AddNode(gltfNode.CreateNode(child.Name), child, meshes);
    }

    /// <summary>
    /// A light as glTF punctual light (KHR_lights_punctual), so Blender creates a real lamp. Color, range and cone are
    /// only a preview; the LightConfig holds the values. glTF has no area lights: those are point lights here.
    /// </summary>
    static void AddLight(ModelRoot model, Node node, ImportedLight light)
    {
        // Blender's glTF importer and its FBX exporter each correct the orientation of lights; together that is a half
        // turn around X (found by round trips through Blender). Turned the other way here, so the light comes back.
        Matrix4x4.Decompose(light.GlobalTransform, out _, out var rotation, out var position);
        var transform = Matrix4x4.CreateFromQuaternion(BlenderLightCorrection * rotation);
        transform.Translation = position;
        // the importer derives a light's transform from its node by transposing the rotation
        // (SilkAssimpSceneImporter.LightGlobalFromNode); doing it again gives the node back
        node.LocalMatrix = SilkAssimpSceneImporter.LightGlobalFromNode(transform);

        var gltfLight = model.CreatePunctualLight(light.NodeName, light.Type == ImportedLightType.Spot ? PunctualLightType.Spot : PunctualLightType.Point);
        gltfLight.Color = light.Color ?? Vector3.One;
        if (light.Range is > 0)
            gltfLight.Range = light.Range.Value;
        if (light.Type == ImportedLightType.Spot)
        {
            // the config's spot angles are full cone angles in degrees (Blendermania writes Blender's spot_size), glTF
            // wants half angles in radians, outer in (0, pi/2] and inner below outer
            float outer = Math.Clamp((light.SpotOuterAngle ?? 90f) * MathF.PI / 360f, 0.001f, MathF.PI / 2);
            float inner = Math.Clamp((light.SpotInnerAngle ?? 0f) * MathF.PI / 360f, 0f, outer * 0.999f);
            gltfLight.SetSpotCone(inner, outer);
        }
        node.PunctualLight = gltfLight;
    }

    /// <summary>A glTF mesh can hold several primitives (one per material): Blender imports that as one object with several material slots.</summary>
    static Mesh MergePrimitives(ModelRoot model, IEnumerable<Mesh> sources, string name)
    {
        var merged = model.CreateMesh(name);
        foreach (var source in sources)
        {
            foreach (var primitive in source.Primitives)
            {
                var copy = merged.CreatePrimitive();
                foreach (var (attribute, accessor) in primitive.VertexAccessors)
                    copy.SetVertexAccessor(attribute, accessor);
                copy.SetIndexAccessor(primitive.IndexAccessor);
                copy.Material = primitive.Material;
            }
        }
        return merged;
    }

    static Mesh CreateMesh(ModelRoot model, ImportedMesh mesh, List<Material> materials)
    {
        var gltfMesh = model.CreateMesh(mesh.Name);
        var primitive = gltfMesh.CreatePrimitive()
            .WithVertexAccessor("POSITION", mesh.Positions)
            .WithIndicesAccessor(PrimitiveType.TRIANGLES, mesh.Indices);

        // glTF requires unit normals (SharpGLTF refuses to write others); game items can have unnormalized or zero
        // normals, e.g. on degenerate triangles
        if (mesh.Normals.Length == mesh.Positions.Length)
            primitive.WithVertexAccessor("NORMAL", mesh.Normals.Select(ToUnitNormal).ToArray());

        // glTF UVs have their origin top left, the converter's (Blender/FBX) UVs bottom left. Blender's glTF
        // importer flips V back, so the UVs arrive in Blender unchanged.
        for (int channel = 0; channel < mesh.TextureCoordinateChannels.Length; channel++)
        {
            var uvs = mesh.TextureCoordinateChannels[channel].Select(uv => new Vector2(uv.X, 1f - uv.Y)).ToArray();
            primitive.WithVertexAccessor($"TEXCOORD_{channel}", uvs);
        }

        for (int channel = 0; channel < mesh.VertexColorChannels.Length; channel++)
            primitive.WithVertexAccessor($"COLOR_{channel}", mesh.VertexColorChannels[channel]);

        // Tangents are left out: Blender computes its own and the FBX export recomputes them.
        primitive.WithMaterial(materials[mesh.MaterialIndex]);
        return gltfMesh;
    }

    static Vector3 ToUnitNormal(Vector3 normal)
    {
        float length = normal.Length();
        return length > 1e-6f && float.IsFinite(length) ? normal / length : Vector3.UnitY;
    }
}
