using GBX.NET;
using GBX.NET.Engines.Plug;
using System.Numerics;
using TM_GenericMapping.Common;
using TM_GenericMapping.Items.FbxGbxConversion.Importing;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;
using TM_GenericMapping.Messaging;
using TmEssentials;

namespace TM_GenericMapping.Items.FbxGbxConversion;

internal class NodeDef
{
    public required ImportedNode Node { get; set; }
    public Matrix4x4 GlobalTransform { get; set; }
    public required MeshConfig NodeConfig { get; set; }
}

internal class SocketDef
{
    public Matrix4x4 GlobalTransform { get; set; }
    public CPlugSpawnModel? WaypointSpawnModel { get; set; }
}

internal class MeshReuseCache
{
    /// <summary>Pooled meshes per source mesh + material, one entry per different local transform.</summary>
    readonly Dictionary<(int SourceMeshIndex, CPlugMaterialUserInst? Material), List<(Matrix4x4 LocalTransform, float Tolerance, int MeshKey)>> _entries = new();

    // rotation/scale part of the local transform
    const float LinearTolerance = 1e-5f;
    // translation in m: 0.1 mm, growing with the distance to the item origin (float positions have a spacing of
    // 6e-5 m at 600 m, and a node's position is the result of several operations)
    const float MinTranslationTolerance = 1e-4f;
    const float TranslationTolerancePerMeter = 5e-7f;

    /// <param name="distance">distance of the node to the item origin, decides how exact its position can be</param>
    internal bool TryGet(int sourceMeshIndex, CPlugMaterialUserInst? material, Matrix4x4 localTransform, float distance, out int meshKey)
    {
        meshKey = -1;
        if (!_entries.TryGetValue((sourceMeshIndex, material), out var candidates))
            return false;
        float tolerance = TranslationTolerance(distance);
        foreach (var candidate in candidates)
        {
            if (!IsSameTransform(candidate.LocalTransform, localTransform, MathF.Max(tolerance, candidate.Tolerance)))
                continue;
            meshKey = candidate.MeshKey;
            return true;
        }
        return false;
    }

    internal void Add(int sourceMeshIndex, CPlugMaterialUserInst? material, Matrix4x4 localTransform, float distance, int meshKey)
    {
        if (!_entries.TryGetValue((sourceMeshIndex, material), out var candidates))
            _entries[(sourceMeshIndex, material)] = candidates = new();
        candidates.Add((localTransform, TranslationTolerance(distance), meshKey));
    }

    internal static float TranslationTolerance(float distance) => MathF.Max(MinTranslationTolerance, distance * TranslationTolerancePerMeter);

    internal static bool IsSameTransform(Matrix4x4 a, Matrix4x4 b, float translationTolerance)
    {
        for (int row = 0; row < 4; row++)
        {
            float tolerance = row == 3 ? translationTolerance : LinearTolerance;
            for (int column = 0; column < 4; column++)
                if (!(MathF.Abs(a[row, column] - b[row, column]) <= tolerance))
                    return false;
        }
        return true;
    }

    /// <summary>
    /// Lightmap fit applied to a pooled mesh (see FbxMeshConverter.FitLightmapCoords): the coords as they came from the
    /// source and the offset/scale they were fitted with, so a mesh reused by another group is fitted from its source.
    /// </summary>
    internal Dictionary<NormalizedMesh, (Vec2[] Source, Vector2 Offset, float Scale)> LightmapFits { get; } = new(ReferenceEqualityComparer.Instance);
}

internal class FbxMeshConverter
{
    public static ToolResult<List<NodeDef>> ExtractMeshNodes(ImportedScene scene, ConfigIndex configIndex)
    {
        List<NodeDef> nodeDefs = [];
        var nodes = scene.CollectNodes();
        foreach (var node in nodes)
        {
            var meshConfigResult = FindMeshConfigForMesh(node.Name, configIndex);

            if (meshConfigResult.IsFailure)
                continue;

            var meshConfig = meshConfigResult.Value;

            if (meshConfig.MeshFlags.HasFlag(MeshFlags.Skip))
                continue;

            nodeDefs.Add(new NodeDef { Node = node, NodeConfig = meshConfig, GlobalTransform = node.GlobalTransform });
        }
        return ToolResult.Success(nodeDefs, nameof(FbxGbxConverter));
    }

    public static ToolResult<List<SocketDef>> ExtractSockets(ImportedScene scene, ConfigIndex configIndex)
    {
        List<SocketDef> socketDefs = new List<SocketDef>();

        var nodes = scene.CollectNodes();

        foreach (var node in nodes)
        {
            var meshConfigResult = FindMeshConfigForMesh(node.Name, configIndex);
            if (meshConfigResult.IsFailure)
                continue;

            var meshConfig = meshConfigResult.Value;
            if (!meshConfig.MeshFlags.HasFlag(MeshFlags.Socket))
                continue;
            var spawnModel = ConvertSocket(node, node.GlobalTransform, configIndex);
            socketDefs.Add(new SocketDef() { GlobalTransform = node.GlobalTransform, WaypointSpawnModel = spawnModel });
        }
        return ToolResult.Success(socketDefs, nameof(FbxGbxConverter));
    }

    /// <summary>
    /// Groups mesh nodes into <see cref="NodeDefGroup"/> buckets (static/dyna/trigger/waypoint, LOD-split)
    /// and computes a per-group anchor transform (position + rotation) that will become the group's
    /// EntityRef.Position/Rotation. Node geometry is later expressed relative to this anchor instead of world space.
    /// </summary>
    public static ToolResult<List<NodeDefGroup>> GroupNodes(List<NodeDef> nodes, IEnumerable<ImportedNode> allSceneNodes, List<SocketDef> sockets, ConfigIndex configIndex)
    {
        var lods = configIndex.ItemConfig.LodParameters?.MaxLodDistances ?? [];

        var treeValidation = FbxVegetTreeConverter.ValidateNodes(nodes, configIndex);
        if (treeValidation.IsFailure)
            return ToolResult.Fail(treeValidation);

        int maxReferencedLod = nodes
            .Where(n => n.NodeConfig.Lods is { Count: > 0 } && string.IsNullOrEmpty(n.NodeConfig.VegetTree))
            .SelectMany(n => n.NodeConfig.Lods)
            .DefaultIfEmpty(-1)
            .Max();

        if (maxReferencedLod > lods.Count)
            return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.MissingLodDistanceConfig,
                $"Mesh config references LOD index {maxReferencedLod}, but ItemConfig.LodParameters.MaxLodDistances only defines {lods.Count} distance(s).");

        var grouper = new NodeGrouper(lods, configIndex);
        var groups = grouper.Group(nodes);

        for (int i = 0; i < groups.Count; ++i)
        {
            var group = groups[i];
            foreach (var nodeAssignment in group.Nodes)
            {
                var nodeDef = nodeAssignment.NodeDef;
                nodeAssignment.GroupIndexOverride = i;
                nodeAssignment.LODMask = LODUtils.LodMaskFromLods(nodeAssignment.LodIndices.ToArray());
            }
        }

        for (int i = 0; i < groups.Count; ++i)
        {
            var group = groups[i];
            group.RelativeMovingParentGroupId = string.IsNullOrEmpty(group.RelativeMovingParentGroupId)
                ? null
                : group.RelativeMovingParentGroupId;
            if (!string.IsNullOrEmpty(group.RotationAnchorNode))
            {
                var anchorTransform = allSceneNodes.FirstOrDefault(n => n.Name == group.RotationAnchorNode)!.GlobalTransform;
                Matrix4x4.Decompose(anchorTransform, out _, out var anchorRotation, out var anchorTranslation);
                group.AnchorPosition = anchorTranslation;
                group.AnchorRotation = anchorRotation;
            }
        }

        if (sockets.Count > 0)
        {
            foreach (var group in groups)
            {
                if (group.Type != ModelType.Trigger_Waypoint)
                    continue;
                if (group.WaypointType == GBX.NET.Engines.GameData.CGameItemModel.EWaypointType.Finish)
                    continue;
                group.WaypointSpawnModel = new CPlugSpawnModelHolder { SpawnModel = sockets[0].WaypointSpawnModel! };
            }
        }

        return ToolResult.Success(groups, nameof(FbxGbxConverter));
    }

    /// <summary>
    /// Computes the group's anchor transform (as a decomposed position/rotation) used to express all of its
    /// nodes' meshes/lights in local space. Uses the moving-group's configured AnchorPosition when present,
    /// otherwise the first node's global transform position with no rotation offset (rotation hierarchy is
    /// supported by the new item model, so we don't need to bake it into vertices).
    /// </summary>
    public static (System.Numerics.Vector3 Position, System.Numerics.Quaternion Rotation) ComputeGroupAnchor(NodeDefGroup group)
    {
        if (group.AnchorPosition.HasValue)
            return (group.AnchorPosition.Value, group.AnchorRotation ?? System.Numerics.Quaternion.Identity);

        // Groups of a configured moving group must not inherit a mesh node's rotation: the entity rotation
        // (and with it the direction of the constraint axes) is only controlled via the rotation anchor node.
        if (!string.IsNullOrEmpty(group.OriginalGroupId) && group.Nodes.Count > 0)
        {
            Matrix4x4.Decompose(group.Nodes[0].NodeDef.GlobalTransform, out _, out _, out var movingTranslation);
            return (movingTranslation, System.Numerics.Quaternion.Identity);
        }

        if (group.Nodes.Count == 0)
            return (Vector3.Zero, System.Numerics.Quaternion.Identity);

        var first = group.Nodes[0].NodeDef.GlobalTransform;
        Matrix4x4.Decompose(first, out _, out var rot, out var translation);
        return (translation, rot);
    }

    /// <summary>
    /// Transform relative to a group anchor. The anchor position is subtracted before rotating: multiplying with the
    /// inverted anchor matrix adds and subtracts rotated world positions, far from the origin the rounding of that is
    /// bigger than real differences between transforms.
    /// </summary>
    internal static Matrix4x4 ToAnchorSpace(Matrix4x4 globalTransform, System.Numerics.Vector3 anchorPosition, System.Numerics.Quaternion anchorRotation)
    {
        globalTransform.Translation -= anchorPosition;
        return globalTransform * Matrix4x4.CreateFromQuaternion(System.Numerics.Quaternion.Inverse(anchorRotation));
    }

    public static ToolResult<None> ExtractMeshes(
        ImportedScene scene,
        List<NodeDefGroup> groups,
        List<MaterialDef> materials,
        List<NodeDef> nodes,
        FbxGbxConversionInput config,
        NormalizedItem item,
        Dictionary<int, int> groupIndexToModelKey,
        Dictionary<int, System.Numerics.Vector3> groupIndexToAnchorPosition,
        Dictionary<int, System.Numerics.Quaternion> groupIndexToAnchorRotation,
        MeshReuseCache? reuseCache = null)
    {
        // Maps a source mesh (by scene mesh index + resulting local transform + material) to an already
        // created MeshPool entry, so that meshes shared between multiple nodes (or multiple mesh slots of
        // the same node) are only converted/stored once. We intentionally do NOT merge submeshes by
        // material here (unlike the old converter), since merging would combine otherwise-shareable meshes
        // into a single unique blob and break reuse detection.
        // The local transforms are compared with a tolerance (see MeshReuseCache): two occurrences of the same
        // shape that only differ by their node's world position/rotation have mathematically identical local
        // transforms, but they still differ by floating-point rounding noise.
        // Pass one MeshReuseCache for the whole item so meshes are also shared between variants.
        var reuse = reuseCache ?? new MeshReuseCache();
        Dictionary<int, List<(int MeshKey, int MaterialKey, NodeLodAssignment NodeAssignment)>> meshRefsByGroup = new();

        foreach(var group in groups)
        {
            foreach (var nodeAssignment in group.Nodes)
            {
                var node = nodeAssignment.NodeDef;

                if (!node.NodeConfig.MeshFlags.HasMeshData())
                    continue;
                if (node.Node.MeshIndices.Count == 0)
                    continue;
                if (nodeAssignment.GroupIndexOverride < 0)
                    continue;
                if ((group.SkipVisible || group.SkipCollision)
                    && (ComputeMeshProperties(node.NodeConfig, group) & (MeshProperties.Visible | MeshProperties.Collidable)) == 0)
                    continue;

                var localTransform = ToAnchorSpace(node.GlobalTransform, groupIndexToAnchorPosition[nodeAssignment.GroupIndexOverride], groupIndexToAnchorRotation[nodeAssignment.GroupIndexOverride]);
                float distance = node.GlobalTransform.Translation.Length();

                if (!meshRefsByGroup.TryGetValue(nodeAssignment.GroupIndexOverride, out var groupList))
                    meshRefsByGroup[nodeAssignment.GroupIndexOverride] = groupList = new();

                foreach (int meshIndex in node.Node.MeshIndices)
                {
                    var mesh = scene.Meshes[meshIndex];
                    var material = materials[mesh.MaterialIndex];
                    if (material.IsPlaceholder && !node.NodeConfig.MeshFlags.IsTrigger())
                        continue;   // a mesh without a valid material (e.g. an empty material slot) is not exported

                    if (!reuse.TryGet(meshIndex, material.MaterialInstance, localTransform, distance, out var meshKey))
                    {
                        var normMesh = ConvertMesh(mesh, material, localTransform, node.NodeConfig);
                        meshKey = item.MeshPool.Count == 0 ? 0 : item.MeshPool.Keys.Max() + 1;
                        item.MeshPool[meshKey] = normMesh;
                        reuse.Add(meshIndex, material.MaterialInstance, localTransform, distance, meshKey);
                    }

                    int materialKey;
                    if (group.VegetTree is not null)
                    {
                        var texResult = FbxVegetTreeConverter.GetOrAddTextureSetMaterial(item, material);
                        if (texResult.IsFailure)
                            return ToolResult.Fail(texResult);
                        materialKey = texResult.Value;
                    }
                    else
                    {
                        materialKey = GetOrAddMaterial(item, material.MaterialInstance);
                    }
                    groupList.Add((meshKey, materialKey, nodeAssignment));
                }
            }
        }
       

        foreach (var (groupIndex, meshRefs) in meshRefsByGroup)
        {
            var modelKey = groupIndexToModelKey[groupIndex];
            var model = item.ModelPool[modelKey];
            // one group = one lightmap: its coords are fitted into 0..1 together (a set lightmap size stays as it is)
            FitLightmapCoords(item, meshRefs, reuse);
            foreach (var (meshKey, materialKey, nodeAssignment) in meshRefs)
            {
                var mesh = item.MeshPool[meshKey];
                var meshRef = new MeshRef
                {
                    MeshKey = meshKey,
                    MaterialKey = materialKey,
                    LODMask = nodeAssignment.LODMask,
                    Properties = ComputeMeshProperties(nodeAssignment.NodeDef.NodeConfig, groups[groupIndex]),
                    PreLightGenerator = GbxItemUtils.ComputePreLightGenFromMeshData(mesh),
                };
                if(nodeAssignment.NodeDef.NodeConfig.LightmapSize.HasValue && meshRef.PreLightGenerator != null)
                    GbxItemUtils.SetLightmapSizeLengthMeters(meshRef.PreLightGenerator, nodeAssignment.NodeDef.NodeConfig.LightmapSize.Value);
                model.Meshes.Add(meshRef);
            }
        }

        return ToolResult.Success(None.Value, nameof(FbxGbxConverter));
    }

    /// <summary>
    /// Lightmap coords must lie in 0..1: the item stores them as 16 bit 0..1 values (crystal geometry), anything
    /// outside is clamped and the faces lose their lightmap. A group's coords may use any range in Blender: they are
    /// fitted into 0..1 together (uniform scale + offset, the layout is kept). The size computed from the mesh data
    /// follows on its own (same texel density); a lightmap size set by the user is kept as set.
    /// Meshes shared with a group that needed another fit get their own copy.
    /// </summary>
    static void FitLightmapCoords(
        NormalizedItem item,
        List<(int MeshKey, int MaterialKey, NodeLodAssignment NodeAssignment)> meshRefs,
        MeshReuseCache reuse)
    {
        Vec2[]? SourceOf(NormalizedMesh m) =>
            reuse.LightmapFits.TryGetValue(m, out var fit) ? fit.Source : m.LightmapCoords;

        float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
        foreach (var key in meshRefs.Select(r => r.MeshKey).Distinct())
        {
            var source = SourceOf(item.MeshPool[key]);
            if (source is null)
                continue;
            foreach (var uv in source)
            {
                minX = MathF.Min(minX, uv.X); maxX = MathF.Max(maxX, uv.X);
                minY = MathF.Min(minY, uv.Y); maxY = MathF.Max(maxY, uv.Y);
            }
        }
        if (minX > maxX)
            return;

        const float eps = 1e-5f;
        var extent = MathF.Max(maxX - minX, maxY - minY);
        var scale = extent > 1f + eps ? 1f / extent : 1f;
        static float Shift(float min, float max) => min < -eps ? -min : max > 1f + eps ? 1f - max : 0f;
        var offset = new Vector2(Shift(minX * scale, maxX * scale), Shift(minY * scale, maxY * scale));

        Vec2[] Apply(Vec2[] source) =>
            source.Select(uv => new Vec2(uv.X * scale + offset.X, uv.Y * scale + offset.Y)).ToArray();

        var copies = new Dictionary<int, int>();
        for (int i = 0; i < meshRefs.Count; i++)
        {
            var (meshKey, materialKey, nodeAssignment) = meshRefs[i];
            if (copies.TryGetValue(meshKey, out var copyKey))
            {
                meshRefs[i] = (copyKey, materialKey, nodeAssignment);
                continue;
            }
            var mesh = item.MeshPool[meshKey];
            if (mesh.LightmapCoords is null)
                continue;

            if (reuse.LightmapFits.TryGetValue(mesh, out var fit))
            {
                if (fit.Offset == offset && fit.Scale == scale)
                    continue;
                var copy = CopyMesh(mesh);
                copy.LightmapCoords = Apply(fit.Source);
                copyKey = item.MeshPool.Keys.Max() + 1;
                item.MeshPool[copyKey] = copy;
                reuse.LightmapFits[copy] = (fit.Source, offset, scale);
                copies[meshKey] = copyKey;
                meshRefs[i] = (copyKey, materialKey, nodeAssignment);
                continue;
            }

            reuse.LightmapFits[mesh] = (mesh.LightmapCoords, offset, scale);
            if (scale != 1f || offset != Vector2.Zero)
                mesh.LightmapCoords = Apply(mesh.LightmapCoords);
        }
    }

    static NormalizedMesh CopyMesh(NormalizedMesh m) => new()
    {
        Positions = m.Positions,
        Normals = m.Normals,
        TexCoords0 = m.TexCoords0,
        LightmapCoords = m.LightmapCoords,
        TexCoords1 = m.TexCoords1,
        TexCoords2 = m.TexCoords2,
        Colors = m.Colors,
        Colors2 = m.Colors2,
        Indices = m.Indices,
        TangentUs = m.TangentUs,
        TangentVs = m.TangentVs,
        DirtyVision = m.DirtyVision,
        IsStatic = m.IsStatic,
        SkipVision = m.SkipVision,
        CompressTexCoords = m.CompressTexCoords,
        CompressLocalFloat3 = m.CompressLocalFloat3,
        Name = m.Name,
    };

    static int GetOrAddMaterial(NormalizedItem item, CPlugMaterialUserInst materialInstance)
    {
        foreach (var (key, existing) in item.MaterialPool)
        {
            if (ReferenceEquals(existing.MaterialUserInst, materialInstance))
                return key;
        }

        int newKey = item.MaterialPool.Count == 0 ? 0 : item.MaterialPool.Keys.Max() + 1;
        item.MaterialPool[newKey] = new NormalizedMaterial
        {
            Type = MaterialType.UserInstance,
            MaterialUserInst = materialInstance,
            Name = GbxItemUtils.MaterialToName(materialInstance),
        };
        return newKey;
    }

    static MeshProperties ComputeMeshProperties(MeshConfig meshConfig, NodeDefGroup group)
    {
        var properties = MeshProperties.Enabled;
        if (!meshConfig.MeshFlags.HasFlag(MeshFlags.NonCollidable) && !group.SkipCollision)
            properties |= MeshProperties.Collidable;
        if (!meshConfig.MeshFlags.HasFlag(MeshFlags.Invisible) && !group.SkipVisible)
            properties |= MeshProperties.Visible;
        if (meshConfig.Lods.Count > 0)
            properties |= MeshProperties.LOD;
        return properties;
    }

    public static Matrix4x4 CoordinateConversionMatrix = Matrix4x4.Identity;

    static NormalizedMesh ConvertMesh(ImportedMesh mesh, MaterialDef material, Matrix4x4 localTransform, MeshConfig meshConfig)
    {
        var normalizedMesh = new NormalizedMesh();

        var scaleMatrix = Matrix4x4.CreateScale(1);

        var normalMatrix = ComputeNormalMatrix(localTransform);

        normalizedMesh.Positions = TransformVectors(mesh.Positions, localTransform, scaleMatrix, false).ToArray();

        var indices = (int[])mesh.Indices.Clone();

        bool isMirrored = GetDeterminant3x3(localTransform) < 0f;
        if (isMirrored)
            indices = FlipWinding(indices);
        normalizedMesh.Indices = indices;

        normalizedMesh.Normals = TransformVectors(mesh.Normals, normalMatrix, Matrix4x4.Identity, true).ToArray();

        if (string.IsNullOrWhiteSpace(meshConfig.VegetTree))
        {
            if (material.DMaterial is null || material.DMaterial.HasTexUvLayer)
            {
                int texChannelIndex = 0;
                if (mesh.TextureCoordinateChannels.Length > texChannelIndex)
                    normalizedMesh.TexCoords0 = mesh.TextureCoordinateChannels[texChannelIndex].Select(tc => new Vec2(tc.X, tc.Y)).ToArray();

                if (mesh.Tangents is not null)
                    normalizedMesh.TangentUs = TransformVectors(mesh.Tangents, localTransform, Matrix4x4.Identity, true).ToArray();
                if (mesh.BiTangents is not null)
                    normalizedMesh.TangentVs = TransformVectors(mesh.BiTangents, localTransform, Matrix4x4.Identity, true).ToArray();
            }

            if (material.DMaterial is null || material.DMaterial.HasLightmapUvlayer)
            {
                int lightmapChannelIndex = 1;
                if (mesh.TextureCoordinateChannels.Length > lightmapChannelIndex)
                    normalizedMesh.LightmapCoords = mesh.TextureCoordinateChannels[lightmapChannelIndex].Select(tc => new Vec2(tc.X, tc.Y)).ToArray();
            }
        }
        else
        {
            var texAssets = material.TextureAssets;

            int texChannelIndex = 0;
            if (mesh.TextureCoordinateChannels.Length > texChannelIndex)
                normalizedMesh.TexCoords0 = mesh.TextureCoordinateChannels[texChannelIndex].Select(tc => new Vec2(tc.X, tc.Y)).ToArray();

            // tangents like non-tree meshes (game trees have them; without, the streams got zero tangents)
            if (mesh.Tangents is not null)
                normalizedMesh.TangentUs = TransformVectors(mesh.Tangents, localTransform, Matrix4x4.Identity, true).ToArray();
            if (mesh.BiTangents is not null)
                normalizedMesh.TangentVs = TransformVectors(mesh.BiTangents, localTransform, Matrix4x4.Identity, true).ToArray();

            // channels keep their positions (ItemCompiler writes TexCoords0, LightmapCoords, TexCoords1, TexCoords2):
            // bark kinds: 1 = lightmap/unwrap, 2 = extra; leaf cards: 1 and 2 are data (no lightmap)
            Vec2[]? Channel(int index) => mesh.TextureCoordinateChannels.Length > index
                ? mesh.TextureCoordinateChannels[index].Select(tc => new Vec2(tc.X, tc.Y)).ToArray()
                : null;
            if (texAssets.VegetHasLightmap)
            {
                normalizedMesh.LightmapCoords = Channel(1);
                normalizedMesh.TexCoords1 = Channel(2);
            }
            else
            {
                normalizedMesh.TexCoords1 = Channel(1);
                normalizedMesh.TexCoords2 = Channel(2);
            }
        }


        static int[] ToArgb(Vector4[] channel) => channel.Select(c =>
            new GBX.NET.Color(c.X * 255f, c.Y * 255f, c.Z * 255f, c.W * 255f).ToArgb()).ToArray();
        bool isVeget = !string.IsNullOrWhiteSpace(meshConfig.VegetTree);
        if (material.DMaterial is null || material.DMaterial.HasColor0)
        {
            // tree meshes: color layer 0 = Color0, layer 1 = Color1 (leaf cards' per card data, needed by the game)
            if (mesh.VertexColorChannels.Length == 1 || (isVeget && mesh.VertexColorChannels.Length > 1))
                normalizedMesh.Colors = ToArgb(mesh.VertexColorChannels[0]);
            else if (!isVeget)   // game tree meshes without colors have no Color0 stream: don't add a white one
                normalizedMesh.Colors = Enumerable.Repeat(-1, mesh.Positions.Length).ToArray();
        }
        if (isVeget && mesh.VertexColorChannels.Length > 1)
            normalizedMesh.Colors2 = ToArgb(mesh.VertexColorChannels[1]);

        normalizedMesh.Name = mesh.Name;

        DeduplicateVertices(normalizedMesh);

        return normalizedMesh;
    }

    static CPlugSpawnModel ConvertSocket(ImportedNode node, Matrix4x4 globalTransform, ConfigIndex configIndex)
    {
        var spawnModel = GbxItemUtils.CreateSpawnModel();

        var scaleMatrix = Matrix4x4.CreateScale(1);

        Matrix4x4.Decompose(globalTransform, out _, out var nodeRotation, out var translation);
        // the socket model (car fbx) carries a +90 degree X rotation (Blender) for an upright car facing forward, which
        // is +90 around X in target space too. Undo it in the node's LOCAL frame (applied before the node rotation;
        // q1 * q2 applies q2 first), so an unrotated car gives an identity spawn like Nadeo's items. The old code
        // (X90 * node) applied +90 in world space: unrotated cars became 180 deg around X and every user rotation was
        // conjugated (a sideways tilt became a rotation around the up axis). Verified in game 2026-12-03.
        nodeRotation = nodeRotation * Quaternion.CreateFromXRotationDegrees(-90);

        spawnModel.Loc = Iso4Utils.IsoFromTransform(translation, nodeRotation);

        if (configIndex.ItemConfig.Waypoint is null)
            return spawnModel;

        if (configIndex.ItemConfig.Waypoint.TorqueX.HasValue)
            spawnModel.TorqueX = configIndex.ItemConfig.Waypoint.TorqueX.Value;
        if (configIndex.ItemConfig.Waypoint.DefaultGravitySpawn.HasValue)
            spawnModel.DefaultGravitySpawn = configIndex.ItemConfig.Waypoint.DefaultGravitySpawn.Value;
        if (configIndex.ItemConfig.Waypoint.TorqueDuration.HasValue)
            spawnModel.TorqueDuration = TimeInt32.FromMilliseconds(configIndex.ItemConfig.Waypoint.TorqueDuration.Value);
        return spawnModel;
    }

    static IEnumerable<Vec3> TransformVectors(IEnumerable<Vector3> vectors, Matrix4x4 m1, Matrix4x4 m2, bool normalize)
    {
        return vectors
                .Select(n => Vector3.Transform(n, m1))
                .Select(n => Vector3.Transform(n, m2 * CoordinateConversionMatrix))
                .Select(v => normalize ? new Vec3(v.X, v.Y, v.Z).GetNormalized() : new Vec3(v.X, v.Y, v.Z));
    }

    internal static ToolResult<MeshConfig> FindMeshConfigForMesh(string meshName, ConfigIndex configIndex)
    {
        if(!configIndex.MeshConfigsByName.TryGetValue(meshName, out var meshConfig) && !configIndex.ItemConfig.ConversionOptions.HasFlag(ItemConversionOptions.MeshConfigFromObjectNames))
            return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.MissingMeshConfig, meshName);
        if (configIndex.ItemConfig.ConversionOptions.HasFlag(ItemConversionOptions.MeshConfigFromObjectNames))
            meshConfig = MeshConfigFromMeshName(meshConfig, meshName, configIndex);

        return ToolResult.Success(meshConfig!, nameof(FbxGbxConverter));
    }

    static MeshConfig MeshConfigFromMeshName(MeshConfig? meshConfig, string meshName, ConfigIndex configIndex)
    {
        const string lod0 = "_Lod0";
        const string lod1 = "_Lod1";
        const string socket = "_socket_";
        const string trigger = "_trigger_";
        const string notVisible = "_notvisible_";
        const string notCollidable = "_notcollidable_";
        const string skip = "_skip_";
        const string single = "_single_";
        const string moving = "_moving_";

        meshConfig ??= new MeshConfig() { Name = meshName, MeshFlags = MeshFlags.None };

        if (meshName.Contains(lod0))
            meshConfig.Lods.Add(0);

        if (meshName.Contains(lod1))
            meshConfig.Lods.Add(1);

        if (meshName.Contains(socket))
            meshConfig.MeshFlags |= MeshFlags.Socket;

        if (meshName.Contains(trigger))
        {
            meshConfig.MeshFlags |= MeshFlags.TriggerWaypoint;
            meshConfig.MeshFlags |= MeshFlags.NonCollidable;
            meshConfig.MeshFlags |= MeshFlags.Invisible;
            meshConfig.WaypointType = configIndex.ItemConfig.Waypoint?.Type;
        }
        if (meshName.Contains(single))
            meshConfig.MeshFlags |= MeshFlags.SingleMesh;

        if (meshName.Contains(moving))
            meshConfig.MeshFlags |= MeshFlags.Moving;

        if (meshName.Contains(notVisible))
            meshConfig.MeshFlags |= MeshFlags.Invisible;

        if (meshName.Contains(notCollidable))
            meshConfig.MeshFlags |= MeshFlags.NonCollidable;

        if (meshName.Contains(skip))
            meshConfig.MeshFlags |= MeshFlags.Skip;

        return meshConfig;
    }

    private static NormalizedMesh MergeMeshes(IEnumerable<NormalizedMesh> meshes)
    {
        var list = meshes.ToList();

        var result = new NormalizedMesh
        {
            Name = list[0].Name,
        };

        var positions = new List<Vec3>();
        var normals = new List<Vec3>();
        var texCoords = new List<Vec2>();
        var lightmapCoords = new List<Vec2>();
        var texCoords1 = new List<Vec2>();
        var texCoords2 = new List<Vec2>();
        var tangentsU = new List<Vec3>();
        var tangentsV = new List<Vec3>();
        var colors = new List<int>();
        var colors2 = new List<int>();
        var indices = new List<int>();

        int vertexOffset = 0;

        foreach (var mesh in list)
        {
            positions.AddRange(mesh.Positions);
            normals.AddRange(mesh.Normals);

            if (mesh.TexCoords0 != null)
                texCoords.AddRange(mesh.TexCoords0);

            if (mesh.LightmapCoords != null)
                lightmapCoords.AddRange(mesh.LightmapCoords);

            if (mesh.TexCoords1 != null)
                texCoords1.AddRange(mesh.TexCoords1);

            if (mesh.TexCoords2 != null)
                texCoords2.AddRange(mesh.TexCoords2);

            if (mesh.TangentUs != null)
                tangentsU.AddRange(mesh.TangentUs);

            if (mesh.TangentVs != null)
                tangentsV.AddRange(mesh.TangentVs);

            if (mesh.Colors != null)
                colors.AddRange(mesh.Colors);

            if (mesh.Colors2 != null)
                colors2.AddRange(mesh.Colors2);

            foreach (var index in mesh.Indices)
                indices.Add(index + vertexOffset);

            vertexOffset += mesh.Positions.Length;
        }

        result.Positions = positions.ToArray();
        result.Normals = normals.ToArray();
        result.Indices = indices.ToArray();

        result.TexCoords0 = texCoords.Count > 0 ? texCoords.ToArray() : null;
        result.LightmapCoords = lightmapCoords.Count > 0 ? lightmapCoords.ToArray() : null;
        // extra tree channels only when every merged mesh has them (else the arrays would not line up)
        result.TexCoords1 = texCoords1.Count == positions.Count ? texCoords1.ToArray() : null;
        result.TexCoords2 = texCoords2.Count == positions.Count ? texCoords2.ToArray() : null;
        result.TangentUs = tangentsU.Count > 0 ? tangentsU.ToArray() : null;
        result.TangentVs = tangentsV.Count > 0 ? tangentsV.ToArray() : null;
        result.Colors = colors.Count > 0 ? colors.ToArray() : null;
        result.Colors2 = colors2.Count == positions.Count ? colors2.ToArray() : null;

        DeduplicateVertices(result);
        return result;
    }

    private static void DeduplicateVertices(NormalizedMesh mesh)
    {
        var vertexMap = new Dictionary<VertexKey, int>();

        var positions = new List<Vec3>();
        var normals = new List<Vec3>();
        var texCoords = mesh.TexCoords0 != null ? new List<Vec2>() : null;
        var lightmapCoords = mesh.LightmapCoords != null ? new List<Vec2>() : null;
        var texCoords1 = mesh.TexCoords1 != null ? new List<Vec2>() : null;
        var texCoords2 = mesh.TexCoords2 != null ? new List<Vec2>() : null;
        var tangentUs = mesh.TangentUs != null ? new List<Vec3>() : null;
        var tangentVs = mesh.TangentVs != null ? new List<Vec3>() : null;
        var colors = mesh.Colors != null ? new List<int>() : null;
        var colors2 = mesh.Colors2 != null ? new List<int>() : null;

        var newIndices = new int[mesh.Indices.Length];

        for (int i = 0; i < mesh.Indices.Length; i++)
        {
            int oldIndex = mesh.Indices[i];

            var key = new VertexKey(
                mesh.Positions[oldIndex],
                mesh.Normals[oldIndex],
                mesh.TexCoords0?[oldIndex],
                mesh.LightmapCoords?[oldIndex],
                mesh.TexCoords1?[oldIndex],
                mesh.TexCoords2?[oldIndex],
                mesh.TangentUs?[oldIndex],
                mesh.TangentVs?[oldIndex],
                mesh.Colors?[oldIndex],
                mesh.Colors2?[oldIndex]
            );

            if (!vertexMap.TryGetValue(key, out int newIndex))
            {
                newIndex = positions.Count;
                vertexMap.Add(key, newIndex);

                positions.Add(mesh.Positions[oldIndex]);
                normals.Add(mesh.Normals[oldIndex]);

                texCoords?.Add(mesh.TexCoords0![oldIndex]);
                lightmapCoords?.Add(mesh.LightmapCoords![oldIndex]);
                texCoords1?.Add(mesh.TexCoords1![oldIndex]);
                texCoords2?.Add(mesh.TexCoords2![oldIndex]);
                tangentUs?.Add(mesh.TangentUs![oldIndex]);
                tangentVs?.Add(mesh.TangentVs![oldIndex]);
                colors?.Add(mesh.Colors![oldIndex]);
                colors2?.Add(mesh.Colors2![oldIndex]);
            }

            newIndices[i] = newIndex;
        }

        mesh.Positions = positions.ToArray();
        mesh.Normals = normals.ToArray();
        mesh.TexCoords0 = texCoords?.ToArray();
        mesh.LightmapCoords = lightmapCoords?.ToArray();
        mesh.TexCoords1 = texCoords1?.ToArray();
        mesh.TexCoords2 = texCoords2?.ToArray();
        mesh.TangentUs = tangentUs?.ToArray();
        mesh.TangentVs = tangentVs?.ToArray();
        mesh.Colors = colors?.ToArray();
        mesh.Colors2 = colors2?.ToArray();
        mesh.Indices = newIndices;
    }

    private readonly record struct VertexKey(
        Vec3 Position,
        Vec3 Normal,
        Vec2? TexCoord,
        Vec2? LightmapCoord,
        Vec2? TexCoord1,
        Vec2? TexCoord2,
        Vec3? TangentU,
        Vec3? TangentV,
        int? Color,
        int? Color2);

    static float GetDeterminant3x3(Matrix4x4 m)
    {
        return m.M11 * (m.M22 * m.M33 - m.M23 * m.M32)
             - m.M12 * (m.M21 * m.M33 - m.M23 * m.M31)
             + m.M13 * (m.M21 * m.M32 - m.M22 * m.M31);
    }

    static int[] FlipWinding(int[] indices)
    {
        var result = new int[indices.Length];
        for (int i = 0; i < indices.Length; i += 3)
        {
            result[i] = indices[i];
            result[i + 1] = indices[i + 2];
            result[i + 2] = indices[i + 1];
        }
        return result;
    }

    static Matrix4x4 ComputeNormalMatrix(Matrix4x4 m)
    {
        float a1 = m.M11, a2 = m.M12, a3 = m.M13;
        float b1 = m.M21, b2 = m.M22, b3 = m.M23;
        float c1 = m.M31, c2 = m.M32, c3 = m.M33;

        float det = a1 * (b2 * c3 - b3 * c2)
                  - a2 * (b1 * c3 - b3 * c1)
                  + a3 * (b1 * c2 - b2 * c1);

        if (MathF.Abs(det) < 1e-8f)
            return Matrix4x4.Identity;

        float invDet = 1f / det;

        float i11 = (b2 * c3 - b3 * c2) * invDet;
        float i12 = -(b1 * c3 - b3 * c1) * invDet;
        float i13 = (b1 * c2 - b2 * c1) * invDet;
        float i21 = -(a2 * c3 - a3 * c2) * invDet;
        float i22 = (a1 * c3 - a3 * c1) * invDet;
        float i23 = -(a1 * c2 - a2 * c1) * invDet;
        float i31 = (a2 * b3 - a3 * b2) * invDet;
        float i32 = -(a1 * b3 - a3 * b1) * invDet;
        float i33 = (a1 * b2 - a2 * b1) * invDet;

        var result = Matrix4x4.Identity;
        result.M11 = i11; result.M12 = i12; result.M13 = i13;
        result.M21 = i21; result.M22 = i22; result.M23 = i23;
        result.M31 = i31; result.M32 = i32; result.M33 = i33;
        return result;
    }
}
