using GBX.NET;
using System.Numerics;
using TM_GenericMapping.Common;
using TM_GenericMapping.Items.FbxGbxConversion.Importing;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;
using static GBX.NET.Engines.GameData.CGameItemModel;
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
        var occurrences = new Dictionary<(int MeshKey, int MaterialKey, Matrix4x4 World, MeshFlags Flags, string? MovingGroup), MeshConfig>();
        var shapeCache = new Dictionary<int, List<int>>();
        Walk(ctx, ctx.Item.Model, null, Matrix4x4.Identity, meshCache, occurrences, shapeCache);
        // Start without waypoint trigger: its spawn is not attached to a waypoint entity
        if (ctx.Item.TriggerlessSpawn is { } triggerlessSpawn)
            AddSocket(ctx, triggerlessSpawn.Position, triggerlessSpawn.Rotation, Matrix4x4.Identity);
        GbxMovingConverter.ResolveParents(ctx);
        GbxVariantConverter.MergeCommon(ctx);
    }

    /// <param name="entity">The entity that placed <paramref name="model"/> (null for the root and variants).</param>
    static void Walk(GbxFbxContext ctx, NormalizedModel model, EntityRef? entity, Matrix4x4 world,
        Dictionary<(int, int), int> meshCache, Dictionary<(int, int, Matrix4x4, MeshFlags, string?), MeshConfig> occurrences,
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
                    Walk(ctx, childModel, child, local * world, meshCache, occurrences, shapeCache);
                    // the spawn is relative to this container, not to the waypoint entity (ItemParser.ParseSpawnModel)
                    if (child.WaypointSpawnPosition is { } spawnPosition)
                        AddSocket(ctx, spawnPosition, child.WaypointSpawnRotation ?? Quaternion.Identity, world);
                }
                break;

            case ModelType.Static:
            case ModelType.Dynamic:
            {
                // a Dynamic model is a moving group: same content as a static one, its meshes flagged as moving
                string? movingGroup = model.Type == ModelType.Dynamic && entity is not null
                    ? GbxMovingConverter.GetOrAddMovingGroup(ctx, entity, world)
                    : null;
                if (model.SourcePartFiles.Count > 0)
                {
                    // a shared part: an instance of it, its content is converted once on its own (GbxPartConverter)
                    GbxPartConverter.AddInstance(ctx, model, world, movingGroup);
                    if (model.SourcePartFiles.Count == 1)   // the shape is the model's own (only the mesh is external)
                    {
                        var ownCollision = new ModelCollision(ctx.Item, model, ModelCollision.CollisionRole(movingGroup is not null));
                        foreach (var shapeRef in model.Shapes)
                            AddCollisionShape(ctx, shapeRef, world, ownCollision, movingGroup);
                    }
                    GbxLightConverter.AddLights(ctx, model, world);
                    break;
                }
                int firstConfig = ctx.Config.Meshes.Count;
                var collision = new ModelCollision(ctx.Item, model, ModelCollision.CollisionRole(movingGroup is not null));
                foreach (var meshRef in model.Meshes)
                    AddMesh(ctx, meshRef, model, world, meshCache, occurrences, collision, movingGroup);
                foreach (var shapeRef in model.Shapes)
                    AddCollisionShape(ctx, shapeRef, world, collision, movingGroup);
                SetGameplayMainDir(ctx, model, world, firstConfig);
                GbxLightConverter.AddLights(ctx, model, world);
                break;
            }

            case ModelType.VegetTreeModel when model.VegetTreeModel is not null:
            {
                string tree = GbxTreeConverter.AddTree(ctx, model.VegetTreeModel);
                int firstConfig = ctx.Config.Meshes.Count;
                var collision = new ModelCollision(ctx.Item, model, ShapeRole.Static);
                foreach (var meshRef in model.Meshes)
                    AddMesh(ctx, meshRef, model, world, meshCache, occurrences, collision, movingGroup: null);
                var treeMaterial = model.Meshes
                    .Select(m => ctx.SceneMaterialByMaterialKey.TryGetValue(m.MaterialKey, out int i) ? ctx.Scene.Materials[i].Name : null)
                    .Select(name => ctx.Config.Materials.FirstOrDefault(c => c.Name == name && c.Type == MaterialConfigType.TextureSet))
                    .FirstOrDefault(c => c is not null);
                foreach (var shapeRef in model.Shapes)
                    AddCollisionShape(ctx, shapeRef, world, collision, movingGroup: null, treeMaterial);
                for (int i = firstConfig; i < ctx.Config.Meshes.Count; i++)
                    ctx.Config.Meshes[i].VegetTree = tree;
                break;
            }

            case ModelType.Trigger_Waypoint:
            case ModelType.Trigger_Special:
            {
                int firstConfig = ctx.Config.Meshes.Count;
                // a Gbx has the trigger as shape; FbxGbxConverter's NormalizedItem (before ItemCompiler) as mesh
                foreach (var meshRef in model.Meshes)
                    AddMesh(ctx, meshRef, model, world, meshCache, occurrences, collision: null, movingGroup: null);
                foreach (var shapeRef in model.Shapes)
                    AddTriggerShape(ctx, shapeRef, model, world, shapeCache);
                for (int i = firstConfig; i < ctx.Config.Meshes.Count; i++)
                    SetTriggerConfig(ctx, model, ctx.Config.Meshes[i]);
                SetGameplayMainDir(ctx, model, world, firstConfig);
                break;
            }

            case ModelType.Variant_List:
                // every variant converted on its own with its elements tagged; GbxVariantConverter.MergeCommon then
                // merges what all variants have in common
                for (int i = 0; i < model.Variants.Count; i++)
                {
                    if (!ctx.Item.ModelPool.TryGetValue(model.Variants[i].ModelKey, out var variantModel))
                        continue;
                    string variant = GbxVariantConverter.AddVariant(ctx, model.Variants[i], i);
                    int firstMesh = ctx.Config.Meshes.Count, firstLight = ctx.Config.Lights.Count, firstAttachment = ctx.Config.VariantAttachments.Count,
                        firstFx = ctx.Config.ParticleFx.Count, firstInstance = ctx.Config.Instances.Count, firstPatch = ctx.Config.PatchAttachments.Count;
                    occurrences.Clear(); // LOD-split copies are merged within a variant only
                    Walk(ctx, variantModel, null, world, meshCache, occurrences, shapeCache);
                    GbxVariantConverter.TagVariant(ctx, variant, firstMesh, firstLight, firstAttachment, firstFx, firstInstance, firstPatch);
                }
                break;

            case ModelType.ParticleFx when model.FxSystem is not null:
                GbxFxConverter.AddFx(ctx, model.FxSystem, world);
                break;

            case ModelType.ItemAttachmentGroup:
                GbxAttachmentConverter.AddLocations(ctx, model.AttachmentGroup, world);
                break;

            case ModelType.PlacementPatch when model.PlacementPatch is not null:
                ctx.Config.PatchAttachments.Add(PlacementPatchUtils.ReadPlacementPatch(model.PlacementPatch, world));
                break;

            case ModelType.ItemAttachmentPoint:
                if (model.AttachmentPoint is { } point)
                    GbxAttachmentConverter.AddLocations(ctx, [point], world);
                break;

            default:
                ctx.Warn($"{model.Type} models are not converted yet, skipped");
                break;
        }
    }

    /// <summary>
    /// The item-wide distance table: every distance used by any static or moving model. NodeGrouper splits an item's LODs over
    /// several static models (max 3 distances each, later ones start with a padding boundary), so each model has its
    /// own table and its LODMask bits are local to it; <see cref="ToLods"/> maps them back onto this table.
    /// </summary>
    static void SetLodDistances(GbxFbxContext ctx)
    {
        var distances = ctx.Item.ModelPool.Values
            .Where(m => m.Type is ModelType.Static or ModelType.Dynamic or ModelType.VegetTreeModel)
            .SelectMany(m => m.LODDistances)
            .Distinct()
            .Order()
            .ToList();
        if (distances.Count > 0)
            ctx.Config.LodParameters = new LodParameters { MaxLodDistances = distances };
    }

    static void AddMesh(GbxFbxContext ctx, MeshRef meshRef, NormalizedModel model, Matrix4x4 world,
        Dictionary<(int, int), int> meshCache, Dictionary<(int, int, Matrix4x4, MeshFlags, string?), MeshConfig> occurrences,
        ModelCollision? collision, string? movingGroup)
    {
        if (!ctx.SceneMaterialByMaterialKey.TryGetValue(meshRef.MaterialKey, out int sceneMaterial))
            return; // material not converted (already warned)

        var flags = ToMeshFlags(meshRef.Properties);
        // a visible mesh whose triangles are all in the model's collision is its own collision (see ModelCollision)
        if (flags == MeshFlags.NonCollidable && collision is not null && TryClaimCollision(ctx, collision, meshRef, sceneMaterial))
            flags = MeshFlags.None;
        if (movingGroup is not null)
            flags |= MeshFlags.Moving;
        var lods = ToLods(ctx, meshRef, model);

        // NodeGrouper puts a node whose LODs span more than one group into each of those groups: the same mesh at the
        // same place in several static models. Merge them back into one node, otherwise every round trip adds copies.
        var occurrenceKey = (meshRef.MeshKey, meshRef.MaterialKey, world, flags, movingGroup);
        if (occurrences.TryGetValue(occurrenceKey, out var existing))
        {
            // no list = visible in every LOD, which already covers the other occurrence
            existing.Lods = existing.Lods.Count == 0 || lods.Count == 0 ? [] : AllLodsAsEmpty(ctx, existing.Lods.Union(lods).Order().ToList());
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
        var meshConfig = new MeshConfig { Name = name, MeshFlags = flags, Lods = lods, MovingGroup = movingGroup };
        ctx.Config.Meshes.Add(meshConfig);
        occurrences[occurrenceKey] = meshConfig;
    }

    /// <summary>
    /// Whether the mesh is its own collision (see ModelCollision), with the ids its material gives the collision:
    /// a material instance its surface ids; a TextureSet (trees) only stores whether it has a physics id. Without one
    /// ItemCompiler writes NotCollidable triangles; with one the claimed triangles tell which, and the material config
    /// gets it (ConvertTextureSetMaterial can only write a placeholder).
    /// </summary>
    static bool TryClaimCollision(GbxFbxContext ctx, ModelCollision collision, MeshRef meshRef, int sceneMaterial)
    {
        var material = ctx.Item.MaterialPool[meshRef.MaterialKey];
        var mesh = ctx.Item.MeshPool[meshRef.MeshKey];
        if (material.ExternalMaterialFile is not null)
        {
            // external game material (Nadeo items): the ids are unknown, the claimed collision triangles tell them
            if (!meshRef.Properties.HasFlag(MeshProperties.Collidable) || !collision.TryClaim(mesh, null, null, out var claimed))
                return false;
            string name = ctx.Scene.Materials[sceneMaterial].Name;
            var linkConfig = ctx.Config.Materials.First(m => m.Name == name);
            var library = ctx.MaterialLibrary.Materials.GetValueOrDefault(linkConfig.Link);
            if (library is null || library.SurfaceId != claimed!.Value.PhysicsId)
                linkConfig.PhysicsId = claimed!.Value.PhysicsId;
            if (library is null || library.GameplayId != claimed.Value.GameplayId)
                linkConfig.GameplayId = claimed.Value.GameplayId;
            return true;
        }
        if (material.MaterialUserInst is { } userInst)
            return userInst.SurfacePhysicId != MaterialId.NotCollidable
                && collision.TryClaim(mesh, userInst.SurfacePhysicId, userInst.SurfaceGameplayId, out _);

        if (material.Type != MaterialType.TextureSet)
            return false;
        string materialName = ctx.Scene.Materials[sceneMaterial].Name;
        var config = ctx.Config.Materials.First(m => m.Name == materialName);
        if (config.PhysicsId is null)
            return collision.TryClaim(mesh, MaterialId.NotCollidable, GameplayId.None, out _);
        if (!collision.TryClaim(mesh, null, null, out var ids))
            return false;
        config.PhysicsId = ids!.Value.PhysicsId;
        config.GameplayId = ids.Value.GameplayId == GameplayId.None ? null : ids.Value.GameplayId;
        return true;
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
        return AllLodsAsEmpty(ctx, lods);
    }

    /// <summary>Visible in every LOD is written as no list, however the Gbx stored it (LOD mask or no LOD property).</summary>
    static List<int> AllLodsAsEmpty(GbxFbxContext ctx, List<int> lods)
    {
        int lodCount = (ctx.Config.LodParameters?.MaxLodDistances.Count ?? 0) + 1;
        return lods.Count == lodCount ? [] : lods;
    }

    /// <summary>
    /// CPlugSurface triangles carry physics/gameplay ids instead of a material: one invisible mesh per id pair, all
    /// under one node, each with a collision material for its ids.
    /// </summary>
    /// <param name="treeMaterial">For a tree: its TextureSet material. Tree members need one (FbxMeshConverter reads
    /// a tree mesh's ids from its TextureSet), so the collision gets copies of it with the collision ids.</param>
    static void AddCollisionShape(GbxFbxContext ctx, ShapeRef shapeRef, Matrix4x4 world, ModelCollision collision, string? movingGroup,
        MaterialConfig? treeMaterial = null)
    {
        if (shapeRef.Role != ModelCollision.CollisionRole(movingGroup is not null))
        {
            // ItemCompiler fills a moving part's static shape from the same collidable meshes as its dynamic shape, and
            // the config can't tell them apart: the dynamic one is converted, the static copy left out
            if (movingGroup is not null && shapeRef.Role == ShapeRole.Static)
            {
                if (ctx.Item.ShapePool[shapeRef.ShapeKey].Indices.Length > collision.TriangleCount * 3)
                    ctx.Warn($"moving group '{movingGroup}': its static collision has more triangles than its dynamic one, only the dynamic one is converted");
                return;
            }
            ctx.Warn($"{shapeRef.Role} shapes are not converted yet, skipped");
            return;
        }

        // only the triangles no visible mesh took. Degenerate ones (corners within 1 mm) are dropped: nothing can hit
        // them, and ItemCompiler adds them again from the visible meshes, so keeping them would grow the collision mesh
        // with every round trip.
        var shape = ctx.Item.ShapePool[shapeRef.ShapeKey];
        int triangleCount = shape.Indices.Length / 3;
        var leftover = Enumerable.Range(0, triangleCount)
            .Where(t => !collision.IsClaimed(shapeRef.ShapeKey, t) && !ModelCollision.IsDegenerate(shape.Positions, shape.Indices, t))
            .ToList();
        if (leftover.Count == 0)
            return;

        // Not shared between occurrences (unlike visible meshes): FbxGbxConverter gives every node of a shared mesh its
        // own group, and a group with only an invisible collision mesh fails to compile (no visible mesh).
        string name = ctx.UniqueName("Collision");
        var sceneMeshes = new List<int>();
        foreach (var group in leftover.GroupBy(t => (shape.SurfaceMaterialIds[t], shape.SurfaceGameplayIds[t])))
        {
            int material = treeMaterial is null
                ? GbxMaterialConverter.GetOrAddCollisionMaterial(ctx, group.Key.Item1, group.Key.Item2)
                : GbxMaterialConverter.GetOrAddTreeCollisionMaterial(ctx, treeMaterial, group.Key.Item1, group.Key.Item2);
            ctx.Scene.Meshes.Add(ToImportedMesh(shape, group, $"{name}_{ctx.Scene.Materials[material].Name}", material));
            sceneMeshes.Add(ctx.Scene.Meshes.Count - 1);
        }

        AddNode(ctx, name, world, sceneMeshes);
        ctx.Config.Meshes.Add(new MeshConfig
        {
            Name = name,
            MeshFlags = movingGroup is null ? MeshFlags.Invisible : MeshFlags.Invisible | MeshFlags.Moving,
            MovingGroup = movingGroup,
        });
    }

    /// <summary>
    /// The model's GameplayMainDir is local to its entity (FbxGbxConverter rotates it by the inverse group anchor),
    /// the config holds it in item space: rotate it back. Set on every mesh of the model, like Blendermania writes it.
    /// </summary>
    static void SetGameplayMainDir(GbxFbxContext ctx, NormalizedModel model, Matrix4x4 world, int firstConfig)
    {
        if (model.GameplayMainDir is not { } localDir)
            return;
        Vector3 dir = Vector3.TransformNormal(localDir, world);
        // Without a direction ItemCompiler uses (0, 0, 1) local to the group anchor, which follows the node's rotation.
        // So only on an unrotated node is the default the same as none; then it is left out, so an item stays the same
        // whether the direction was stored (separate collision shape) or not (meshes as their own collision have none).
        bool unrotated = Vector3.Distance(Vector3.TransformNormal(Vector3.UnitX, world), Vector3.UnitX) < 1e-4f
            && Vector3.Distance(Vector3.TransformNormal(Vector3.UnitY, world), Vector3.UnitY) < 1e-4f;
        if (unrotated && Vector3.Distance(dir, Vector3.UnitZ) < 1e-4f)
            return;
        for (int i = firstConfig; i < ctx.Config.Meshes.Count; i++)
            ctx.Config.Meshes[i].GameplayMainDir = dir;
    }

    /// <summary>
    /// Trigger shapes (waypoint gates, effect triggers) become one mesh each, flagged as trigger. The material only has
    /// to be valid (trigger geometry is not drawn): a collision material for the shape's physics id.
    /// </summary>
    static void AddTriggerShape(GbxFbxContext ctx, ShapeRef shapeRef, NormalizedModel model, Matrix4x4 world, Dictionary<int, List<int>> shapeCache)
    {
        string name = ctx.UniqueName(model.Type == ModelType.Trigger_Waypoint ? "TriggerWaypoint" : $"Trigger_{model.TriggerGameplayId}");
        if (!shapeCache.TryGetValue(shapeRef.ShapeKey, out var sceneMeshes))
        {
            var shape = ctx.Item.ShapePool[shapeRef.ShapeKey];
            var physicsId = shape.SurfaceMaterialIds.Length > 0 ? shape.SurfaceMaterialIds[0] : MaterialId.Concrete;
            int material = GbxMaterialConverter.GetOrAddCollisionMaterial(ctx, physicsId, GameplayId.None);
            ctx.Scene.Meshes.Add(ToImportedMesh(shape, Enumerable.Range(0, shape.Indices.Length / 3), name, material));
            sceneMeshes = [ctx.Scene.Meshes.Count - 1];
            shapeCache[shapeRef.ShapeKey] = sceneMeshes;
        }

        AddNode(ctx, name, world, sceneMeshes);
        ctx.Config.Meshes.Add(new MeshConfig { Name = name });
    }

    /// <summary>Trigger flags replace the mesh flags: trigger geometry is neither drawn nor collidable.</summary>
    static void SetTriggerConfig(GbxFbxContext ctx, NormalizedModel model, MeshConfig meshConfig)
    {
        if (model.Type == ModelType.Trigger_Waypoint)
        {
            meshConfig.MeshFlags = MeshFlags.TriggerWaypoint;
            meshConfig.WaypointType = model.WaypointType;
            if (ctx.Config.Waypoint is not null && model.WaypointNoRespawn is { } noRespawn)
                ctx.Config.Waypoint.NoRespawn = noRespawn;
        }
        else
        {
            meshConfig.MeshFlags = MeshFlags.TriggerEffect;
            meshConfig.TriggerEffect = model.TriggerGameplayId;
        }
    }

    /// <summary>
    /// The waypoint spawn as a socket node. The forward converter only reads the socket node's transform (its mesh is
    /// ignored), so the mesh is just a small arrow pointing where the car faces, to keep it a visible object in Blender.
    /// FbxMeshConverter.ConvertSocket rotates the node by -90 degrees around X (local); undone here. One socket per item.
    /// </summary>
    static void AddSocket(GbxFbxContext ctx, Vector3 spawnPosition, Quaternion spawnRotation, Matrix4x4 containerWorld)
    {
        if (ctx.Config.Meshes.Any(m => m.MeshFlags.HasFlag(MeshFlags.Socket)))
            return;
        // the forward converter ignores sockets of finish items. (A spawn at the origin without rotation can be
        // ItemCompiler's default for a config without socket, but also a real socket there: kept, it compiles the same.)
        if (ctx.Item.WaypointType == EWaypointType.Finish)
            return;

        var nodeRotation = spawnRotation * Quaternion.Inverse(Quaternion.CreateFromXRotationDegrees(-90));   // inverse of ConvertSocket
        var local = Matrix4x4.CreateFromQuaternion(nodeRotation);
        local.Translation = spawnPosition;

        // car forward (+Z) and up (+Y) of the spawn, expressed in the node's own axes
        var toNode = Quaternion.Inverse(nodeRotation);
        var forward = Vector3.Transform(Vector3.Transform(Vector3.UnitZ, spawnRotation), toNode);
        var up = Vector3.Transform(Vector3.Transform(Vector3.UnitY, spawnRotation), toNode);
        var side = Vector3.Normalize(Vector3.Cross(up, forward)) * 0.75f;
        string name = ctx.UniqueName("Socket");
        int material = ctx.Scene.Materials.Count > 0 ? 0 : GbxMaterialConverter.GetOrAddCollisionMaterial(ctx, MaterialId.Concrete, GameplayId.None);
        ctx.Scene.Meshes.Add(new ImportedMesh
        {
            Name = name,
            MaterialIndex = material,
            Positions = [forward * 2f, side, -side],
            Normals = [up, up, up],
            Indices = [0, 1, 2],
        });
        AddNode(ctx, name, local * containerWorld, [ctx.Scene.Meshes.Count - 1]);
        ctx.Config.Meshes.Add(new MeshConfig { Name = name, MeshFlags = MeshFlags.Socket });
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
        // tree materials without physics id are parsed without lightmap (LightmapMode.None): their second UV set
        // (TexCoords1) is the one FbxMeshConverter reads from channel 1
        var lightmapCoords = uvSet0IsLightmap ? mesh.TexCoords0 : mesh.LightmapCoords ?? mesh.TexCoords1;

        var positions = mesh.Positions.Select(p => p.ToVector3()).ToArray();
        var normals = mesh.Normals.Length == mesh.Positions.Length
            ? mesh.Normals.Select(n => n.ToVector3()).ToArray()
            : GbxItemUtils.ComputeFlatNormals(mesh.Positions, mesh.Indices).Select(n => n.ToVector3()).ToArray();

        var uvChannels = new List<Vector2[]>();
        if (texCoords is not null || lightmapCoords is not null)
            uvChannels.Add(texCoords?.Select(t => new Vector2(t.X, t.Y)).ToArray() ?? new Vector2[positions.Length]);
        if (lightmapCoords is not null)
            uvChannels.Add(lightmapCoords.Select(t => new Vector2(t.X, t.Y)).ToArray());
        // tree models: a third channel (bark: TexCoords1 after the lightmap, leaf cards: TexCoords2) in its position
        var extra = mesh.LightmapCoords is not null ? mesh.TexCoords1 : mesh.TexCoords2;
        if (extra is not null && !uvSet0IsLightmap && uvChannels.Count == 2)
            uvChannels.Add(extra.Select(t => new Vector2(t.X, t.Y)).ToArray());

        return new ImportedMesh
        {
            Name = name,
            MaterialIndex = materialIndex,
            Positions = positions,
            Normals = normals,
            Tangents = mesh.TangentUs?.Select(t => t.ToVector3()).ToArray(),
            BiTangents = mesh.TangentVs?.Select(t => t.ToVector3()).ToArray(),
            TextureCoordinateChannels = uvChannels.ToArray(),
            // tree leaves have a 2nd color stream (Color1, per card data the foliage shader needs): COLOR_1
            VertexColorChannels = mesh.Colors2 is not null
                ? [(mesh.Colors ?? Enumerable.Repeat(-1, positions.Length).ToArray()).Select(ArgbToVector4).ToArray(),
                   mesh.Colors2.Select(ArgbToVector4).ToArray()]
                : mesh.Colors is null ? [] : [mesh.Colors.Select(ArgbToVector4).ToArray()],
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

/// <summary>
/// The collision triangles of one model (static shape, or dynamic shape for a moving part), to find visible meshes that are their own collision. ItemCompiler
/// builds a model's CPlugSurface from all its collidable meshes, and ItemParser can't tell afterwards which visible mesh
/// was one of them. A visible mesh counts as collidable when every one of its triangles is in the surface (same corners
/// in the same winding, rounded to 1 mm) with the ids its material gives, and no other mesh took them already. Then the
/// forward converter builds the same collision from the mesh alone. Anything else stays separate, which is always safe.
/// </summary>
internal class ModelCollision
{
    readonly record struct Corner(int X, int Y, int Z);

    readonly NormalizedItem item;
    readonly Dictionary<(Corner, Corner, Corner), List<(int Shape, int Triangle)>> trianglesByCorners = [];
    readonly HashSet<(int Shape, int Triangle)> claimed = [];

    /// <summary>A static part collides through its static shape, a moving part through its dynamic shape.</summary>
    public static ShapeRole CollisionRole(bool moving) => moving ? ShapeRole.Dynamic : ShapeRole.Static;

    /// <summary>Number of (non-degenerate) collision triangles in the index.</summary>
    public int TriangleCount { get; private set; }

    public ModelCollision(NormalizedItem item, NormalizedModel model, ShapeRole role)
    {
        this.item = item;
        foreach (var shapeRef in model.Shapes.Where(s => s.Role == role))
        {
            var shape = item.ShapePool[shapeRef.ShapeKey];
            for (int t = 0; t < shape.Indices.Length / 3; t++)
            {
                TriangleCount++;
                if (Key(shape.Positions, shape.Indices, t) is not { } key)
                    continue;
                if (!trianglesByCorners.TryGetValue(key, out var list))
                    trianglesByCorners[key] = list = [];
                list.Add((shapeRef.ShapeKey, t));
            }
        }
    }

    public bool IsClaimed(int shapeKey, int triangle) => claimed.Contains((shapeKey, triangle));

    public static bool IsDegenerate(Vec3[] positions, int[] indices, int triangle) => Key(positions, indices, triangle) is null;

    /// <summary>
    /// All or nothing: claims a collision triangle for every non-degenerate mesh triangle, or none at all. Null ids
    /// accept any ids, as long as all claimed triangles have the same ones (returned in <paramref name="claimedIds"/>).
    /// </summary>
    public bool TryClaim(NormalizedMesh mesh, MaterialId? physicsId, GameplayId? gameplayId, out (MaterialId PhysicsId, GameplayId GameplayId)? claimedIds)
    {
        claimedIds = null;
        if (trianglesByCorners.Count == 0)
            return false;
        (MaterialId PhysicsId, GameplayId GameplayId)? ids = null;
        var taken = new HashSet<(int Shape, int Triangle)>();
        for (int t = 0; t < mesh.Indices.Length / 3; t++)
        {
            if (Key(mesh.Positions, mesh.Indices, t) is not { } key)
                continue; // degenerate: nothing to collide with
            if (!trianglesByCorners.TryGetValue(key, out var candidates))
                return false;
            int match = candidates.FindIndex(c =>
                !claimed.Contains(c) && !taken.Contains(c)
                && (physicsId ?? ids?.PhysicsId ?? item.ShapePool[c.Shape].SurfaceMaterialIds[c.Triangle]) == item.ShapePool[c.Shape].SurfaceMaterialIds[c.Triangle]
                && (gameplayId ?? ids?.GameplayId ?? item.ShapePool[c.Shape].SurfaceGameplayIds[c.Triangle]) == item.ShapePool[c.Shape].SurfaceGameplayIds[c.Triangle]);
            if (match < 0)
                return false;
            var (shape, triangle) = candidates[match];
            ids ??= (item.ShapePool[shape].SurfaceMaterialIds[triangle], item.ShapePool[shape].SurfaceGameplayIds[triangle]);
            taken.Add(candidates[match]);
        }
        if (taken.Count == 0)
            return false;
        claimed.UnionWith(taken);
        claimedIds = ids;
        return true;
    }

    /// <summary>Corners rounded to 1 mm, rotated so the smallest comes first (keeps the winding). Null when degenerate.</summary>
    static (Corner, Corner, Corner)? Key(Vec3[] positions, int[] indices, int triangle)
    {
        static Corner Round(Vec3 p) => new((int)MathF.Round(p.X * 1000), (int)MathF.Round(p.Y * 1000), (int)MathF.Round(p.Z * 1000));
        static bool Less(Corner p, Corner q) => (p.X, p.Y, p.Z).CompareTo((q.X, q.Y, q.Z)) < 0;

        var a = Round(positions[indices[triangle * 3]]);
        var b = Round(positions[indices[triangle * 3 + 1]]);
        var c = Round(positions[indices[triangle * 3 + 2]]);
        if (a == b || b == c || a == c)
            return null;
        if (Less(b, a) && Less(b, c)) return (b, c, a);
        if (Less(c, a) && Less(c, b)) return (c, a, b);
        return (a, b, c);
    }
}
