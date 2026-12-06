using GBX.NET.Engines.GameData;
using GBX.NET.Engines.Plug;
using System.Numerics;
using TM_GenericMapping.Items.FbxGbxConversion.Importing;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;
using TM_GenericMapping.Messaging;
using static GBX.NET.Engines.Plug.NPlugModelKit_SDataBase;

namespace TM_GenericMapping.Items.FbxGbxConversion;

internal class ConfigIndex
{
    public Dictionary<string, MeshConfig> MeshConfigsByName { get; set; } = new Dictionary<string, MeshConfig>();
    public Dictionary<string, MaterialConfig> MaterialConfigsByName { get; set; } = new Dictionary<string, MaterialConfig>();
    public Dictionary<string, LightConfig> LightConfigsByName { get; set; } = new Dictionary<string, LightConfig>();
    public Dictionary<string, InstanceCollectionConfig> InstanceCollectionConfigsByName { get; set; } = new Dictionary<string, InstanceCollectionConfig>();
    public Dictionary<string, InstanceConfig> InstanceConfigsByName { get; set; } = new Dictionary<string, InstanceConfig>();
    public Dictionary<string, MovingGroupConfig> MovingGroupConfigsByName { get; set; } = new Dictionary<string, MovingGroupConfig>();

    public Dictionary<string, VegetTreeConfig> VegetTreeConfigsByName { get; set; } = new Dictionary<string, VegetTreeConfig>();
    public Dictionary<string, AssetConfig> AssetsById { get; set; } = new Dictionary<string, AssetConfig>();
    public Dictionary<string, ParticleFxConfig> ParticleFxConfigsByName { get; set; } = new Dictionary<string, ParticleFxConfig>();

    // converted once per conversion (keyed by fx config name) so all variants reference the same node
    public Dictionary<string, CPlugFxSystem> LoadedFxSystemsByName { get; set; } = new Dictionary<string, CPlugFxSystem>();

    public Dictionary<string, string> OriginalNodes { get; set; } = new();

    public ItemConfig ItemConfig { get; set; } = null!;

    private ConfigIndex()
    {
    }

    public static ConfigIndex FromItemConfig(ItemConfig config)
    {
        var index = new ConfigIndex();
        index.MeshConfigsByName = config.Meshes.ToDictionary(m => m.Name, m => m);
        index.MaterialConfigsByName = config.Materials.ToDictionary(m => m.Name, m => m);
        index.LightConfigsByName = config.Lights.ToDictionary(m => m.Name, m => m);
        index.InstanceCollectionConfigsByName = config.InstanceCollections.ToDictionary(ic => ic.Name, ic => ic);
        index.InstanceConfigsByName = config.Instances.ToDictionary(i => i.Name, i => i);
        index.MovingGroupConfigsByName = config.MovingGroups.ToDictionary(mg => mg.MovingGroupId, mg => mg);
        index.VegetTreeConfigsByName = config.VegetTrees.ToDictionary(t => t.Name, t => t);
        index.AssetsById = config.Assets.ToDictionary(a => a.Id, a => a);
        index.ParticleFxConfigsByName = config.ParticleFx.ToDictionary(p => p.Name, p => p);
        index.ItemConfig = config;
        index.OriginalNodes = new();
        return index;
    }
}

/// <summary>
/// Converts FBX scenes into <see cref="NormalizedItem"/>/<see cref="CGameItemModel"/> using the new
/// position/rotation hierarchy item model. Unlike the legacy <see cref="FbxGbxConverter"/>, mesh vertices
/// are NOT baked into a shared world anchor - each group's meshes are expressed relative to the group's own
/// anchor transform (position AND rotation), and that anchor is stored on the group's EntityRef, since
/// NormalizedItem natively supports a position/rotation hierarchy.
/// </summary>
public class FbxGbxConverter
{

    public ToolResult<CGameItemModel> ConvertToGbx(FbxGbxConversionInput conversionInput, CompileOptions? compileOptions = null)
    {
        var normalizedItemResult = ConvertToNormalizedItem(conversionInput);
        if (normalizedItemResult.IsFailure)
            return ToolResult.Fail(normalizedItemResult);

        var buildSettings = BuildSettings.DefaultFromItem(normalizedItemResult.Value);
        var compiler = new ItemCompiler();
        var itemResult = compiler.Compile(normalizedItemResult.Value, buildSettings, compileOptions ?? new CompileOptions());

        if (itemResult.IsFailure)
            return ToolResult.Fail(itemResult);

        return ToolResult.Success(itemResult.Value, nameof(FbxGbxConverter));
    }

    public ToolResult<CGameItemModel> ConvertToGbxAndSaveItem(FbxGbxConversionInput conversionInput, CompileOptions? compileOptions = null)
    {
        if (string.IsNullOrWhiteSpace(conversionInput.ItemOutputPath))
            return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.InvalidItemOutputPath);

        var itemResult = ConvertToGbx(conversionInput, compileOptions);
        if (itemResult.IsFailure)
            return ToolResult.Fail(itemResult);

        Directory.CreateDirectory(Path.GetDirectoryName(conversionInput.ItemOutputPath)!);
        itemResult.Value.Save(conversionInput.ItemOutputPath);

        Console.WriteLine(conversionInput.ItemOutputPath);
        return itemResult;
    }

    public ToolResult<NormalizedItem> ConvertToNormalizedItem(FbxGbxConversionInput conversionInput)
    {
        ConfigIndex configIndex = ConfigIndex.FromItemConfig(conversionInput.ItemConfig);
        var sceneResult = ImportScene(conversionInput, configIndex);
        if (sceneResult.IsFailure)
            return ToolResult.Fail(sceneResult);

        return ConvertToNormalizedItem(sceneResult.Value, conversionInput, configIndex);
    }

    ToolResult<ImportedScene> ImportScene(FbxGbxConversionInput conversionInput, ConfigIndex configIndex)
    {
        try 
        { 
            var importer = CreateSceneImporter(conversionInput.ItemConfig.Scale);
            var scene = importer.Import(conversionInput.Fbx);
            importer.FixConfigAxes(conversionInput.ItemConfig);
            FixConfigScale(conversionInput.ItemConfig);   // meshes are scaled by the importer, config positions here

            var res = ResolveInstances(scene, configIndex);
            if (res.IsFailure)
                return ToolResult.Fail(res);
            return ToolResult.Success(scene, nameof(FbxGbxConverter));
        }
        catch (Exception e)
        {
            return ToolResult.Fail<ImportedScene>(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.FbxParsingError, e);
        }
    }
    protected virtual ISceneImporter CreateSceneImporter(float scale) => new SilkAssimpSceneImporter(scale);

    ToolResult<NormalizedItem> ConvertToNormalizedItem(ImportedScene scene, FbxGbxConversionInput config, ConfigIndex configIndex)
    {
        var item = new NormalizedItem();
        var reuseCache = new MeshReuseCache();
        var variants = config.ItemConfig.Variants;

        if (variants.Count == 0)
        {
            var containerResult = BuildContainerModel(item, scene, config, configIndex, null, 0, reuseCache);
            if (containerResult.IsFailure)
                return ToolResult.Fail(containerResult);
            item.Model = containerResult.Value;
        }
        else
        {
            var duplicate = variants.GroupBy(v => v.Name).FirstOrDefault(g => g.Count() > 1);
            if (duplicate is not null)
                return ToolResult.Fail<NormalizedItem>(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.MissingMeshConfig, $"Duplicate variant name '{duplicate.Key}'.");

            var variantList = new NormalizedModel { Type = ModelType.Variant_List };
            item.ModelPool[0] = variantList;
            item.Model = variantList;

            foreach (var variantConfig in variants)
            {
                int containerKey = item.ModelPool.Keys.Max() + 1;
                var containerResult = BuildContainerModel(item, scene, config, configIndex, variantConfig.Name, containerKey, reuseCache);
                if (containerResult.IsFailure)
                    return ToolResult.Fail(containerResult);

                variantList.Variants.Add(new NormalizedVariant
                {
                    ModelKey = containerKey,
                    Tags = new Dictionary<string, string>(variantConfig.Tags),
                    HiddenInManualCycle = variantConfig.HiddenInManualCycle,
                });
            }
        }

        SetMetaData(item, config);
        item.PlacementParam = CreatePlacementParameters(config);

        return ToolResult.Success(item, nameof(FbxGbxConverter));
    }

    static bool IsInVariant(string? elementVariant, string? variant)
        => variant is null || string.IsNullOrEmpty(elementVariant) || elementVariant == variant;

    /// <summary>
    /// Builds a container model (registered at <paramref name="rootKey"/>) holding all groups of the scene.
    /// If <paramref name="variant"/> is set, only meshes/lights without a Variant or with a matching Variant are included.
    /// </summary>
    ToolResult<NormalizedModel> BuildContainerModel(NormalizedItem item, ImportedScene scene, FbxGbxConversionInput config, ConfigIndex configIndex, string? variant, int rootKey, MeshReuseCache reuseCache)
    {
        var res = ExtractAndGroupFbxData(scene, config, configIndex, variant,
            out var groups, 
            out var lights, 
            out var sockets, 
            out var nodes, 
            out var materials);
        if (res.IsFailure)
            return ToolResult.Fail(res);

        // A Start without waypoint trigger: the socket is the item's spawn on its own (GroupNodes only attaches
        // sockets to trigger groups)
        if (config.ItemConfig.Waypoint?.Type == GBX.NET.Engines.GameData.CGameItemModel.EWaypointType.Start
            && sockets.Count > 0
            && !groups.Any(g => g.Type == ModelType.Trigger_Waypoint))
        {
            var spawnLoc = sockets[0].WaypointSpawnModel!.Loc;
            item.TriggerlessSpawn = (
                new Vector3(spawnLoc.TX, spawnLoc.TY, spawnLoc.TZ),
                Quaternion.CreateFromRotationMatrix(new Matrix4x4(
                    spawnLoc.XX, spawnLoc.XY, spawnLoc.XZ, 0,
                    spawnLoc.YX, spawnLoc.YY, spawnLoc.YZ, 0,
                    spawnLoc.ZX, spawnLoc.ZY, spawnLoc.ZZ, 0,
                    0, 0, 0, 1)));
        }

        // Root container model that references every group as a child EntityRef.
        var rootModel = new NormalizedModel { Type = ModelType.Container };
        item.ModelPool[rootKey] = rootModel;

        var groupIndexToModelKey = new Dictionary<int, int>();
        var groupIndexToAnchorPosition = new Dictionary<int, Vector3>();
        var groupIndexToAnchorRotation = new Dictionary<int, Quaternion>();
        var groupIndexToEntityRef = new Dictionary<int, EntityRef>();
        var groupKeyToIndex = new Dictionary<string, int>();

        for (int i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            groupKeyToIndex[group.GroupKey] = i;

            var (anchorPos, anchorRot) = FbxMeshConverter.ComputeGroupAnchor(group);
            groupIndexToAnchorPosition[i] = anchorPos;
            groupIndexToAnchorRotation[i] = anchorRot;

            if(group.GameplayMainDir.HasValue)
            {
                Vector3 mainDir = group.GameplayMainDir.Value;
                var rotationAdjustedGameplayDir = Vector3.Transform(mainDir, Quaternion.Inverse(anchorRot));
                group.GameplayMainDir = rotationAdjustedGameplayDir;
            }

            var model = new NormalizedModel
            {
                Type = group.Type,
                LODDistances = group.LodDistances.ToArray(),
                WaypointType = group.WaypointType,
                WaypointNoRespawn = group.WaypointNoRespawn,
                TriggerGameplayId = group.TriggerGameplayId,
                GameplayMainDir = group.GameplayMainDir,
                VegetTreeModel = null
            };
            if(group.VegetTree is not null)
            {
                var vegetModelResult = FbxVegetTreeConverter.CreateModelTemplate(configIndex.VegetTreeConfigsByName[group.VegetTree], config.ItemConfig);
                if(vegetModelResult.IsFailure)
                    return ToolResult.Fail(vegetModelResult);
                model.VegetTreeModel = vegetModelResult.Value;
            }

            int modelKey = item.ModelPool.Count == 0 ? 0 : item.ModelPool.Keys.Max() + 1;
            item.ModelPool[modelKey] = model;
            groupIndexToModelKey[i] = modelKey;

            var entityRef = new EntityRef
            {
                ModelKey = modelKey,
                Position = anchorPos,
                Rotation = anchorRot,
                KinematicConstraint = group.KinematicConstraint,
                DynaObjectModelParams = group.DynaObjectModelParams,
            };

            if (group.WaypointSpawnModel is not null)
            {
                var spawnLoc = group.WaypointSpawnModel.SpawnModel.Loc;
                entityRef.WaypointSpawnPosition = new Vector3(spawnLoc.TX, spawnLoc.TY, spawnLoc.TZ);
                entityRef.WaypointSpawnRotation = Quaternion.CreateFromRotationMatrix(new Matrix4x4(
                    spawnLoc.XX, spawnLoc.XY, spawnLoc.XZ, 0,
                    spawnLoc.YX, spawnLoc.YY, spawnLoc.YZ, 0,
                    spawnLoc.ZX, spawnLoc.ZY, spawnLoc.ZZ, 0,
                    0, 0, 0, 1));
            }

            groupIndexToEntityRef[i] = entityRef;
            rootModel.Children.Add(entityRef);
        }

        // resolve relative moving parents now that all groups have model keys
        for (int i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            if (!string.IsNullOrEmpty(group.RelativeMovingParentGroupId))
            {
                for(int groupIdx = 0; groupIdx < groups.Count; groupIdx++)
                {
                    if(groups[groupIdx].OriginalGroupId == group.RelativeMovingParentGroupId)
                    {
                        var parentIndex = groupIdx;
                        groupIndexToEntityRef[i].RelativeMovingParentKey = groupIndexToModelKey[parentIndex];
                        break;
                    }
                }
            }
        }

        var meshResult = FbxMeshConverter.ExtractMeshes(scene, groups, materials, nodes, config, item,
            groupIndexToModelKey, groupIndexToAnchorPosition, groupIndexToAnchorRotation, reuseCache);
        if (meshResult.IsFailure)
            return ToolResult.Fail(meshResult);

        var lightResult = AssignLightsToGroups(item, lights, groups, groupIndexToModelKey, groupIndexToAnchorPosition, groupIndexToAnchorRotation);
        if (lightResult.IsFailure)
            return ToolResult.Fail(lightResult);

        SetAttachmentLocations(item, rootModel, config, variant);

        var fxResult = AddParticleFx(item, rootModel, scene, configIndex, variant);
        if (fxResult.IsFailure)
            return ToolResult.Fail(fxResult);

        // Variant with a single vegetree group: use the tree model directly as variant child, no container.
        if (variant is not null
            && groups.Count == 1
            && groups[0].VegetTree is not null
            && rootModel.Children.Count == 1)
        {
            int treeKey = groupIndexToModelKey[0];
            var treeModel = item.ModelPool[treeKey];
            item.ModelPool.Remove(treeKey);
            item.ModelPool[rootKey] = treeModel;
            return ToolResult.Success(treeModel, nameof(FbxGbxConverter));
        }

         return ToolResult.Success(rootModel, nameof(FbxGbxConverter));
    }

    ToolResult<None> ExtractAndGroupFbxData(
        ImportedScene scene,
        FbxGbxConversionInput config,
        ConfigIndex configIndex,
        string? variant,
        out List<NodeDefGroup> groups,
        out List<LightDef> lights,
        out List<SocketDef> sockets,
        out List<NodeDef> nodes,
        out List<MaterialDef> materials)
    {
        groups = [];
        lights = [];
        sockets = [];
        nodes = [];
        materials = [];

        var materialConverter = new FbxMaterialConverter(config.MaterialLibrary);
        var materialResults = materialConverter.ExtractMaterials(scene, configIndex);
        if (materialResults.IsFailure)
            return ToolResult.Fail(materialResults);
        materials = materialResults.Value;

        var allSceneNodes = scene.CollectNodes();

        var meshNodeResults = FbxMeshConverter.ExtractMeshNodes(scene, configIndex);
        if (meshNodeResults.IsFailure)
            return ToolResult.Fail(meshNodeResults);

        var socketResults = FbxMeshConverter.ExtractSockets(scene, configIndex);
        if (socketResults.IsFailure)
            return ToolResult.Fail(socketResults);
        if (socketResults.Value.Count > 1)
            return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.MultipleSocketsNotSupported);
        sockets = socketResults.Value;

        var lightResults = FbxLightConverter.ExtractLights(scene, configIndex);
        if (lightResults.IsFailure)
            return ToolResult.Fail(lightResults);
        lights = lightResults.Value.Where(l => IsInVariant(l.LightConfig.Variant, variant)).ToList();

        var variantNodes = meshNodeResults.Value.Where(n => IsInVariant(n.NodeConfig.Variant, variant)).ToList();
        nodes = FilterAndApplySpecialMeshItems(scene, variantNodes, materialResults.Value);

        var groupResults = FbxMeshConverter.GroupNodes(nodes, allSceneNodes, socketResults.Value, configIndex);
        if (groupResults.IsFailure)
            return ToolResult.Fail(groupResults);
        groups = groupResults.Value;

        return ToolResult.Success(nameof(FbxGbxConverter));

    }

    ToolResult<None> AssignLightsToGroups(
        NormalizedItem item,
        List<LightDef> lights,
        List<NodeDefGroup> groups,
        Dictionary<int, int> groupIndexToModelKey,
        Dictionary<int, Vector3> groupIndexToAnchorPosition,
        Dictionary<int, Quaternion> groupIndexToAnchorRotation)
    {
        if (lights.Count == 0)
            return ToolResult.Success(nameof(FbxGbxConverter));

        // Lights are stored in the Solid2Model of a static or moving mesh. Triggers and veget trees have no
        // place for them (a light in a trigger cluster ended up as a "collision source"), so if there is no
        // static or moving mesh group the item can't carry lights at all.
        int lightGroupIndex = groups.FindIndex(g => g.Type == ModelType.Static);
        if (lightGroupIndex < 0)
            lightGroupIndex = groups.FindIndex(g => g.Type == ModelType.Dynamic);
        if (lightGroupIndex < 0)
            return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.ItemCompiler.MissingVisibleMesh,
                $"Light(s) {string.Join(", ", lights.Select(l => $"'{l.LightConfig.Name}'"))} need a visible mesh, but the item only has trigger meshes. " +
                "Add a visible (non-trigger) mesh to the item or remove the lights.");

        var anchorPos = groupIndexToAnchorPosition[lightGroupIndex];
        var anchorRot = groupIndexToAnchorRotation[lightGroupIndex];
        var modelKey = groupIndexToModelKey[lightGroupIndex];
        var model = item.ModelPool[modelKey];

        var anchorInverseRotation = Quaternion.Inverse(anchorRot);
        foreach (var lightDef in lights)
        {
            int lightKey = item.LightPool.Count == 0 ? 0 : item.LightPool.Keys.Max() + 1;
            item.LightPool[lightKey] = lightDef.Light;

            var localPos = Vector3.Transform(lightDef.Position - anchorPos, anchorInverseRotation);
            var localRot = lightDef.Rotation * anchorRot;   

            model.Lights.Add(new LightRef
            {
                LightKey = lightKey,
                Position = localPos,
                Rotation = localRot,
            });
        }
        return ToolResult.Success(nameof(FbxGbxConverter));
    }

    void SetMetaData(NormalizedItem item, FbxGbxConversionInput config)
    {
        item.Icon = FbxIconLoader.LoadIcon(config);
        if (item.Icon is not null)
            IconBadgeRenderer.AddBadges(item.Icon, config.ItemConfig, config.MaterialLibrary);   // after the resize to 64px, so the pixel art stays sharp
        item.Name = !string.IsNullOrWhiteSpace(config.ItemConfig.Name) ? config.ItemConfig.Name! : "Unnamed Item";
        item.Description = !string.IsNullOrWhiteSpace(config.ItemConfig.Description) ? config.ItemConfig.Description! : "No Description";
        item.WaypointType = config.ItemConfig.Waypoint?.Type ?? GBX.NET.Engines.GameData.CGameItemModel.EWaypointType.None;

        if(config.ItemConfig.DisableAutoCreateSound.HasValue && config.ItemConfig.DisableAutoCreateSound.Value)
            item.ItemFlags |= CGameItemModel.EItemFlags.DisableAutoCreateSound;
    }
    CGameItemPlacementParam CreatePlacementParameters(FbxGbxConversionInput config)
    {
        return PlacementConfig.ToPlacementParam(config.ItemConfig.Placement);
    }

    void SetAttachmentLocations(NormalizedItem item, NormalizedModel containerModel, FbxGbxConversionInput config, string? variant)
    {
        var attachmentLocations = config.ItemConfig.CreateAttachmentLocations(variant);
        if (attachmentLocations.Count > 0)
        {
            var attachmentModel = new NormalizedModel { Type = ModelType.ItemAttachmentGroup };
            attachmentModel.AttachmentGroup = attachmentLocations;

            int modelKey = item.ModelPool.Count == 0 ? 0 : item.ModelPool.Keys.Max() + 1;
            item.ModelPool[modelKey] = attachmentModel;

            containerModel.Children.Add(new EntityRef()
            {
                ModelKey = modelKey,
                Position = Vector3.Zero,
                Rotation = Quaternion.Identity,
            });
        }
    }
    /// <summary>Adds one ParticleFx child per fx node, placed at the node's world transform. Nodes sharing an fx system share one model.</summary>
    ToolResult<None> AddParticleFx(NormalizedItem item, NormalizedModel containerModel, ImportedScene scene, ConfigIndex configIndex, string? variant)
    {
        var fxResult = FbxParticleFxConverter.ExtractParticleFx(scene, configIndex);
        if (fxResult.IsFailure)
            return ToolResult.Fail(fxResult);

        var modelKeyByFxSystem = new Dictionary<CPlugFxSystem, int>(ReferenceEqualityComparer.Instance);
        foreach (var fx in fxResult.Value.Where(f => IsInVariant(f.Config.Variant, variant)))
        {
            if (!modelKeyByFxSystem.TryGetValue(fx.FxSystem, out var modelKey))
            {
                modelKey = item.ModelPool.Count == 0 ? 0 : item.ModelPool.Keys.Max() + 1;
                item.ModelPool[modelKey] = new NormalizedModel { Type = ModelType.ParticleFx, FxSystem = fx.FxSystem };
                modelKeyByFxSystem[fx.FxSystem] = modelKey;
            }

            containerModel.Children.Add(new EntityRef
            {
                ModelKey = modelKey,
                Position = fx.Position,
                Rotation = fx.Rotation,
            });
        }
        return ToolResult.Success(nameof(FbxGbxConverter));
    }

    List<NodeDef> FilterAndApplySpecialMeshItems(ImportedScene scene, IEnumerable<NodeDef> nodes, List<MaterialDef> materials)
    {
        List<NodeDef> nodesWithMesh = new List<NodeDef>();

        foreach (var nodeDef in nodes)
        {
            if (nodeDef.NodeConfig.MeshFlags.HasMeshData())
            {
                // triggers need no material (the trigger surface ignores it), other nodes need at least one valid one
                if (nodeDef.NodeConfig.MeshFlags.IsTrigger() && nodeDef.Node.MeshIndices.Count > 0)
                    nodesWithMesh.Add(nodeDef);
                else if (nodeDef.Node.MeshIndices.Any(mi => materials[scene.Meshes[mi].MaterialIndex] is { IsPlaceholder: false }))
                    nodesWithMesh.Add(nodeDef);
            }
        }

        return nodesWithMesh;
    }

    void FixConfigScale(ItemConfig itemConfig)
    {
        if (itemConfig.Scale == 1)
            return;

        // propagation emitters belong to the tree mesh, which the importer always scales: no option
        foreach (var tree in itemConfig.VegetTrees)
        {
            for (int i = 0; i < tree.PropagationEmissionPositions.Length; ++i)
                tree.PropagationEmissionPositions[i] = Vector3.Multiply(tree.PropagationEmissionPositions[i], itemConfig.Scale);
            tree.PropagationEmissionSpawnRadius *= itemConfig.Scale;
        }

        if (itemConfig.ScaleOptions == null)
            return;
        var scale = itemConfig.Scale;
        var scaleOptions = itemConfig.ScaleOptions;

        if (scaleOptions.ScaleMagnets)
        {
            for (int i = 0; i < itemConfig.Placement?.MagnetPositions?.Count; i++)
                itemConfig.Placement.MagnetPositions[i] = Vector3.Multiply(itemConfig.Placement.MagnetPositions[i], scale);
        }
        if (scaleOptions.ScalePivots)
        {
            for (int i = 0; i < itemConfig.Placement?.PivotPositions?.Count; i++)
                itemConfig.Placement.PivotPositions[i] = Vector3.Multiply(itemConfig.Placement.PivotPositions[i], scale);
        }
        if (scaleOptions.ScaleAnimationDistance)
        {
            foreach(var mg in itemConfig.MovingGroups)
            {
                if (mg.KinematicMovement is null)
                    continue;
                mg.KinematicMovement.TransMin = mg.KinematicMovement.TransMin * scale;
                mg.KinematicMovement.TransMax = mg.KinematicMovement.TransMax * scale;
            }
        }
        if (scaleOptions.ScaleAnimationTime)
        {
            foreach (var mg in itemConfig.MovingGroups)
            {
                if (mg.KinematicMovement is null)
                    continue;
                foreach(var anim in mg.KinematicMovement.TranslationAnims)
                {
                    anim.Duration = (uint)(anim.Duration * scale);
                }
                foreach (var anim in mg.KinematicMovement.RotationAnims)
                {
                    anim.Duration = (uint)(anim.Duration * scale);
                }
                if (mg.KinematicMovement.MovingTexture is null)
                    continue;
                foreach(var t in mg.KinematicMovement.MovingTexture.TextureAnims)
                {
                    t.Duration = (uint)(t.Duration * scale);
                }
            }
        }
        if (scaleOptions.ScaleLightRadius)
        {
            foreach (var light in itemConfig.Lights)
            {
                light.Distance = light.Distance * scale;
            }
        }
        if (scaleOptions.ScaleLightmapSizeOverrides)
        {
           foreach(var mesh in itemConfig.Meshes)
           {
                if(mesh.LightmapSize.HasValue)
                    mesh.LightmapSize = mesh.LightmapSize * scale;
           }
        }

    }

    ToolResult<None> ResolveInstances(ImportedScene scene, ConfigIndex configIndex)
    {
        ItemConfig itemConfig = configIndex.ItemConfig;

        void FlattenNestedInstanceCollections(InstanceConfig instanceConfig, List<string> meshes, List<string> lights, List<string> particleFx)
        {
            if (!configIndex.InstanceCollectionConfigsByName.TryGetValue(instanceConfig.Collection, out var instanceCollection))
                return;

            meshes.AddRange(instanceCollection.Meshes);
            lights.AddRange(instanceCollection.Lights);
            particleFx.AddRange(instanceCollection.ParticleFx);
            foreach (var nestedInstanceName in instanceCollection.Instances)
            {
                var nestedInstance = configIndex.InstanceConfigsByName[nestedInstanceName];
                FlattenNestedInstanceCollections(nestedInstance, meshes, lights, particleFx);
            }
        }

        ToolResult<None> Visit(ImportedNode node)
        {
            if (configIndex.InstanceConfigsByName.TryGetValue(node.Name, out var instanceDef))
            {
                if (!configIndex.InstanceCollectionConfigsByName.TryGetValue(instanceDef.Collection, out var instanceCollection))
                    return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.MissingInstanceCollection);

                List<string> flatMeshes = new List<string>();
                List<string> flatLights = new List<string>();
                List<string> flatParticleFx = new List<string>();
                FlattenNestedInstanceCollections(instanceDef, flatMeshes, flatLights, flatParticleFx);

                // fx entities are placed on the root container at world positions, so they would not follow the
                // moving group. Fail instead of silently producing a static fx.
                if (flatParticleFx.Count > 0 && !string.IsNullOrEmpty(instanceDef.MovingGroup))
                    return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.ParticleFxInMovingGroup,
                        $"Instance '{instanceDef.Name}' has moving group '{instanceDef.MovingGroup}' but its collection contains particle fx ({string.Join(", ", flatParticleFx)}). Particle fx in moving groups are not supported.");

                foreach (var meshName in flatMeshes)
                {
                    var meshNode = node.Children.FirstOrDefault(n => n.Name.StartsWith($"{instanceDef.Name}|{meshName}|"));
                    if (meshNode is null)
                        continue; // should not happen
                    if (!configIndex.MeshConfigsByName.TryGetValue(meshName, out var templateConfig))
                        return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.MissingMeshConfig);
                    var newConfig = templateConfig.Clone();
                    newConfig.Name = meshNode.Name;
                    configIndex.OriginalNodes[newConfig.Name] = templateConfig.Name;
                    // TODO: overrides
                    newConfig.Lods = instanceDef.Lods;
                    newConfig.Group = instanceDef.Name;
                    if (!string.IsNullOrEmpty(instanceDef.Variant))
                        newConfig.Variant = instanceDef.Variant;
                    if(!string.IsNullOrEmpty(instanceDef.MovingGroup))
                        newConfig.MovingGroup = instanceDef.MovingGroup;
                    if(!string.IsNullOrEmpty(newConfig.MovingGroup))
                        newConfig.MeshFlags |= MeshFlags.Moving;

                    configIndex.MeshConfigsByName.Add(newConfig.Name, newConfig);
                }
                foreach (var lightName in flatLights)
                {
                    var lightNode = node.Children.FirstOrDefault(n => n.Name.StartsWith($"{instanceDef.Name}|{lightName}|"));
                    if (lightNode is null)
                        continue; // should not happen
                    if (!configIndex.LightConfigsByName.TryGetValue(lightName, out var templateConfig))
                        return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.MissingLightConfig);
                    var newConfig = templateConfig.Clone();
                    newConfig.Name = lightNode.Name;
                    configIndex.OriginalNodes[newConfig.Name] = templateConfig.Name;
                    // TODO: overrides
                    if (!string.IsNullOrEmpty(instanceDef.Variant))
                        newConfig.Variant = instanceDef.Variant;
                    configIndex.LightConfigsByName.Add(newConfig.Name, newConfig);
                }
                foreach (var fxName in flatParticleFx)
                {
                    var fxNode = node.Children.FirstOrDefault(n => n.Name.StartsWith($"{instanceDef.Name}|{fxName}|"));
                    if (fxNode is null)
                        continue; // should not happen
                    if (!configIndex.ParticleFxConfigsByName.TryGetValue(fxName, out var templateConfig))
                        return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.MissingParticleFxConfig, fxName);
                    var newConfig = templateConfig.Clone();
                    newConfig.Name = fxNode.Name;
                    // OriginalNodes also makes the clone load through the template's cached fx system (see GetOrLoadFxSystem)
                    configIndex.OriginalNodes[newConfig.Name] = templateConfig.Name;
                    if (!string.IsNullOrEmpty(instanceDef.Variant))
                        newConfig.Variant = instanceDef.Variant;
                    configIndex.ParticleFxConfigsByName.Add(newConfig.Name, newConfig);
                }

            }
            foreach (var child in node.Children)
            {
                var res = Visit(child);
                if (res.IsFailure)
                    return res;
            }

            return ToolResult.Success(nameof(FbxGbxConverter));
        }
        return Visit(scene.RootNode);
    }

    public ToolResult<FbxGbxPlanReport> PlanConversion(FbxGbxConversionInput conversionInput, CompileOptions? compileOptions = null)
    {
        var configIndex = ConfigIndex.FromItemConfig(conversionInput.ItemConfig);
        var sceneResult = ImportScene(conversionInput, configIndex);
        if (sceneResult.IsFailure)
            return ToolResult.Fail(sceneResult);
        var scene = sceneResult.Value;

        FbxGbxPlanGroup[] PlanGroups(string? variant, out ToolResult<None>? failure)
        {
            failure = null;
            var res = ExtractAndGroupFbxData(scene, conversionInput, configIndex, variant,
                  out var groups,
                  out _,
                  out _,
                  out _,
                  out _);
            if (res.IsFailure)
            {
                failure = res;
                return [];
            }

            return groups.Select(g => new FbxGbxPlanGroup(
                    g.GroupKey,
                    g.Type.ToString(),
                    PlannedLightmapSize(g),
                    g.LodDistances.ToArray(),
                    g.Nodes.Select(a => new FbxGbxPlanNode(
                        a.NodeDef.Node.Name,
                        configIndex.OriginalNodes.TryGetValue(a.NodeDef.Node.Name, out var originalName) ? originalName : null,
                        a.LodIndices.ToArray())).ToArray()
                )).ToArray();
        }

        var variants = conversionInput.ItemConfig.Variants;
        var variantNames = variants.Count == 0 ? new List<string?> { null } : variants.Select(v => (string?)v.Name).ToList();

        var allGroups = new List<FbxGbxPlanGroup>();
        var seen = new HashSet<string>();
        foreach (var variantName in variantNames)
        {
            var groups = PlanGroups(variantName, out var failure);
            if (failure is not null)
                return ToolResult.Fail(failure);

            // groups shared between variants (identical key and content) are listed once
            foreach (var group in groups)
            {
                var signature = $"{group.Key}|{group.Type}|{string.Join(",", group.LodDistances)}|{string.Join(";", group.Nodes.Select(n => $"{n.Name}:{string.Join(",", n.LodIndices)}"))}";
                if (seen.Add(signature))
                    allGroups.Add(group);
            }
        }

        return ToolResult.Success(new FbxGbxPlanReport(1, allGroups.ToArray()), nameof(FbxGbxConverter));
    }

    float? PlannedLightmapSize(NodeDefGroup group)
    {
        float? lightmapSize = null;
        foreach (var node in group.Nodes)
        {
            if(node.NodeDef.NodeConfig.LightmapSize.HasValue)
            {
                if (lightmapSize.HasValue)
                    lightmapSize = Math.Max(lightmapSize.Value, node.NodeDef.NodeConfig.LightmapSize.Value);
                else
                    lightmapSize = node.NodeDef.NodeConfig.LightmapSize.Value;
            }
        }
        return lightmapSize;
    }
}
