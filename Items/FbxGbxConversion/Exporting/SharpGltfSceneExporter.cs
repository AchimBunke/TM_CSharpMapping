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

        if (mesh.VertexColorChannels.Length > 0)
            primitive.WithVertexAccessor("COLOR_0", mesh.VertexColorChannels[0]);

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
