using GBX.NET;
using System.Numerics;
using TM_GenericMapping.Common;
using TM_GenericMapping.Items.FbxGbxConversion.Importing;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;
using static GBX.NET.Engines.Plug.CPlugSurface;

namespace TM_GenericMapping.Items.FbxGbxConversion;

/// <summary>
/// Reverse of <see cref="FbxMeshConverter"/> for static geometry: walks the model tree and writes one scene node +
/// MeshConfig per mesh occurrence, and collision shapes as invisible meshes. The node keeps the world transform of
/// its entity, so a mesh used several times stays one shared mesh (the forward converter turns that back into reuse).
/// Scene space is the converter's target space (Y up, meters), the same space ImportedScene has after import.
/// </summary>
internal static class GbxMeshConverter
{
    public static void Convert(GbxFbxContext ctx)
    {
        SetLodDistances(ctx);
        var meshCache = new Dictionary<(int MeshKey, int MaterialKey), int>();
        var occurrences = new Dictionary<(int MeshKey, int MaterialKey, Matrix4x4 World, MeshFlags Flags), MeshConfig>();
        var shapeCache = new Dictionary<int, List<int>>();
        Walk(ctx, ctx.Item.Model, Matrix4x4.Identity, meshCache, occurrences, shapeCache);
    }

    static void Walk(GbxFbxContext ctx, NormalizedModel model, Matrix4x4 world,
        Dictionary<(int, int), int> meshCache, Dictionary<(int, int, Matrix4x4, MeshFlags), MeshConfig> occurrences,
        Dictionary<int, List<int>> shapeCache)
    {
        switch (model.Type)
        {
            case ModelType.Container:
                foreach (var child in model.Children)
                {
                    // no "< 0 = unset" check: ItemParser keys are string hashes and can be negative
                    if (!ctx.Item.ModelPool.TryGetValue(child.ModelKey, out var childModel))
                        continue;
                    // same matrix as FbxMeshConverter.AnchorToMatrix: rotation, then translation (row vectors)
                    var local = Matrix4x4.CreateFromQuaternion(child.Rotation);
                    local.Translation = child.Position;
                    Walk(ctx, childModel, local * world, meshCache, occurrences, shapeCache);
                }
                break;

            case ModelType.Static:
                foreach (var meshRef in model.Meshes)
                    AddMesh(ctx, meshRef, model, world, meshCache, occurrences);
                foreach (var shapeRef in model.Shapes)
                    AddCollisionShape(ctx, shapeRef, world, shapeCache);
                if (model.Lights.Count > 0)
                    ctx.Warn("lights are not converted yet");
                break;

            case ModelType.Variant_List:
                // only the first variant until variants are supported: better a usable item than none
                ctx.Warn("variants are not converted yet, only the first variant is exported");
                var first = model.Variants.FirstOrDefault();
                if (first is not null && ctx.Item.ModelPool.TryGetValue(first.ModelKey, out var variantModel))
                    Walk(ctx, variantModel, world, meshCache, occurrences, shapeCache);
                break;

            default:
                ctx.Warn($"{model.Type} models are not converted yet, skipped");
                break;
        }
    }

    /// <summary>
    /// The item-wide distance table: every distance used by any static model. NodeGrouper splits an item's LODs over
    /// several static models (max 3 distances each, later ones start with a padding boundary), so each model has its
    /// own table and its LODMask bits are local to it; <see cref="ToLods"/> maps them back onto this table.
    /// </summary>
    static void SetLodDistances(GbxFbxContext ctx)
    {
        var distances = ctx.Item.ModelPool.Values
            .Where(m => m.Type == ModelType.Static)
            .SelectMany(m => m.LODDistances)
            .Distinct()
            .Order()
            .ToList();
        if (distances.Count > 0)
            ctx.Config.LodParameters = new LodParameters { MaxLodDistances = distances };
    }

    static void AddMesh(GbxFbxContext ctx, MeshRef meshRef, NormalizedModel model, Matrix4x4 world,
        Dictionary<(int, int), int> meshCache, Dictionary<(int, int, Matrix4x4, MeshFlags), MeshConfig> occurrences)
    {
        if (!ctx.SceneMaterialByMaterialKey.TryGetValue(meshRef.MaterialKey, out int sceneMaterial))
            return; // material not converted (already warned)

        var flags = ToMeshFlags(meshRef.Properties);
        var lods = ToLods(ctx, meshRef, model);

        // NodeGrouper puts a node whose LODs span more than one group into each of those groups: the same mesh at the
        // same place in several static models. Merge them back into one node, otherwise every round trip adds copies.
        var occurrenceKey = (meshRef.MeshKey, meshRef.MaterialKey, world, flags);
        if (occurrences.TryGetValue(occurrenceKey, out var existing))
        {
            // no list = visible in every LOD, which already covers the other occurrence
            existing.Lods = existing.Lods.Count == 0 || lods.Count == 0 ? [] : existing.Lods.Union(lods).Order().ToList();
            return;
        }

        var mesh = ctx.Item.MeshPool[meshRef.MeshKey];
        string name = ctx.UniqueName(string.IsNullOrWhiteSpace(mesh.Name) ? ctx.Scene.Materials[sceneMaterial].Name : mesh.Name);

        if (!meshCache.TryGetValue((meshRef.MeshKey, meshRef.MaterialKey), out int sceneMesh))
        {
            ctx.Scene.Meshes.Add(ToImportedMesh(mesh, name, sceneMaterial, UvSet0IsLightmap(ctx, mesh, sceneMaterial)));
            sceneMesh = ctx.Scene.Meshes.Count - 1;
            meshCache[(meshRef.MeshKey, meshRef.MaterialKey)] = sceneMesh;
        }

        AddNode(ctx, name, world, [sceneMesh]);
        var meshConfig = new MeshConfig { Name = name, MeshFlags = flags, Lods = lods };
        ctx.Config.Meshes.Add(meshConfig);
        occurrences[occurrenceKey] = meshConfig;
    }

    /// <summary>Reverse of FbxMeshConverter.ComputeMeshProperties. A disabled mesh is kept in the scene but skipped on export.</summary>
    static MeshFlags ToMeshFlags(MeshProperties properties)
    {
        var flags = MeshFlags.None;
        if (!properties.HasFlag(MeshProperties.Visible))
            flags |= MeshFlags.Invisible;
        if (!properties.HasFlag(MeshProperties.Collidable))
            flags |= MeshFlags.NonCollidable;
        if (!properties.HasFlag(MeshProperties.Enabled))
            flags |= MeshFlags.Skip;
        return flags;
    }

    /// <summary>
    /// LODMask bit i = visible in the model's LOD i, which covers [distance[i-1], distance[i]) (0 before the first,
    /// infinity after the last). Returns the item-wide LOD indices whose range lies inside a visible model LOD.
    /// A mesh without LOD property gets no list (visible at every distance).
    /// </summary>
    static List<int> ToLods(GbxFbxContext ctx, MeshRef meshRef, NormalizedModel model)
    {
        var local = model.LODDistances;
        var global = ctx.Config.LodParameters?.MaxLodDistances;
        if (!meshRef.Properties.HasFlag(MeshProperties.LOD) || local.Length == 0 || global is null)
            return [];

        var lods = new List<int>();
        for (int j = 0; j <= global.Count; j++)
        {
            float globalStart = j == 0 ? 0 : global[j - 1];
            float globalEnd = j < global.Count ? global[j] : float.PositiveInfinity;
            for (int i = 0; i <= local.Length; i++)
            {
                float localStart = i == 0 ? 0 : local[i - 1];
                float localEnd = i < local.Length ? local[i] : float.PositiveInfinity;
                if ((meshRef.LODMask & (1 << i)) != 0 && globalStart >= localStart && globalEnd <= localEnd)
                {
                    lods.Add(j);
                    break;
                }
            }
        }
        return lods;
    }

    /// <summary>
    /// CPlugSurface triangles carry physics/gameplay ids instead of a material: one invisible mesh per id pair, all
    /// under one node, each with a collision material for its ids.
    /// </summary>
    static void AddCollisionShape(GbxFbxContext ctx, ShapeRef shapeRef, Matrix4x4 world, Dictionary<int, List<int>> shapeCache)
    {
        if (shapeRef.Role != ShapeRole.Static)
        {
            ctx.Warn($"{shapeRef.Role} shapes are not converted yet, skipped");
            return;
        }

        string name = ctx.UniqueName("Collision");
        if (!shapeCache.TryGetValue(shapeRef.ShapeKey, out var sceneMeshes))
        {
            var shape = ctx.Item.ShapePool[shapeRef.ShapeKey];
            sceneMeshes = [];
            int triangleCount = shape.Indices.Length / 3;
            var byIds = Enumerable.Range(0, triangleCount).GroupBy(t => (shape.SurfaceMaterialIds[t], shape.SurfaceGameplayIds[t]));
            foreach (var group in byIds)
            {
                int material = GbxMaterialConverter.GetOrAddCollisionMaterial(ctx, group.Key.Item1, group.Key.Item2);
                ctx.Scene.Meshes.Add(ToImportedMesh(shape, group, $"{name}_{ctx.Scene.Materials[material].Name}", material));
                sceneMeshes.Add(ctx.Scene.Meshes.Count - 1);
            }
            shapeCache[shapeRef.ShapeKey] = sceneMeshes;
        }

        AddNode(ctx, name, world, sceneMeshes);
        ctx.Config.Meshes.Add(new MeshConfig { Name = name, MeshFlags = MeshFlags.Invisible });
    }

    static void AddNode(GbxFbxContext ctx, string name, Matrix4x4 world, List<int> meshIndices)
    {
        ctx.Scene.RootNode.Children.Add(new ImportedNode
        {
            Name = name,
            LocalTransform = world, // direct child of the identity root
            GlobalTransform = world,
            MeshIndices = meshIndices,
            Parent = ctx.Scene.RootNode,
        });
    }

    /// <summary>
    /// Materials like CustomBricks only have a lightmap UV layer (DUvLayer(Lightmap, 0)), so the Gbx has one UV set and
    /// it is the lightmap. ItemParser can't know that and reads it as TexCoords0; the library entry tells.
    /// </summary>
    static bool UvSet0IsLightmap(GbxFbxContext ctx, NormalizedMesh mesh, int sceneMaterial)
    {
        if (mesh.TexCoords0 is null || mesh.LightmapCoords is not null)
            return false;
        string materialName = ctx.Scene.Materials[sceneMaterial].Name;
        var config = ctx.Config.Materials.First(m => m.Name == materialName);
        if (config.Type != MaterialConfigType.Link)
            return false;
        var libraryMaterial = ctx.MaterialLibrary.Materials.GetValueOrDefault(config.Link);
        return libraryMaterial is { HasTexUvLayer: false, HasLightmapUvlayer: true };
    }

    /// <summary>
    /// UV channel 0 = texture, 1 = lightmap (what FbxMeshConverter.ConvertMesh reads). A mesh with only lightmap UVs
    /// gets an empty channel 0 so the lightmap stays in channel 1.
    /// </summary>
    static ImportedMesh ToImportedMesh(NormalizedMesh mesh, string name, int materialIndex, bool uvSet0IsLightmap)
    {
        var texCoords = uvSet0IsLightmap ? null : mesh.TexCoords0;
        var lightmapCoords = uvSet0IsLightmap ? mesh.TexCoords0 : mesh.LightmapCoords;

        var positions = mesh.Positions.Select(p => p.ToVector3()).ToArray();
        var normals = mesh.Normals.Length == mesh.Positions.Length
            ? mesh.Normals.Select(n => n.ToVector3()).ToArray()
            : GbxItemUtils.ComputeFlatNormals(mesh.Positions, mesh.Indices).Select(n => n.ToVector3()).ToArray();

        var uvChannels = new List<Vector2[]>();
        if (texCoords is not null || lightmapCoords is not null)
            uvChannels.Add(texCoords?.Select(t => new Vector2(t.X, t.Y)).ToArray() ?? new Vector2[positions.Length]);
        if (lightmapCoords is not null)
            uvChannels.Add(lightmapCoords.Select(t => new Vector2(t.X, t.Y)).ToArray());

        return new ImportedMesh
        {
            Name = name,
            MaterialIndex = materialIndex,
            Positions = positions,
            Normals = normals,
            Tangents = mesh.TangentUs?.Select(t => t.ToVector3()).ToArray(),
            BiTangents = mesh.TangentVs?.Select(t => t.ToVector3()).ToArray(),
            TextureCoordinateChannels = uvChannels.ToArray(),
            VertexColorChannels = mesh.Colors is null ? [] : [mesh.Colors.Select(ArgbToVector4).ToArray()],
            Indices = (int[])mesh.Indices.Clone(),
        };
    }

    /// <summary>The triangles of <paramref name="triangles"/> as their own mesh (vertices re-indexed).</summary>
    static ImportedMesh ToImportedMesh(NormalizedShape shape, IEnumerable<int> triangles, string name, int materialIndex)
    {
        var remap = new Dictionary<int, int>();
        var positions = new List<Vec3>();
        var indices = new List<int>();
        foreach (int t in triangles)
        {
            for (int corner = 0; corner < 3; corner++)
            {
                int source = shape.Indices[t * 3 + corner];
                if (!remap.TryGetValue(source, out int target))
                {
                    target = positions.Count;
                    remap[source] = target;
                    positions.Add(shape.Positions[source]);
                }
                indices.Add(target);
            }
        }
        var positionArray = positions.ToArray();
        var indexArray = indices.ToArray();
        return new ImportedMesh
        {
            Name = name,
            MaterialIndex = materialIndex,
            Positions = positionArray.Select(p => p.ToVector3()).ToArray(),
            Normals = GbxItemUtils.ComputeFlatNormals(positionArray, indexArray).Select(n => n.ToVector3()).ToArray(),
            Indices = indexArray,
        };
    }

    /// <summary>Reverse of the GBX.NET.Color(r, g, b, a).ToArgb() packing in FbxMeshConverter.ConvertMesh.</summary>
    static Vector4 ArgbToVector4(int argb)
    {
        uint c = (uint)argb;
        return new Vector4(((c >> 16) & 0xFF) / 255f, ((c >> 8) & 0xFF) / 255f, (c & 0xFF) / 255f, (c >> 24) / 255f);
    }
}
