using GBX.NET;
using GBX.NET.Components;
using GBX.NET.Engines.GameData;
using GBX.NET.Engines.Meta;
using GBX.NET.Engines.MetaNotPersistent;
using GBX.NET.Engines.MwFoundations;
using GBX.NET.Engines.Plug;
using GBX.NET.Inputs;
using System.ComponentModel;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Runtime.InteropServices;
using TM_GenericMapping.Common;
using TM_GenericMapping.Items.FbxGbxConversion;
using TM_GenericMapping.Items.SharedParts;
using TM_GenericMapping.Messaging;
using TM_GenericMapping.Templating;
using static GBX.NET.Engines.GameData.CGameItemModel;
using static GBX.NET.Engines.Meta.CPlugVegetTreeModel;
using static GBX.NET.Engines.MwFoundations.MwStack;
using static GBX.NET.Engines.Plug.CPlugCrystal;
using static GBX.NET.Engines.Plug.CPlugPrefab;
using static GBX.NET.Engines.Plug.CPlugSkel;
using static GBX.NET.Engines.Plug.CPlugSolid2Model;
using static GBX.NET.Engines.Plug.CPlugSurface;
using static GBX.NET.Engines.Plug.CPlugSurface.Mesh;
using static GBX.NET.Engines.Plug.CPlugVehicleVisModelShared;
using static GBX.NET.Engines.Plug.CPlugVertexStream;

namespace TM_GenericMapping.Items.MeshCompilation;

public enum ItemModel { Prefab, MeshModeler }

[Flags]
public enum ItemCompilerOptimization
{
    None = 0,

    PreferNadeoImporterStructure = 1 << 0,

    /// <summary>
    /// if PreferNadeoImporterStructure is enabled, allow mergin of multiple static and trigger parts into one to allow mesh collision.
    /// Might increase file-size if there are reuses parts.
    /// </summary>
    AllowMerging = 1 << 1,

    /// <summary>
    /// Prevents sharing of mesh/object/shape instances.
    /// </summary>
    ProhibitInstanceSharing = 1 << 2,
}

public struct CompileOptions()
{
    public ItemModel Target { get; init; } = ItemModel.Prefab;
    public ItemCompilerOptimization Optimization { get; init; } = ItemCompilerOptimization.PreferNadeoImporterStructure;
}
public struct ItemCompilerSettings
{
    /// <summary>Author of every item this compiler builds. Empty = <see cref="NormalizedItem.Author"/>.</summary>
    public string? Author;
    /// <summary>Tool that builds the items, with its version ("Blendermania 4.6.0"): part of their mark (<see cref="ItemMark"/>).</summary>
    public string? Generator;
};
public class ItemCompiler
{
    internal class PendingConstraint
    {
        public required NPlugDyna_SKinematicConstraint Constraint { get; init; }
        public Guid? ParentCluster { get; init; }
    }
    internal class PendingWaypoint
    {
        public Vector3? SpawnPosition { get; init; }
        public Quaternion? SpawnRotation { get; init; }
    }
    internal class CompileContext
    {
        public NodeRefTable nodeRefTable = new();

        public List<Guid> BuildDynaObjectClusters { get; } = new(); // includes also copied
        public Dictionary<CPlugDynaObjectModel, PendingConstraint> PendingConstraints { get; } = new();
        // cluster of every dyna ent (by reference): constraint indices count dynas in the prefab's own order, so the
        // parent of a relative moving group must be looked up there, not in build order
        public Dictionary<EntRef, Guid> DynaEntClusters { get; } = new(ReferenceEqualityComparer.Instance);
        public Dictionary<NPlugTrigger_SWaypoint, PendingWaypoint> PendingWaypoints { get; } = new();

        public Dictionary<string, CMwNod> LoadedAssetsByPath { get; } = new();
        public GbxRefTable RefTable { get; private set; } = new();
        public Dictionary<Guid, RefBase> GuidToRef { get; private set; } = new();
        public CompileOptions CompileOptions { get; set; }
        public void Reset()
        {
            nodeRefTable.Clear();
            PendingConstraints.Clear();
            PendingWaypoints.Clear();
            DynaEntClusters.Clear();
            GuidToRef.Clear();
            BuildDynaObjectClusters.Clear();
            CompileOptions = new();
            LoadedAssetsByPath.Clear();
            RefTable = new();
        }
        public void Rebuild(NormalizedItem item, CompileOptions compileOptions)
        {
            Reset();
            CompileOptions = compileOptions;
            GuidToRef = item.ModelPool.SelectMany(m => m.Value.Meshes.OfType<RefBase>().Concat(m.Value.Shapes).Concat(m.Value.Lights))
                .ToDictionary(i => i.Id, i => i);
        }
    }




    CompileContext compileContext;
    ItemCompilerSettings _settings;
    readonly string _markText;
    const string DefaultAuthor = "TM_CSharpMapping";
    ItemLightConverter _lightConverter = new();

    public ItemCompiler() : this(new()) { }
    public ItemCompiler(ItemCompilerSettings settings)
    {
        _settings = settings;
        _markText = ItemMark.CreateText(settings.Generator);
        compileContext = new();
        _lightConverter = new ItemLightConverter();
    }

    public ToolResult<CGameItemModel> Compile(NormalizedItem item) => Compile(item, BuildSettings.DefaultFromItem(item));
    public ToolResult<CGameItemModel> Compile(NormalizedItem item, BuildSettings buildSettings) => Compile(item, buildSettings, new());
    public ToolResult<CGameItemModel> Compile(NormalizedItem item, BuildSettings buildSettings, CompileOptions compileOptions)
    {
        switch (compileOptions.Target)
        {
            case ItemModel.Prefab:
                return CompilePrefabItem(item, buildSettings, compileOptions);
            case ItemModel.MeshModeler:
                return CompileMeshModelerItem(item, buildSettings, compileOptions);
            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    public ToolResult<CGameItemModel> CompilePrefabItem(NormalizedItem item, BuildSettings buildSettings, CompileOptions compileOptions)
    {
        compileContext.Rebuild(item, compileOptions);

        var rootKey = item.ModelPool.First(kv => ReferenceEquals(kv.Value, item.Model)).Key;
        var rootEntResult = BuildEntity(item, new EntityRef { Id = Guid.Empty, ModelKey = rootKey }, buildSettings, out _);

        if (rootEntResult.IsFailure)
            return ToolResult.Fail(rootEntResult);

        CGameItemModel itemTemplate = null!;
        if (compileOptions.Optimization.HasFlag(ItemCompilerOptimization.PreferNadeoImporterStructure) &&
            CanConvertToCommonEntityModel(item, buildSettings, compileOptions))
        {
            var itemTemplateResult = ConvertToCommonEntityModel(item, (CPlugPrefab)rootEntResult.Value, buildSettings);
            if(itemTemplateResult.IsFailure)
                return ToolResult.Fail(itemTemplateResult);
            itemTemplate = itemTemplateResult.Value;
        }
        else
        {
            if (ItemExtensions.Traverse<CPlugStaticObjectModel>(rootEntResult.Value).Any(so => so.References.Mesh.Descriptor is null && so.Mesh is null))
                return ToolResult.Fail(nameof(ItemCompiler), ErrorCodes.ItemCompiler.MissingVisibleMesh); // return error here because common entitymodel allows this

            itemTemplate = CreateItemTemplate().Value;


            itemTemplate.EntityModel = rootEntResult.Value;

            FinalizeKinematicConstraints(itemTemplate);
            FinalizeWaypoints(itemTemplate, item);
            FinalizePodium(itemTemplate, item);
        }

        FillItemData(itemTemplate, item, buildSettings);

        return ToolResult.Success(itemTemplate, nameof(ItemCompiler));
    }
    /// <summary>
    /// Shared part: everything merged into one static object in part space (origin = the part's origin), visual mesh
    /// and collision shape kept apart (no mesh collision: a moving use needs a shape). The caller writes its nodes to
    /// files. Only static content is allowed; the part conversion checks the config before.
    /// </summary>
    public ToolResult<CPlugStaticObjectModel> CompileSharedPart(NormalizedItem item, BuildSettings buildSettings, CompileOptions compileOptions)
    {
        compileContext.Rebuild(item, compileOptions);

        var rootKey = item.ModelPool.First(kv => ReferenceEquals(kv.Value, item.Model)).Key;
        var rootResult = BuildEntity(item, new EntityRef { Id = Guid.Empty, ModelKey = rootKey }, buildSettings, out _);
        if (rootResult.IsFailure)
            return ToolResult.Fail(rootResult);

        var entities = rootResult.Value is CPlugPrefab prefab
            ? ExtractEntities(prefab, Vector3.Zero, Quaternion.Identity).ToList()
            : [(Vector3.Zero, Quaternion.Identity, new EntRef { Model = rootResult.Value })];

        var part = GbxTemplateLibrary.CreateStaticObjectModelTemplate().Value;
        part.IsMeshCollidable = false;
        part.Mesh = null;
        part.Shape = null;
        foreach (var (position, rotation, ent) in entities)
        {
            if (ent.Model is not CPlugStaticObjectModel staticObject)
                return ToolResult.Fail(nameof(ItemCompiler), ErrorCodes.ItemCompiler.SharedPartNotSupported,
                    $"A shared part can only contain static meshes, found a {ent.Model?.GetType().Name ?? "empty entity"}.");
            var mergeResult = TransformAndMergeStaticObject(part, staticObject, position, rotation);
            if (mergeResult.IsFailure)
                return ToolResult.Fail(mergeResult);
        }

        if (part.Mesh is null)
            return ToolResult.Fail(nameof(ItemCompiler), ErrorCodes.ItemCompiler.MissingVisibleMesh, "A shared part needs at least one visible mesh.");
        if (part.Mesh.CustomMaterials?.Length > 0)
            part.Mesh.Materials = null;   // same as the common entity model merge

        return ToolResult.Success(part, nameof(ItemCompiler));
    }

    public ToolResult<CGameItemModel> CompileMeshModelerItem(NormalizedItem item, BuildSettings buildSettings, CompileOptions compileOptions)
    {
        if (item.ModelPool.Values.Any(m => m.Type == ModelType.ExternalPart))
            return ToolResult.Fail<CGameItemModel>(nameof(ItemCompiler), ErrorCodes.ItemCompiler.SharedPartNotSupported,
                "Mesh modeler items can't reference shared parts: export the item as a prefab item, or don't share its instances.");
        compileContext.Rebuild(item, compileOptions);


        var rootKey = item.ModelPool.First(kv => ReferenceEquals(kv.Value, item.Model)).Key;
        var rootCrystal = BuildCrystal(item, new EntityRef { Id = Guid.Empty, ModelKey = rootKey }, buildSettings);

        var itemTemplate = GbxTemplateLibrary.CreateCommonItemEntityModelEditionItemTemplate().Value;
        (itemTemplate.EntityModelEdition as CGameCommonItemEntityModelEdition)!.MeshCrystal = rootCrystal;

        FillItemData(itemTemplate, item, buildSettings);

        return ToolResult.Success(itemTemplate, nameof(ItemCompiler));
    }


    GbxTemplate<CGameItemModel> CreateItemTemplate() 
    {;
        var itemTemplate = GbxTemplateLibrary.CreateMovingItemTemplate();
        //itemTemplate.Value.GetChunk<CGameItemModel.Chunk2E00201F>().U08 = 1;
        //itemTemplate.Value.GetChunk<CGameItemModel.Chunk2E002020>().U03 = false;
        return itemTemplate;
    }
    private ToolResult<CMwNod> BuildEntity(NormalizedItem item, EntityRefBase entity, BuildSettings settings, out SMetaPtr? modelParams)
    {
        var model = item.ModelPool[entity.ModelKey];
        modelParams = null;

        if (model.Type == ModelType.ExternalPart)
            return BuildExternalPart(model, settings.EntityClusterAssignments[entity.Id], settings, out modelParams);

        if (model.Type is ModelType.Container or ModelType.Variant_List)
        {
            var contentKey = ComputeContentKey(item, entity.ModelKey, entity.Id, settings);
            if (!compileContext.CompileOptions.Optimization.HasFlag(ItemCompilerOptimization.ProhibitInstanceSharing) &&
                compileContext.nodeRefTable.TryGetNode<CMwNod>(contentKey, out var cached))
                return ToolResult.Success(cached, nameof(ItemCompiler));

            ToolResult<CMwNod> builtResult;
            if (model.Type == ModelType.Container)
                builtResult = BuildPrefab(item, model.Children, settings, out modelParams).Cast<CMwNod>();

            else
                builtResult = BuildVariantList(item, model.Variants, settings).Cast<CMwNod>();

            if (builtResult.IsFailure)
                return ToolResult.Fail(builtResult);

            compileContext.nodeRefTable.Register(contentKey, builtResult.Value);
            return ToolResult.Success(builtResult.Value, nameof(ItemCompiler));
        }

        // leaf: dedup happens per-cluster inside BuildLeaf/BuildCluster, no outer registration needed here
        return BuildLeaf(item, model, settings, out modelParams);
    }

    /// <summary>
    /// Instance of a shared part: a static object (no movement) or a dyna object (moving group) whose mesh and shapes
    /// are references to the part files. Static wrappers of the same files are shared; every moving one is its own
    /// node because it carries its own kinematic constraint.
    /// </summary>
    ToolResult<CMwNod> BuildExternalPart(NormalizedModel model, Guid clusterKey, BuildSettings settings, out SMetaPtr? modelParams)
    {
        modelParams = null;
        var cluster = settings.Clusters[clusterKey];

        string? meshFile = null, shapeFile = null;
        foreach (var file in model.PartFiles)
        {
            var nodeClass = ExternalizableNodes.ClassOfFile(file);
            if (nodeClass == typeof(CPlugSolid2Model) && meshFile is null)
                meshFile = file;
            else if (nodeClass == typeof(CPlugSurface) && shapeFile is null)
                shapeFile = file;
            else
                return ToolResult.Fail<CMwNod>(nameof(ItemCompiler), ErrorCodes.ItemCompiler.SharedPartFile,
                    $"Shared part file '{file}' ({nodeClass?.Name ?? "not a readable Gbx file"}) has no place in a static or moving object.");
        }
        if (meshFile is null)
            return ToolResult.Fail<CMwNod>(nameof(ItemCompiler), ErrorCodes.ItemCompiler.SharedPartFile,
                $"Shared part {string.Join(", ", model.PartFiles.Select(Path.GetFileName))} has no mesh file. Export the part again.");

        if (cluster.KinematicConstraint is null)
        {
            var key = "ExternalPart|" + string.Join("|", model.PartFiles);
            if (!compileContext.CompileOptions.Optimization.HasFlag(ItemCompilerOptimization.ProhibitInstanceSharing) &&
                compileContext.nodeRefTable.TryGetNode<CPlugStaticObjectModel>(key, out var cached))
                return ToolResult.Success<CMwNod>(cached, nameof(ItemCompiler));

            var staticObject = GbxTemplateLibrary.CreateStaticObjectModelTemplate().Value;
            staticObject.IsMeshCollidable = false;
            staticObject.Mesh = null;
            staticObject.Shape = null;
            staticObject.References.Mesh.Descriptor = NodeRefUtils.CreateFile(meshFile);
            if (shapeFile is not null)
                staticObject.References.Shape.Descriptor = NodeRefUtils.CreateFile(shapeFile);
            compileContext.nodeRefTable.Register(key, staticObject);
            return ToolResult.Success<CMwNod>(staticObject, nameof(ItemCompiler));
        }

        if (shapeFile is null)
            return ToolResult.Fail<CMwNod>(nameof(ItemCompiler), ErrorCodes.ItemCompiler.MissingDynaCollisionShape,
                $"Shared part {Path.GetFileName(meshFile)} is used in a moving group but has no collision shape file.");

        modelParams = cluster.DynaObjectModelParams ?? DefaultDynaObjectModelParams();
        var dyna = GbxTemplateLibrary.CreateDynaObjectModelTemplate().Value;
        dyna.Mesh = null;
        dyna.DynaShape = null;
        dyna.StaticShape = null;
        dyna.References.Mesh.Descriptor = NodeRefUtils.CreateFile(meshFile);
        var shapeReference = NodeRefUtils.CreateFile(shapeFile);   // one ref table entry for both slots
        dyna.References.DynaShape.Descriptor = shapeReference;
        dyna.References.StaticShape.Descriptor = shapeReference;

        // same bookkeeping as a built dyna cluster (FinalizeKinematicConstraints adds the constraint ent)
        compileContext.BuildDynaObjectClusters.Add(clusterKey);
        compileContext.PendingConstraints.Add(dyna, new PendingConstraint
        {
            Constraint = cluster.KinematicConstraint,
            ParentCluster = cluster.RelativeMovingParentCluster,
        });
        return ToolResult.Success<CMwNod>(dyna, nameof(ItemCompiler));
    }

    static NPlugDynaObjectModel_SInstanceParams DefaultDynaObjectModelParams() => new()
    {
        Version = 2,
        CastStaticShadow = true,
        IsKinematic = true,
        PeriodSc = 1,
        PeriodScMax = 1,
        Phase01 = -1,
        Phase01Max = -1,
        TextureId = 0,
    };

    ToolResult<CPlugPrefab> BuildPrefab(NormalizedItem item, List<EntityRef> children, BuildSettings settings, out SMetaPtr? modelParams)
    {
        modelParams = null;
        List<EntRef> ents = [];
        foreach (var child in children)
        {
            var modelResult = BuildEntity(item, child, settings, out var childModelParams);
            if (modelResult.IsFailure)
                return ToolResult.Fail(modelResult);

            var entRef = GbxItemUtils.CreateEntRef();
            entRef.Position = child.Position;
            entRef.Rotation = child.Rotation;
            entRef.Model = modelResult.Value;
            entRef.Params = childModelParams;
            if (entRef.Model is CPlugDynaObjectModel && settings.EntityClusterAssignments.TryGetValue(child.Id, out var clusterKey))
                compileContext.DynaEntClusters[entRef] = clusterKey;

            ents.Add(entRef);
        }

        var prefab = GbxItemUtils.CreateCPlugPrefab();
        prefab.Ents = ents.ToArray();
        return ToolResult.Success(prefab, nameof(ItemCompiler));
    }
    ToolResult<NPlugItem_SVariantList> BuildVariantList(NormalizedItem item, List<NormalizedVariant> variants, BuildSettings settings)
    {
        List<NPlugItem_SVariant> builtVariants = [];
        foreach (var v in variants)
        {
            var variant = GbxItemUtils.CreateVariant();
            variant.Tags = [.. v.Tags];
            variant.HiddenInManualCycle = v.HiddenInManualCycle;
            var entityResult = BuildEntity(item, v, settings, out _);
            if (entityResult.IsFailure)
                return ToolResult.Fail(entityResult);
            variant.EntityModel = entityResult.Value;
            builtVariants.Add(variant);
        }
        var variantList = GbxItemUtils.CreateVariantList();
        variantList.Variants = builtVariants.ToArray();
        return ToolResult.Success(variantList, nameof(ItemCompiler));
    }

    ToolResult<CMwNod> BuildLeaf(NormalizedItem item, NormalizedModel model, BuildSettings settings, out SMetaPtr? modelParams)
    {
        modelParams = null;

        var instanceIds = model.Meshes.Select(m => m.Id)
            .Concat(model.Shapes.Select(s => s.Id))
            .Concat(model.Lights.Select(l => l.Id));

        var instances = instanceIds
            .Select(id => (Id: id, Settings: settings.Instances[id]))
            .Where(i => i.Settings.Enabled)
            .ToList();

        var byCluster = instances.GroupBy(i => i.Settings.ClusterKey).ToList();

        if (byCluster.Count == 0)
        {
            switch (model.Type)
            {
                case ModelType.ItemAttachmentPoint:
                    return GetOrCreateItemAttachmentPoint(item, model, settings, out modelParams).Cast<CMwNod>();
                case ModelType.ItemAttachmentGroup:
                    return GetOrCreateItemAttachmentGroup(item, model, settings, out modelParams).Cast<CMwNod>();
                case ModelType.ParticleFx:
                    // FxSystem nodes are not normalized, reuse the node as-is. Ent params stay null (same as Nadeo prefabs).
                    if (model.FxSystem is null)
                        return ToolResult.Fail<CMwNod>(nameof(ItemCompiler), ErrorCodes.ItemCompiler.MissingFxSystem);
                    return ToolResult.Success<CMwNod>(model.FxSystem, nameof(ItemCompiler));
                case ModelType.PlacementPatch:
                    if (model.PlacementPatch is null)
                        return ToolResult.Fail<CMwNod>(nameof(ItemCompiler), ErrorCodes.ItemCompiler.MissingFxSystem);
                    return ToolResult.Success<CMwNod>(model.PlacementPatch, nameof(ItemCompiler));
                default:
                    return ToolResult.Success<CMwNod>(GbxItemUtils.CreateCPlugPrefab(), nameof(ItemCompiler)); // empty container, nothing enabled
            }
        }

        if (byCluster.Count == 1)
            return BuildCluster(item, byCluster[0].Key, byCluster[0].ToList(), settings.Clusters[byCluster[0].Key], settings, out modelParams);

        List<EntRef> ents = [];
        foreach (var g in byCluster)
        {
            var entRef = GbxItemUtils.CreateEntRef();
            entRef.Position = Vector3.Zero;
            entRef.Rotation = Quaternion.Identity;
            var clusterResult = BuildCluster(item, g.Key, g.ToList(), settings.Clusters[g.Key], settings, out var childModelParams);
            if (clusterResult.IsFailure)
                return ToolResult.Fail(clusterResult);
            entRef.Model = clusterResult.Value;
            entRef.Params = childModelParams;
            ents.Add(entRef);
        }

        var prefab = GbxItemUtils.CreateCPlugPrefab();
        prefab.Ents = ents.ToArray();
        return ToolResult.Success<CMwNod>(prefab, nameof(ItemCompiler));
    }

    private ToolResult<CMwNod> BuildCluster(
        NormalizedItem item,
        Guid clusterKey,
        List<(Guid Id, InstanceSettings Instance)> instances,
        ClusterSettings cluster,
        BuildSettings settings,
        out SMetaPtr? modelParams)
    {
        modelParams = null;
        switch (cluster.Type)
        {
            case ModelType.Dynamic:
                {
                    modelParams = cluster.DynaObjectModelParams ?? DefaultDynaObjectModelParams();
                    return GetOrCreateDynaObjectModel(item, clusterKey, instances, cluster, settings).Cast<CMwNod>();
                }
            case ModelType.Trigger_Waypoint:
                return GetOrCreateTriggerWaypoint(item, clusterKey, instances, cluster, settings).Cast<CMwNod>();
            case ModelType.Trigger_Special:
                return GetOrCreateTriggerSpecial(item, clusterKey, instances, cluster, settings).Cast<CMwNod>();
            case ModelType.VegetTreeModel:
                return GetOrCreateVegetTreeModel(item, clusterKey, instances, cluster, settings).Cast<CMwNod>();
            default:
                return GetOrCreateStaticObjectModel(item, clusterKey, instances, cluster, settings).Cast<CMwNod>();
        }

    }

    ToolResult<CPlugStaticObjectModel> GetOrCreateStaticObjectModel(NormalizedItem item, Guid clusterKey, List<(Guid Id, InstanceSettings Instance)> instances, ClusterSettings cluster, BuildSettings buildSettings)
    {
        var key = ComputeClusterContentKey(clusterKey, instances, cluster, buildSettings);

        if (!compileContext.CompileOptions.Optimization.HasFlag(ItemCompilerOptimization.ProhibitInstanceSharing) && 
            compileContext.nodeRefTable.TryGetNode<CPlugStaticObjectModel>(key, out var cached))
            return ToolResult.Success(cached, nameof(ItemCompiler));

        // build
        var staticObjectResult = CreateStaticObjectModel(item, instances, cluster, key, buildSettings);
        if (staticObjectResult.IsFailure)
            return ToolResult.Fail(staticObjectResult);
        var staticObject = staticObjectResult.Value;

        // register
        compileContext.nodeRefTable.Register(key, staticObject);


        return ToolResult.Success(staticObject, nameof(ItemCompiler));

    }
    ToolResult<CPlugStaticObjectModel> CreateStaticObjectModel(NormalizedItem item, List<(Guid Id, InstanceSettings Instance)> instances, ClusterSettings cluster, string clusterKey, BuildSettings buildSettings)
    {
        var staticObject = GbxTemplateLibrary.CreateStaticObjectModelTemplate().Value;

        staticObject.IsMeshCollidable = false;

        var meshInstances = instances
            .Where(i => i.Instance.Visible || i.Instance.Kind == RefKind.Light)
            .ToList();

        staticObject.Mesh = null;
        if (meshInstances.Any(i => i.Instance.Visible))
        {
            var solidResult = GetOrCreateSolid2Model(item, meshInstances, cluster, buildSettings);
            if (solidResult.IsFailure)
                return ToolResult.Fail(solidResult);
            var solid = solidResult.Value;

            staticObject.Mesh = solid;
        }
        else if (meshInstances.Any(i => i.Instance.Kind == RefKind.Light))
            return ToolResult.Fail(nameof(ItemCompiler), ErrorCodes.ItemCompiler.MissingVisibleMesh); // lights but no visible mesh => error

        var collidable = instances.Where(i => i.Instance.Collidable).ToList();
        var staticCollidableInstances = collidable.Where(i => ResolveDestination(item, i, ShapeRole.Static) == ShapeRole.Static).ToList();

        var surface = GetOrCreateSurface(item, staticCollidableInstances, gameplayId: LegacyGameplayId.None, gameplayMainDir: cluster.GameplayMainDir.HasValue ? cluster.GameplayMainDir.Value : new Vector3(0, 0, 1), trigger: false, buildSettings);
        staticObject.Shape = surface;

        return ToolResult.Success(staticObject, nameof(ItemCompiler));
    }


    ToolResult<CPlugDynaObjectModel> GetOrCreateDynaObjectModel(NormalizedItem item, Guid clusterKey, List<(Guid Id, InstanceSettings Instance)> instances, ClusterSettings cluster, BuildSettings buildSettings)
    {
        var key = ComputeClusterContentKey(clusterKey, instances, cluster, buildSettings);

        if (!compileContext.CompileOptions.Optimization.HasFlag(ItemCompilerOptimization.ProhibitInstanceSharing) &&
            compileContext.nodeRefTable.TryGetNode<CPlugDynaObjectModel>(key, out var cached))
        {
            compileContext.BuildDynaObjectClusters.Add(clusterKey);
            return ToolResult.Success(cached, nameof(ItemCompiler));
        }

        // build
        var dynaObjectResult = CreateDynaObjectModel(item, instances, cluster, key, buildSettings);
        if (dynaObjectResult.IsFailure)
            return ToolResult.Fail(dynaObjectResult);
        var dynaObject = dynaObjectResult.Value;

        compileContext.BuildDynaObjectClusters.Add(clusterKey);

        // register
        compileContext.nodeRefTable.Register(key, dynaObject);


        compileContext.PendingConstraints.Add(dynaObject, new PendingConstraint
        {
            Constraint = cluster.KinematicConstraint!,
            ParentCluster = cluster.RelativeMovingParentCluster,
        });

        return ToolResult.Success(dynaObject, nameof(ItemCompiler));

    }

    ToolResult<CPlugDynaObjectModel> CreateDynaObjectModel(NormalizedItem item, List<(Guid Id, InstanceSettings Instance)> instances, ClusterSettings cluster, string clusterKey, BuildSettings buildSettings)
    {
        var dyna = GbxTemplateLibrary.CreateDynaObjectModelTemplate().Value;

        var meshInstances = instances
            .Where(i => i.Instance.Visible || i.Instance.Kind == RefKind.Light)
            .ToList();

        dyna.Mesh = null;
        if (true)//meshInstances.Any(i => i.Instance.Visible))
        {
            var solidResult = GetOrCreateSolid2Model(item, meshInstances, cluster, buildSettings);
            if (solidResult.IsFailure)
                return ToolResult.Fail(solidResult);
            var solid = solidResult.Value;

            dyna.Mesh = solid;
        }
        else 
            return ToolResult.Fail(nameof(ItemCompiler), ErrorCodes.ItemCompiler.MissingVisibleMesh); // no visible mesh => error


        var collidable = instances.Where(i => i.Instance.Collidable).ToList();

        var staticInstances = collidable.Where(i => ResolveDestination(item, i, ShapeRole.Static) == ShapeRole.Static).ToList();
        var dynamicInstances = collidable.Where(i => ResolveDestination(item, i, ShapeRole.Dynamic) == ShapeRole.Dynamic).ToList();

        if (dynamicInstances.Count == 0)
            return ToolResult.Fail(nameof(ItemCompiler), ErrorCodes.ItemCompiler.MissingDynaCollisionShape);

        var staticSurface = GetOrCreateSurface(item, staticInstances, gameplayId: LegacyGameplayId.None, gameplayMainDir: cluster.GameplayMainDir.HasValue ? cluster.GameplayMainDir.Value : new Vector3(0, 0, 1), trigger: false, buildSettings);
        dyna.StaticShape = staticSurface;

        var dynamicSurface = GetOrCreateSurface(item, dynamicInstances, gameplayId: LegacyGameplayId.None, gameplayMainDir: cluster.GameplayMainDir.HasValue ? cluster.GameplayMainDir.Value : new Vector3(0, 0, 1), trigger: false, buildSettings);
        dyna.DynaShape = dynamicSurface;

        return ToolResult.Success(dyna, nameof(ItemCompiler));
    }
    ToolResult<CPlugSolid2Model> GetOrCreateSolid2Model(NormalizedItem item, List<(Guid Id, InstanceSettings Instance)> instances, ClusterSettings cluster, BuildSettings buildSettings)
    {
        var key = ComputeSolidMeshKey(instances);
        if (!compileContext.CompileOptions.Optimization.HasFlag(ItemCompilerOptimization.ProhibitInstanceSharing) &&
            compileContext.nodeRefTable.TryGetNode<CPlugSolid2Model>(key, out var cached))
            return ToolResult.Success(cached, nameof(ItemCompiler));

        var solid = instances.Count == 0 ? CreateEmptySolid2Model(item) : CreateSolid2Model(item, instances, cluster, buildSettings);

        compileContext.nodeRefTable.Register(key, solid);
        return ToolResult.Success(solid, nameof(ItemCompiler));
    }

    CPlugSolid2Model CreateSolid2Model(
        NormalizedItem item,
        List<(Guid Id, InstanceSettings Instance)> instances,
        ClusterSettings cluster,
        BuildSettings buildSettings)
    {
        var solid = CreateEmptySolid2Model(item);

        Dictionary<CPlugMaterialUserInst, int> materialInstances = [];
        Dictionary<CPlugVisual, int> visualIndexInThisSolid = [];

        List<CPlugVisual> visuals = [];
        List<CPlugMaterialUserInst> materials = [];
        List<CPlugSolid2Model.ShadedGeom> shadedGeom = [];

        List<CPlugLightUserModel> lightUserModels = [];
        List<Socket> sockets = [];
        List<LightInst> lightInsts = [];
        List<Light> lights = [];

        var visibleInstances = instances
            .Where(i => i.Instance.Visible && (i.Instance.Kind == RefKind.Mesh || i.Instance.Kind == RefKind.Shape));

        PreLightGen? preLightGen = null;
        foreach (var (id, instance) in visibleInstances)
        {
            var refBase = compileContext.GuidToRef[id];
            var meshRef = refBase as MeshRef;
            NormalizedMesh? mesh = meshRef != null ? item.MeshPool[meshRef.MeshKey] : null;

            var material = GbxItemUtils.CreateErrorMat();
            if (meshRef != null)
                material = ResolveCPlugMaterialUserInst(item, meshRef);
            var visual = GetOrCreateIndexedTriangles(item, refBase, instance, buildSettings);

            if (!visualIndexInThisSolid.TryGetValue(visual, out var visualIndex))
            {
                visualIndex = visuals.Count;
                visuals.Add(visual);
                visualIndexInThisSolid.Add(visual, visualIndex);
            }

            if (!materialInstances.TryGetValue(material, out int matIdx))
            {
                matIdx = materials.Count;
                materials.Add(material);
                materialInstances[material] = matIdx;
            }

            int lodMask = instance.LODMaskOverride.HasValue ?
                instance.LODMaskOverride.Value :
                mesh != null ?
                    meshRef!.LODMask :
                    0;
            shadedGeom.Add(new CPlugSolid2Model.ShadedGeom
            {
                VisualIndex = visualIndex,
                MaterialIndex = matIdx,
                LodMask = lodMask,
                U01 = -1,
            });

            if (mesh != null)
                preLightGen = MergePreLightGenerator(mesh, instance, preLightGen);
        }

        var lightInstances = instances
            .Where(i => i.Instance.Kind == RefKind.Light);

        foreach (var (id, instance) in lightInstances)
        {
            var refBase = compileContext.GuidToRef[id];
            var lightRef = refBase as LightRef;
            NormalizedLight normalizedLight = item.LightPool[lightRef!.LightKey];

            if (cluster.RequiresComplexLightDefinition)
            {
                Light light;
                if(normalizedLight.Light == null)
                {
                    var fakeSocket = new Socket()
                    {
                        JointIndex = -1,
                        LocalTransform = Iso4Utils.IsoFromTransform(lightRef.Position, lightRef.Rotation),
                        Name = normalizedLight.Name
                    };
                    light = _lightConverter.ConvertLight(normalizedLight.LightModel!, fakeSocket);
                }
                else
                {
                    light = ObjectCloner.DeepCloneObject(normalizedLight.Light)!;
                    // the LightRef holds the light relative to this model; the light's own transform may still be the
                    // world transform it was built with (FbxLightConverter builds it before the group anchor is known).
                    // The game places it relative to the entity, so a stale one is moved by the anchor a second time.
                    light.U05 = Iso4Utils.IsoFromTransform(lightRef.Position, lightRef.Rotation);
                }

                lights.Add(light);
            }
            else
            {
                var lightInst = new LightInst() { ModelIndex = lightUserModels.Count, SocketIndex = sockets.Count };
                lightInsts.Add(lightInst);

                lightUserModels.Add(GbxItemUtils.CreateLightUserModel(normalizedLight, instance));
                sockets.Add(new Socket()
                {
                    JointIndex = -1,
                    LocalTransform = Iso4Utils.IsoFromTransform(lightRef.Position, lightRef.Rotation),
                    Name = normalizedLight.Name
                });
            }

        }

        solid.CustomMaterials = materials.Select(m => new CPlugSolid2Model.Material() { MaterialName = "", MaterialUserInst = m }).ToArray();
        if (solid.CustomMaterials.Length > 0)
            solid.Materials = null;
        solid.Visuals = visuals.ToArray();
        solid.ShadedGeoms = shadedGeom.ToArray();

        solid.LightInsts = lightInsts.ToArray();
        solid.LightUserModels = lightUserModels.ToArray();
        if (lightInsts.Count > 0)
        {
            var skel = GbxItemUtils.CreateSkel(sockets);
            solid.Skel = skel;
        }
        solid.Lights = lights.ToArray();

        solid.LodMaxDistAtFov90 = cluster.LODDistances;
        solid.PreLightGenerator = preLightGen;

        return solid;
    }


    CPlugSolid2Model CreateEmptySolid2Model(NormalizedItem item)
    {
        var solid = GbxTemplateLibrary.CreateCPlugSolid2ModelTemplate().Value;

        solid.LodMaxDistAtFov90 = [];
        solid.PreLightGenerator = null;
        solid.Visuals = [];
        solid.CustomMaterials = [];
        solid.ShadedGeoms = [];
        solid.LightInsts = [];
        solid.LightUserModels = [];
        solid.Materials = [];

        var c = solid.GetChunk<CPlugSolid2Model.Chunk090BB000>();
        c!.U06 = _markText;
        c.U18 = 0;
        c.U19 = [];
        c.Version = 34;

        solid.FileWriteTime = ItemMark.WriteTime();


        return solid;
    }


    CPlugVisualIndexedTriangles GetOrCreateIndexedTriangles(
        NormalizedItem item,
        RefBase refBase,
        InstanceSettings instanceSetting,
        BuildSettings buildSettings)
    {
        NormalizedShape? shape = refBase is ShapeRef sr ? item.ShapePool[sr.ShapeKey] : null;
        NormalizedMesh? mesh = refBase is MeshRef mr ? item.MeshPool[mr.MeshKey] : null;


        var key = ComputeIndexedTrianglesKey(refBase);

        if (!compileContext.CompileOptions.Optimization.HasFlag(ItemCompilerOptimization.ProhibitInstanceSharing) &&
            compileContext.nodeRefTable.TryGetNode<CPlugVisualIndexedTriangles>(key, out var cached))
            return cached;

        CPlugVisualIndexedTriangles? indexedTriangles = null;
        if (mesh != null)
            indexedTriangles = CreateIndexedTrianglesFromMesh(mesh, buildSettings);
        if (shape != null)
            indexedTriangles = CreateIndexedTrianglesFromShape(shape, buildSettings);
        if(indexedTriangles != null)
        {
            compileContext.nodeRefTable.Register(key, indexedTriangles);
            return indexedTriangles;
        }

        throw new InvalidOperationException($"Unknown RefBase type: {refBase.GetType().Name}");
    }
    CPlugVisualIndexedTriangles CreateIndexedTrianglesFromMesh(
       NormalizedMesh mesh,
       BuildSettings buildSettings)
    {
        var uvs = new SortedDictionary<int, Vec2[]>();
        var colors = new SortedDictionary<int, int[]>();

        if (mesh.TexCoords0 is not null)
            uvs[0] = mesh.TexCoords0;
        if (mesh.LightmapCoords is not null)
            uvs[uvs.Count] = mesh.LightmapCoords;
        if(mesh.TexCoords1 is not null)
            uvs[uvs.Count] = mesh.TexCoords1;
        if(mesh.TexCoords2 is not null)
            uvs[uvs.Count] = mesh.TexCoords2;
        if (mesh.Colors is not null)
            colors[0] = mesh.Colors;
        if (mesh.Colors2 is not null)
            colors[1] = mesh.Colors2;

        var vertexStream = GbxTemplateLibrary.CreateCPlugVertexStreamTemplate().Value;
        vertexStream.Positions = mesh.Positions.ToArray();
        vertexStream.Normals = mesh.Normals.ToArray();
        vertexStream.UVs = uvs;
        vertexStream.Colors = colors;
        vertexStream.VertexCount = vertexStream.Positions.Length;

        if (mesh.TexCoords0 is null)
        {
            GbxItemUtils.SetTangentUs(vertexStream, null);
            GbxItemUtils.SetTangentVs(vertexStream, null);
        }
        else
        {
            GbxItemUtils.SetTangentUs(vertexStream, mesh.TangentUs ?? new Vec3[mesh.Positions.Length]);
            GbxItemUtils.SetTangentVs(vertexStream, mesh.TangentVs ?? new Vec3[mesh.Positions.Length]);
        }


        vertexStream.IsStatic = mesh.IsStatic;
        vertexStream.SkipVision = mesh.SkipVision;
        vertexStream.DirtyVision = mesh.DirtyVision;
        vertexStream.CompressTexCoords = mesh.CompressTexCoords;
        vertexStream.CompressLocalFloat3 = mesh.CompressLocalFloat3;

        // fix data decl
        var templateDecl = vertexStream.DataDecls.ToList();


        // clear tex coords if rex or light is not available
        //if (uvs.Count <= 0)
        //    dataDecls.RemoveAll(decl => decl.Semantic == EPlugVDcl.TexCoord0);
        //if (uvs.Count <= 1)
        //    dataDecls.RemoveAll(decl => decl.Semantic == EPlugVDcl.TexCoord1);
        //if (uvs.Count <= 2)
        //    dataDecls.RemoveAll(decl => decl.Semantic == EPlugVDcl.TexCoord2);

        //if(uvs.Count == 3)
        //    dataDecls.Insert(dataDecls.IndexOf(dataDecls.First(d => d.Semantic == EPlugVDcl.TexCoord1)) + 1, new DataDecl() { Flags1 = 550502924, Flags2 = 144, Offset = 32, Semantic = EPlugVDcl.TexCoord2, Type = EPlugVDclType.Float2});

        //if (colors.Count <= 0)
        //    dataDecls.RemoveAll(decl => decl.Semantic == EPlugVDcl.Color0);
        //else if (!dataDecls.Any(d => d.Semantic == EPlugVDcl.Color0))
        //    dataDecls.Insert(Math.Min(2, dataDecls.Count), new CPlugVertexStream.DataDecl() { Flags1 = 546310152, Flags2 = 64, Offset = 16 });

        //if (mesh.TexCoords is null)
        //{
        //    dataDecls.RemoveAll(decl => decl.Semantic == EPlugVDcl.TangentU);
        //    dataDecls.RemoveAll(decl => decl.Semantic == EPlugVDcl.TangentV);
        //}

        void SetFlags1(DataDecl d, EPlugVDclSpace space, bool isShared)
        {
            var spaceShift = d.Legacy ? 27 : 28;
            var spaceMask = d.Legacy ? 7u : 15u;

            d.Flags1 = (d.Flags1 & ~(spaceMask << spaceShift)) | (((uint)space & spaceMask) << spaceShift);


            if ((d.Flags1 & 0x40000000) == 0)
                d.Flags2 = isShared ? d.Flags2 | 0xFFCu : d.Flags2 & ~0xFFCu;
        }

        List<DataDecl> dataDecls = new();

        if (vertexStream.Positions?.Length > 0) 
        {
            var dataDecl = new DataDecl() { Semantic = EPlugVDcl.Position, Type = EPlugVDclType.Float3 };
            SetFlags1(dataDecl, EPlugVDclSpace.Global3D, true);
            dataDecls.Add(dataDecl);
        }
        if (vertexStream.Normals?.Length > 0)
        {
            var dataDecl = new DataDecl() { Semantic = EPlugVDcl.Normal, Type = EPlugVDclType.Dec3N };
            SetFlags1(dataDecl, EPlugVDclSpace.Local3D, true);
            dataDecls.Add(dataDecl);
        }

        if (vertexStream.Colors?.Count > 0)
        {
            var dataDecl = new DataDecl() { Semantic = EPlugVDcl.Color0, Type = EPlugVDclType.ColorD3D };
            SetFlags1(dataDecl, EPlugVDclSpace.Global2D, true);
            dataDecls.Add(dataDecl);
        }
        if (vertexStream.Colors?.Count > 1)
        {
            var dataDecl = new DataDecl() { Semantic = EPlugVDcl.Color1, Type = EPlugVDclType.ColorD3D };
            SetFlags1(dataDecl, EPlugVDclSpace.Global2D, true);
            dataDecls.Add(dataDecl);
        }

        if (vertexStream.UVs?.Count > 0)
        {
            var dataDecl = new DataDecl() { Semantic = EPlugVDcl.TexCoord0, Type = EPlugVDclType.Float2 };
            SetFlags1(dataDecl, EPlugVDclSpace.Global2D, true);
            dataDecls.Add(dataDecl);
        }
        if (vertexStream.UVs?.Count > 1)
        {
            var dataDecl = new DataDecl() { Semantic = EPlugVDcl.TexCoord1, Type = EPlugVDclType.Float2 };
            SetFlags1(dataDecl, EPlugVDclSpace.Global2D, true);
            dataDecls.Add(dataDecl);
        }
        if (vertexStream.UVs?.Count > 2)
        {
            var dataDecl = new DataDecl() { Semantic = EPlugVDcl.TexCoord2, Type = EPlugVDclType.Float2 };
            SetFlags1(dataDecl, EPlugVDclSpace.Global2D, true);
            dataDecls.Add(dataDecl);
        }

        if (vertexStream.TangentUs?.Length > 0)
        {
            var dataDecl = new DataDecl() { Semantic = EPlugVDcl.TangentU, Type = EPlugVDclType.Dec3N };
            SetFlags1(dataDecl, EPlugVDclSpace.Local3D, true);
            dataDecls.Add(dataDecl);
        }
        if (vertexStream.TangentVs?.Length > 0)
        {
            var dataDecl = new DataDecl() { Semantic = EPlugVDcl.TangentV, Type = EPlugVDclType.Dec3N };
            SetFlags1(dataDecl, EPlugVDclSpace.Local3D, true);
            dataDecls.Add(dataDecl);
        }


        static int ValueSize(CPlugVertexStream.DataDecl d) => d.Type switch
        {
            EPlugVDclType.Float1 or EPlugVDclType.ColorD3D or EPlugVDclType.UByte4 or EPlugVDclType.Short2
                or EPlugVDclType.UByte4N or EPlugVDclType.Short2N or EPlugVDclType.UShort2N
                or EPlugVDclType.UDec3 or EPlugVDclType.Dec3N or EPlugVDclType.Half2 => 4,
            EPlugVDclType.Float2 or EPlugVDclType.Short4 or EPlugVDclType.Short4N
                or EPlugVDclType.UShort4N or EPlugVDclType.Half4 => 8,
            EPlugVDclType.Float3 => 12,
            EPlugVDclType.Float4 => 16,
            _ => throw new NotSupportedException($"Unknown vertex declaration type {d.Type}.")
        };

        // rebuild interleaved layout: the first decl owns the buffer, all others share it
        var offset = 0;
        for (var i = 0; i < dataDecls.Count; i++)
        {
            var d = dataDecls[i];
            d.Offset = (ushort)offset;
            d.SharedDeclIndex = 0;
            d.Flags2 = i == 0 ? 0u : (uint)offset << 2;   // first decl must stay non-shared
            d.VertexCount = vertexStream.Positions.Length;
            offset += ValueSize(d);
        }

        var stride = (uint)offset;
        foreach (var d in dataDecls)
        {
            d.Flags1 = (d.Flags1 & ~(0x3FFu << 18)) | (stride << 18);   // same stride for all
            d.Data = null;                                             // writer allocates VertexCount * stride
        }


        vertexStream.DataDecls = dataDecls.ToArray();
        MoveGeometryToBuffers(vertexStream, false);


        var indexBuffer = GbxTemplateLibrary.CreateCPlugIndexBufferTemplate().Value;
        indexBuffer.Indices = mesh.Indices.ToArray();
        indexBuffer.Flags = 2;

        var indexedTriangles = GbxTemplateLibrary.CreateCPlugVisualIndexedTrianglesTemplate().Value;
        indexedTriangles.VertexStreams = [vertexStream];
        indexedTriangles.IndexBuffer = indexBuffer;
        indexedTriangles.BoundingBox = GbxItemUtils.BuildBoxAligned(mesh);
        indexedTriangles.VertexCount = mesh.Positions.Length;


        return indexedTriangles;
    }

    public void MoveGeometryToBuffers(CPlugVertexStream vertexStream, bool clearProperties)
    {
        foreach (var decl in vertexStream.DataDecls ?? [])
        {
            var semantic = decl.Semantic;

            var vectors = GetVec3(semantic, vertexStream);

            vertexStream.UVs.TryGetValue(
                (int)semantic - (int)EPlugVDcl.TexCoord0,
                out var texCoords);

            var pairs = semantic == EPlugVDcl.BlendWeight
                ? vertexStream.BlendWeight
                : texCoords;

            var integers = semantic == EPlugVDcl.BlendIndices
                ? vertexStream.BlendIndices
                : GetColorIndex(semantic) is { } index
                    && vertexStream.Colors.TryGetValue(index, out var colorValues)
                        ? colorValues
                        : null;

            if (vectors is not null)
            {
                if (vectors.Length != vertexStream.VertexCount)
                    throw new InvalidDataException("Invalid vector count.");

                if (decl.Type == EPlugVDclType.Dec3N ||
                    (vertexStream.CompressLocalFloat3 &&
                     decl.Type == EPlugVDclType.Float3 &&
                     decl.Space == EPlugVDclSpace.Local3D))
                {
                    var data = new int[vertexStream.VertexCount];

                    for (var i = 0; i < vertexStream.VertexCount; i++)
                    {
                        var v = vectors[i];

                        data[i] =
                            ((int)(v.X * 511) & 0x3FF) |
                            (((int)(v.Y * 511) & 0x3FF) << 10) |
                            (((int)(v.Z * 511) & 0x3FF) << 20);
                    }

                    decl.Data = MemoryMarshal.AsBytes(data.AsSpan()).ToArray();
                }
                else
                {
                    decl.Data = MemoryMarshal.AsBytes(vectors.AsSpan()).ToArray();
                }

                if(clearProperties)
                    SetVec3(semantic, null!, vertexStream);
            }
            else if (pairs is not null)
            {
                if (pairs.Length != vertexStream.VertexCount)
                    throw new InvalidDataException("Invalid vector count.");

                decl.Data = MemoryMarshal.AsBytes(pairs.AsSpan()).ToArray();

                if (clearProperties)
                {
                    if (semantic == EPlugVDcl.BlendWeight)
                        vertexStream.BlendWeight = null;
                    else
                        vertexStream.UVs.Remove((int)semantic - (int)EPlugVDcl.TexCoord0);
                }
            }
            else if (integers is not null)
            {
                if (integers.Length != vertexStream.VertexCount)
                    throw new InvalidDataException("Invalid integer count.");

                decl.Data = MemoryMarshal.AsBytes(integers.AsSpan()).ToArray();

                if (clearProperties)
                {
                    if (semantic == EPlugVDcl.BlendIndices)
                        vertexStream.BlendIndices = null;
                    else if (GetColorIndex(semantic) is { } colorIndex)
                        vertexStream.Colors.Remove(colorIndex);
                }
            }
        }
    }

    private Vec3[]? GetVec3(EPlugVDcl semantic, CPlugVertexStream vertexStream) => semantic switch
    {
        EPlugVDcl.Position => vertexStream.Positions,
        EPlugVDcl.Position1 => vertexStream.Positions2,
        EPlugVDcl.Normal => vertexStream.Normals,
        EPlugVDcl.Normal1 => vertexStream.Normals2,
        EPlugVDcl.TangentU => vertexStream.TangentUs,
        EPlugVDcl.TangentU1 => vertexStream.TangentUs2,
        EPlugVDcl.TangentV => vertexStream.TangentVs,
        EPlugVDcl.TangentV1 => vertexStream.TangentVs2,
        _ => null
    };

    private void SetVec3(EPlugVDcl semantic, Vec3[] values, CPlugVertexStream vertexStream)
    {
        switch (semantic)
        {
            case EPlugVDcl.Position: vertexStream.Positions = values; break;
            case EPlugVDcl.Position1: vertexStream.Positions2 = values; break;
            case EPlugVDcl.Normal: vertexStream.Normals = values; break;
            case EPlugVDcl.Normal1: vertexStream.Normals2 = values; break;
            case EPlugVDcl.TangentU: vertexStream.TangentUs = values; break;
            case EPlugVDcl.TangentU1: vertexStream.TangentUs2 = values; break;
            case EPlugVDcl.TangentV: vertexStream.TangentVs = values; break;
            case EPlugVDcl.TangentV1: vertexStream.TangentVs2 = values; break;
        }
    }

    private static int? GetColorIndex(EPlugVDcl semantic) => semantic switch
    {
        EPlugVDcl.Color0 => 0,
        EPlugVDcl.Color1 => 1,
        EPlugVDcl.Color2 => 2,
        _ => null
    };

    CPlugVisualIndexedTriangles CreateIndexedTrianglesFromShape(
        NormalizedShape shape,
        BuildSettings buildSettings)
    {
        var tempMesh = new NormalizedMesh()
        {
            Positions = shape.Positions,
            Normals = new Vec3[shape.Positions.Length], // todo compute normals
            Indices = shape.Indices
        };
        return CreateIndexedTrianglesFromMesh(tempMesh, buildSettings);
    }

    PreLightGen? MergePreLightGenerator(NormalizedMesh mesh, InstanceSettings instanceSetting, PreLightGen? preLightGen)
    {
        var meshLightGen = GbxItemUtils.ComputePreLightGenFromMeshData(mesh);
        if (instanceSetting.LightmapSizeOverride.HasValue)
            meshLightGen?.U02 = instanceSetting.LightmapSizeOverride.Value;

        if (meshLightGen == null)
            return preLightGen;

        if (preLightGen is null)
            return meshLightGen;


        preLightGen.U02 = Math.Max(preLightGen.U02, meshLightGen.U02); // LMSizeLengthMeters
        preLightGen.U04 = Math.Min(preLightGen.U04, meshLightGen.U04); // Min UV-X
        preLightGen.U05 = Math.Min(preLightGen.U05, meshLightGen.U05); // Min UV-Y
        preLightGen.U06 = Math.Max(preLightGen.U06, meshLightGen.U06); // Max UV-X
        preLightGen.U07 = Math.Max(preLightGen.U07, meshLightGen.U07); // Max UV-Y

        preLightGen.U08 = Math.Max(preLightGen.U08, meshLightGen.U08); // Max (float.Max i think almost always)
        preLightGen.U09 = Math.Max(preLightGen.U09, meshLightGen.U09); // Max (float.Max i think almost always)
        preLightGen.U10 = Math.Min(preLightGen.U10, meshLightGen.U10); // Min (float.Max i think almost always)
        preLightGen.U11 = Math.Min(preLightGen.U11, meshLightGen.U11); // Min (float.Max i think almost always)

        return preLightGen;
    }




    CPlugSurface? GetOrCreateSurface(
        NormalizedItem item,
        List<(Guid Id, InstanceSettings Instance)> triggerInstances,
        LegacyGameplayId gameplayId,
        Vec3 gameplayMainDir,
        bool trigger,
        BuildSettings buildSettings)
    {

        var key = ComputeSurfaceKey(triggerInstances, gameplayMainDir, trigger);

        if (!compileContext.CompileOptions.Optimization.HasFlag(ItemCompilerOptimization.ProhibitInstanceSharing) &&
            compileContext.nodeRefTable.TryGetNode<CPlugSurface>(key, out var cached))
            return cached;

        var surface = CreateSurface(item, triggerInstances, gameplayId, gameplayMainDir, trigger, buildSettings);

        compileContext.nodeRefTable.Register(key, surface!);

        return surface;
    }
    CPlugSurface? CreateSurface(
        NormalizedItem item,
        List<(Guid Id, InstanceSettings Instance)> collidableInstances,
        LegacyGameplayId gameplayId,
        Vec3 gameplayMainDir,
        bool trigger,
        BuildSettings buildSettings)
    {
        var geometrySources = collidableInstances.Select(i => ResolveCollisionSource(item, i.Id, i.Instance.Kind));

        var surface = GbxTemplateLibrary.CreateSurfaceTemplate().Value;

        var surfMesh = GbxTemplateLibrary.CreateSurfaceMeshTemplate().Value;

        MergeIntoCollisionGeometry(geometrySources, trigger, out var vertices, out var triangles);

        surfMesh.Vertices = vertices.ToArray();
        surfMesh.Triangles = triangles.ToArray();

        surface.Surf = surfMesh;

        surface.Surf.GameplayMainDir = gameplayMainDir;

        if (trigger)
            ChunkSafeItemOperations.SetSurfaceGameplayId(surface, 0u);
        else
            ChunkSafeItemOperations.SetSurfaceMaterialSlots(surface);


        return surface;
    }
    ToolResult<NPlugTrigger_SWaypoint> GetOrCreateTriggerWaypoint(NormalizedItem item, Guid clusterKey, List<(Guid Id, InstanceSettings Instance)> instances, ClusterSettings cluster, BuildSettings buildSettings)
    {
        var key = ComputeClusterContentKey(clusterKey, instances, cluster, buildSettings);

        if (!compileContext.CompileOptions.Optimization.HasFlag(ItemCompilerOptimization.ProhibitInstanceSharing) &&
            compileContext.nodeRefTable.TryGetNode<NPlugTrigger_SWaypoint>(key, out var cached))
            return ToolResult.Success(cached, nameof(ItemCompiler));

        var waypointResult = CreateTriggerWaypoint(item, clusterKey, instances, cluster, buildSettings);
        if (waypointResult.IsFailure)
            return ToolResult.Fail(waypointResult);
        var waypoint = waypointResult.Value;

        if (cluster.WaypointType == EWaypointType.Checkpoint ||
            cluster.WaypointType == EWaypointType.Start ||
            cluster.WaypointType == EWaypointType.StartFinish)
        {
            compileContext.PendingWaypoints.Add(waypoint, new PendingWaypoint()
            {
                SpawnPosition = cluster.WaypointSpawnPosition ?? new Vec3(0, 0, 0),
                SpawnRotation = cluster.WaypointSpawnRotation ?? Quaternion.Identity,
            });
        }


        compileContext.nodeRefTable.Register(key, waypoint);
        return ToolResult.Success(waypoint, nameof(ItemCompiler));
    }
    ToolResult<NPlugTrigger_SWaypoint> CreateTriggerWaypoint(NormalizedItem item, Guid clusterKey, List<(Guid Id, InstanceSettings Instance)> instances, ClusterSettings cluster, BuildSettings buildSettings)
    {
        NPlugTrigger_SWaypoint triggerWaypoint = new NPlugTrigger_SWaypoint()
        {
            Version = 1,
            NoRespawn = cluster.WaypointNoRespawn ?? false,
            Type = (NPlugTrigger_SWaypoint.EGameItemWaypointType)(cluster.WaypointType.HasValue ? cluster.WaypointType.Value : EWaypointType.Checkpoint)
        };
        var gameplayMainDirDef = instances.FirstOrDefault(i =>
        {
            if (cluster.GameplayMainDir.HasValue)
                return true;
            if (i.Instance.Kind == RefKind.Shape)
                return true;
            return false;
        });

        Vec3 gameplayMainDir;
        if (cluster.GameplayMainDir.HasValue)
            gameplayMainDir = cluster.GameplayMainDir.Value;
        else
            gameplayMainDir = new Vec3(0, 0, 1);



        var surface = GetOrCreateSurface(item, TriggerShapeSources(instances), LegacyGameplayId.None, gameplayMainDir, true, buildSettings);
        triggerWaypoint.TriggerShape = surface;
        return ToolResult.Success(triggerWaypoint, nameof(ItemCompiler));
    }
    ToolResult<NPlugTrigger_SSpecial> GetOrCreateTriggerSpecial(NormalizedItem item, Guid clusterKey, List<(Guid Id, InstanceSettings Instance)> instances, ClusterSettings cluster, BuildSettings buildSettings)
    {
        var key = ComputeClusterContentKey(clusterKey, instances, cluster, buildSettings);

        if (!compileContext.CompileOptions.Optimization.HasFlag(ItemCompilerOptimization.ProhibitInstanceSharing) &&
            compileContext.nodeRefTable.TryGetNode<NPlugTrigger_SSpecial>(key, out var cached))
            return ToolResult.Success(cached, nameof(ItemCompiler));

        var specialResult = CreateTriggerSpecial(item, clusterKey, instances, cluster, buildSettings);
        if (specialResult.IsFailure)
            return ToolResult.Fail(specialResult);
        var special = specialResult.Value;

        compileContext.nodeRefTable.Register(key, special);
        return ToolResult.Success(special, nameof(ItemCompiler));
    }
    ToolResult<NPlugTrigger_SSpecial> CreateTriggerSpecial(NormalizedItem item, Guid clusterKey, List<(Guid Id, InstanceSettings Instance)> instances, ClusterSettings cluster, BuildSettings buildSettings)
    {
        NPlugTrigger_SSpecial triggerSpecial = new NPlugTrigger_SSpecial()
        {
            Version = 3
        };

        Vec3 gameplayMainDir;
        if (cluster.GameplayMainDir.HasValue)
            gameplayMainDir = cluster.GameplayMainDir.Value;
        else
            gameplayMainDir = new Vec3(0, 0, 1);

        var surface = GetOrCreateSurface(item, TriggerShapeSources(instances), LegacyGameplayId.None, gameplayMainDir, true, buildSettings);
        triggerSpecial.TriggerShape = surface;

        ItemTriggerEffectConverter.ConvertEffect(cluster.TriggerGameplayId!.Value, triggerSpecial);
        return ToolResult.Success(triggerSpecial, nameof(ItemCompiler));
    }

    // Trigger shapes are built from every mesh/shape of the cluster (Collidable is ignored on purpose), but never from lights:
    // a trigger has no Solid2Model to hold them.
    static List<(Guid Id, InstanceSettings Instance)> TriggerShapeSources(List<(Guid Id, InstanceSettings Instance)> instances)
        => instances.Where(i => i.Instance.Kind is RefKind.Mesh or RefKind.Shape).ToList();

    ToolResult<CPlugVegetTreeModel> GetOrCreateVegetTreeModel(NormalizedItem item, Guid clusterKey, List<(Guid Id, InstanceSettings Instance)> instances, ClusterSettings cluster, BuildSettings buildSettings)
    {
        var key = ComputeClusterContentKey(clusterKey, instances, cluster, buildSettings);

        if (!compileContext.CompileOptions.Optimization.HasFlag(ItemCompilerOptimization.ProhibitInstanceSharing) &&
            compileContext.nodeRefTable.TryGetNode<CPlugVegetTreeModel>(key, out var cached))
            return ToolResult.Success(cached, nameof(ItemCompiler));

        // build
        var vegetModelResult = CreateVegetTreeModel(item, instances, cluster, key, buildSettings);
        if (vegetModelResult.IsFailure)
            return ToolResult.Fail(vegetModelResult);
        var vegetModel = vegetModelResult.Value;

        // register
        compileContext.nodeRefTable.Register(key, vegetModel);


        return ToolResult.Success(vegetModel, nameof(ItemCompiler));

    }
    ToolResult<CPlugVegetTreeModel> CreateVegetTreeModel(NormalizedItem item, List<(Guid Id, InstanceSettings Instance)> instances, ClusterSettings cluster, string clusterKey, BuildSettings buildSettings)
    {
        var vegetModel = GbxTemplateLibrary.CreateVegetTreeModelTemplate().Value;

        var meshInstances = instances
            .Where(i => i.Instance.Visible)
            .ToList();

        CopyVegetTreeModelProperties(cluster.VegetTreeModel!, vegetModel);

        if (meshInstances.Any(i => i.Instance.Visible))
        {
            var meshModelsResult = CreateVegetMeshModels(vegetModel, item, meshInstances, cluster, buildSettings);
            if (meshModelsResult.IsFailure)
                return ToolResult.Fail(meshModelsResult);
        }

        var collidable = instances.Where(i => i.Instance.Collidable).ToList();
        var staticCollidableInstances = collidable.Where(i => ResolveDestination(item, i, ShapeRole.Static) == ShapeRole.Static).ToList();

        var surface = GetOrCreateSurface(item, staticCollidableInstances, gameplayId: LegacyGameplayId.None, gameplayMainDir: cluster.GameplayMainDir.HasValue ? cluster.GameplayMainDir.Value : new Vector3(0, 0, 1), trigger: false, buildSettings);
        if(surface is not null)
        {
            vegetModel.Collision = new CollisionSurface()
            {
                Surf = surface.Surf,
                SurfaceVersion = 1,
            };
        }

        

        return ToolResult.Success(vegetModel, nameof(ItemCompiler));
    }
    ToolResult<None> CreateVegetMeshModels(CPlugVegetTreeModel treeModel, NormalizedItem item, List<(Guid Id, InstanceSettings Instance)> instances, ClusterSettings cluster, BuildSettings buildSettings)
    {
        Dictionary<TextureSet, int> materialInstances = [];
        List<TextureSet> materials = [];
        List<GeometryGroup> geometryGroups = [];
        List<string> textureSetNames = [];

        var visibleInstances = instances
            .Where(i => i.Instance.Visible && (i.Instance.Kind == RefKind.Mesh || i.Instance.Kind == RefKind.Shape));

        PreLightGen? preLightGen = null;
        for (int i = 0; i < cluster.LODDistances.Length + 1; ++i)
        {

            List<Geometry> geometries = [];

            foreach (var (id, instance) in visibleInstances)
            {
              
                var refBase = compileContext.GuidToRef[id];
                var meshRef = refBase as MeshRef;
                NormalizedMesh? mesh = meshRef != null ? item.MeshPool[meshRef.MeshKey] : null;

                int lodMask = instance.LODMaskOverride.HasValue ? 
                    instance.LODMaskOverride.Value : 
                    mesh != null ? meshRef!.LODMask : 0;

                if (!LODUtils.ToLodIndexes(lodMask, cluster.LODDistances).Contains(i))
                    continue; // not visible in this lod, skip


                var material = GbxItemUtils.CreateEmptyTextureSet();
                if (meshRef != null)
                    material = ResolveTextureSet(item, meshRef);

                var visual = GetOrCreateIndexedTriangles(item, refBase, instance, buildSettings);

                if (!materialInstances.TryGetValue(material, out int matIdx))
                {
                    matIdx = materials.Count;
                    materials.Add(material);
                    materialInstances[material] = matIdx;
                    textureSetNames.Add(meshRef is not null ? item.MaterialPool[meshRef.MaterialKey].Name : "Unknown TextureSet");
                }

                var geometry = new Geometry()
                {
                    ModelMaterialIndex = (ushort)matIdx,
                    U02 = 0,
                    Visual = visual
                };
                geometries.Add(geometry);

                if (mesh != null)
                    preLightGen = MergePreLightGenerator(mesh, instance, preLightGen);
            }

            geometryGroups.Add(new GeometryGroup()
            {
                ShadedGeoms = geometries.ToArray(),
            });
        }

        treeModel.LodModels = geometryGroups.ToArray();
        treeModel.Materials = materials.ToArray();
        treeModel.LodMaxDists = cluster.LODDistances;
        treeModel.TextureNames = textureSetNames.ToArray();
        if (preLightGen != null)
        {
            treeModel.AdditionalData = new Additional()
            {
                U01 = preLightGen.U01,
                U02 = preLightGen.U02,
                U03 = preLightGen.U03,
                U04 = preLightGen.U04,
                U05 = preLightGen.U05,
                U06 = preLightGen.U06,
                U07 = preLightGen.U07,
                U08 = preLightGen.U08,
                U09 = preLightGen.U09,
                U10 = preLightGen.U10,
                U11 = preLightGen.U11,
                U12 = 0,
                U13 = 0,
                U15 = [],
                U16 = [],
                Version = 1
            };
        }

        return ToolResult.Success(nameof(ItemCompiler));
    }

    void CopyVegetTreeModelProperties(CPlugVegetTreeModel source, CPlugVegetTreeModel target)
    {
        target.AngleMax_RotXZ_Deg = source.AngleMax_RotXZ_Deg;
        target.EnableRandomRotationY = source.EnableRandomRotationY;
        target.Force_No_Collision = source.Force_No_Collision;
        target.Impostor_AllPlanesVisible = source.Impostor_AllPlanesVisible;
        target.LodDistAtFov90 = source.LodDistAtFov90;
        target.PlaneComputeMode = source.PlaneComputeMode;
        target.PropagationAtlasGrid = source.PropagationAtlasGrid;
        target.References.PropagationBaseColor.Descriptor = source.References.PropagationBaseColor.Descriptor;
        target.References.PropagationNormal.Descriptor = source.References.PropagationNormal.Descriptor;
        target.PropagationConeHalfAngleDeg = source.PropagationConeHalfAngleDeg;
        target.PropagationEmissionPositions = source.PropagationEmissionPositions?.ToArray();
        target.PropagationEmissionSpawnRadius = source.PropagationEmissionSpawnRadius;
        target.PropagationEnable = source.PropagationEnable;
        target.PropagationGroundGenPointCount = source.PropagationGroundGenPointCount;
        target.PropagationLeafPerSecondCount = source.PropagationLeafPerSecondCount;
        target.PropagationLeafSize = source.PropagationLeafSize;
        target.ReceivesPSSM = source.ReceivesPSSM;
        target.ScaleVar01 = source.ScaleVar01;
        target.U01 = source.U01;
        target.U02 = source.U02;
        target.U05 = source.U05;
        target.U06 = source.U06;
    }

    ToolResult<object?> GetOrCreateItemAttachmentPoint(NormalizedItem item, NormalizedModel model, BuildSettings buildSettings, out SMetaPtr sPlacement)
    {
        var placementResult = CreateSPlacement(item, model, buildSettings);
        sPlacement = placementResult.Value;
        if (placementResult.IsFailure)
            return ToolResult.Fail(placementResult);

        return ToolResult.Success<object?>(null, nameof(ItemCompiler));
    }
    ToolResult<NPlugItemPlacement_SPlacement> CreateSPlacement(NormalizedItem item, NormalizedModel model, BuildSettings buildSettings)
    {
        var sPlacement = ItemPlacementUtils.CreateSPlacement(model.AttachmentPoint!, out var pos, out var rot);
        return ToolResult.Success(sPlacement, nameof(ItemCompiler));
    }

    ToolResult<object?> GetOrCreateItemAttachmentGroup(NormalizedItem item, NormalizedModel model, BuildSettings buildSettings, out SMetaPtr sPlacementGroup)
    {
        var sPlacementGroupResult = CreateSPlacementGroup(item, model, buildSettings);
        sPlacementGroup = sPlacementGroupResult.Value;
        if (sPlacementGroupResult.IsFailure)
            return ToolResult.Fail(sPlacementGroupResult);

        return ToolResult.Success<object?>(null, nameof(ItemCompiler));
    }
    ToolResult<NPlugItemPlacement_SPlacementGroup> CreateSPlacementGroup(NormalizedItem item, NormalizedModel model, BuildSettings buildSettings)
    {
        var sPlacementGroup = ItemPlacementUtils.CreateSPlacementGroup(model.AttachmentGroup.ToArray());
        return ToolResult.Success(sPlacementGroup, nameof(ItemCompiler));
    }

    CPlugMaterialUserInst ResolveCPlugMaterialUserInst(NormalizedItem item, MeshRef meshRef)
    {
        if (item.MaterialPool.TryGetValue(meshRef.MaterialKey, out var normMaterial) && normMaterial.MaterialUserInst != null)
            return normMaterial.MaterialUserInst;
        return GbxItemUtils.CreateErrorMat();
    }
    TextureSet ResolveTextureSet(NormalizedItem item, MeshRef meshRef)
    {
        if(item.MaterialPool.TryGetValue(meshRef.MaterialKey, out var normMaterial))
        {
            if(normMaterial.TextureSet != null)
                return normMaterial.TextureSet;
            if(normMaterial.TextureAssets != null)
            {
                var texAssets = normMaterial.TextureAssets;
                var textureSet = new TextureSet();
                if (!string.IsNullOrWhiteSpace(texAssets.ColorImage?.Path))
                {
                    // real path (links resolved) like the item output path, so the reference can be relative
                    textureSet.References.ColorImage.Descriptor = NodeRefUtils.CreateFile(texAssets.ColorImage.Path);
                }

                if (!string.IsNullOrWhiteSpace(texAssets.NormalImage?.Path))
                {
                    // real path (links resolved) like the item output path, so the reference can be relative
                    textureSet.References.NormalImage.Descriptor = NodeRefUtils.CreateFile(texAssets.NormalImage.Path);
                }

                if (!string.IsNullOrWhiteSpace(texAssets.RoughnessImage?.Path))
                {
                    // real path (links resolved) like the item output path, so the reference can be relative
                    textureSet.References.RoughnessImage.Descriptor = NodeRefUtils.CreateFile(texAssets.RoughnessImage.Path);
                }

                if (!string.IsNullOrWhiteSpace(texAssets.DiffuseBitmap?.Path))
                {
                    // real path (links resolved) like the item output path, so the reference can be relative
                    textureSet.References.U01.Descriptor = NodeRefUtils.CreateFile(texAssets.DiffuseBitmap.Path);
                }

                if (!string.IsNullOrWhiteSpace(texAssets.NormalBitmap?.Path))
                {
                    // real path (links resolved) like the item output path, so the reference can be relative
                    textureSet.References.U02.Descriptor = NodeRefUtils.CreateFile(texAssets.NormalBitmap.Path);
                }

                if (!string.IsNullOrWhiteSpace(texAssets.RoughnessBitmap?.Path))
                {
                    // real path (links resolved) like the item output path, so the reference can be relative
                    textureSet.References.U03.Descriptor = NodeRefUtils.CreateFile(texAssets.RoughnessBitmap.Path);
                }

                // material kind (0 bark, 1 leaf cards, 2 bark variant), see MaterialConfig.VegetMaterialKind
                textureSet.U09 = (byte)texAssets.ResolvedVegetMaterialKind;
                return textureSet;
            }

        }
        return GbxItemUtils.CreateEmptyTextureSet();
    }

    (MaterialId MaterialId, GameplayId GameplayId) ResolveGameplayPhysis(NormalizedMaterial normMat)
    {
        switch (normMat.Type)
        {
            case MaterialType.UserInstance:
                return (normMat.MaterialUserInst?.SurfacePhysicId ?? MaterialId.NotCollidable, normMat.MaterialUserInst?.SurfaceGameplayId ?? GameplayId.None);
            case MaterialType.TextureSet:
                return (normMat.TextureAssets?.SurfacePhysicsId ?? MaterialId.NotCollidable, normMat.TextureAssets?.SurfaceGameplayId ?? GameplayId.None);
            default:
                throw new NotImplementedException($"Material type {normMat.Type} not implemented in ResolveGameplayPhysis");
        }
    }
    sealed record MeshCollisionSource(NormalizedMesh Mesh, MaterialId MaterialId, GameplayId GameplayId);

    object ResolveCollisionSource(NormalizedItem item, Guid id, RefKind kind)
    {
        return kind switch
        {

            RefKind.Mesh => CreateMeshCollisionSource(item, (MeshRef)compileContext.GuidToRef[id]),
            RefKind.Shape => item.ShapePool[(compileContext.GuidToRef[id] as ShapeRef)!.ShapeKey],
            _ => throw new InvalidOperationException($"Unexpected RefKind {kind} in collision source"),
        };
    }

    // shapes carry their own surface ids, only meshes need the material lookup
    MeshCollisionSource CreateMeshCollisionSource(NormalizedItem item, MeshRef meshRef)
    {
        var physics = ResolveGameplayPhysis(item.MaterialPool[meshRef.MaterialKey]);
        return new MeshCollisionSource(item.MeshPool[meshRef.MeshKey], physics.MaterialId, physics.GameplayId);
    }

   
    void MergeIntoCollisionGeometry(IEnumerable<object> geometrySources, bool trigger, out List<Vec3> positions, out List<CPlugSurface.Mesh.Triangle> triangles)
    {
        //positions = new List<Vec3>();
        triangles = new List<CPlugSurface.Mesh.Triangle>();

        Dictionary<Vec3, int> positionMap = new Dictionary<Vec3, int>();

        foreach (var geometrySource in geometrySources)
        {
            ReadOnlySpan<Vec3> sourcePositions;
            ReadOnlySpan<int> sourceIndices;
            ReadOnlySpan<MaterialId> surfaceMaterialIds;
            ReadOnlySpan<GameplayId> surfaceGameplayIds;
            NormalizedMesh? normMesh = null;
            MeshCollisionSource? collisionSource = null;
            if (geometrySource is MeshCollisionSource meshSource)
            {
                normMesh = meshSource.Mesh;
                collisionSource = meshSource;
                sourcePositions = normMesh.Positions.AsSpan();
                sourceIndices = normMesh.Indices.AsSpan();
                surfaceMaterialIds = default;
                surfaceGameplayIds = default;
            }
            else if (geometrySource is NormalizedShape normShape)
            {
                sourcePositions = normShape.Positions.AsSpan();
                sourceIndices = normShape.Indices.AsSpan();
                surfaceMaterialIds = normShape.SurfaceMaterialIds.AsSpan();
                surfaceGameplayIds = normShape.SurfaceGameplayIds.AsSpan();
            }
            else
            {
                throw new InvalidOperationException($"Unexpected geometry source type: {geometrySource.GetType().Name}");
            }

            // vertices are added when a kept triangle uses them (skipped triangles leave none behind)
            var sourcePositionsArray = sourcePositions.ToArray();
            Dictionary<int, int> localPositionToGlobalPosition = new Dictionary<int, int>();
            int Global(int local)
            {
                if (localPositionToGlobalPosition.TryGetValue(local, out var mapped))
                    return mapped;
                var p = sourcePositionsArray[local];
                if (!positionMap.TryGetValue(p, out var globalIndex))
                {
                    globalIndex = positionMap.Count;
                    positionMap[p] = globalIndex;
                }
                localPositionToGlobalPosition[local] = globalIndex;
                return globalIndex;
            }

            for (int i = 0; i < sourceIndices.Length; i += 3)
            {
                MaterialId materialId = MaterialId.Concrete;
                if (!surfaceMaterialIds.IsEmpty)
                    materialId = surfaceMaterialIds[i / 3];
                else if (normMesh is not null)
                    materialId = collisionSource!.MaterialId;
                else
                    materialId = MaterialId.Concrete;
                GameplayId surfaceGameplayId = GameplayId.None;
                if (!surfaceGameplayIds.IsEmpty)
                    surfaceGameplayId = surfaceGameplayIds[i / 3];
                else if (normMesh is not null)
                    surfaceGameplayId = collisionSource!.GameplayId;
                else
                    surfaceGameplayId = GameplayId.None;

                // not collidable (water, decals, ...): no collision triangle at all, like Nadeo's shapes. Kept, the
                // game would take the triangle's physics from its surface slot and could make it collide.
                if (!trigger && materialId == MaterialId.NotCollidable)
                    continue;

                triangles.Add(new CPlugSurface.Mesh.Triangle
                {
                    Indices = new Int3(
                        Global(sourceIndices[i]),
                        Global(sourceIndices[i + 1]),
                        Global(sourceIndices[i + 2])),
                    SurfaceIndex = 0,
                    U02 = trigger ? (byte)0 : (byte)materialId,
                    U03 = trigger ? (byte)0 : (byte)surfaceGameplayId,
                });
            }
        }
        positions = positionMap.Keys.ToList();
    }
    private ShapeRole ResolveDestination(NormalizedItem item, (Guid Id, InstanceSettings Instance) i, ShapeRole meshRole)
    {
        if (i.Instance.ShapeRoleOverride is { } explicitDest)
            return explicitDest;

        return i.Instance.Kind switch
        {
            RefKind.Shape => (compileContext.GuidToRef[i.Id] as ShapeRef)!.Role switch
            {
                ShapeRole.Static => ShapeRole.Static,
                _ => ShapeRole.Dynamic,
            },
            _ => meshRole, // meshes default 
        };
    }


    void FinalizeKinematicConstraints(CGameItemModel itemModel)
    {
        if (compileContext.PendingConstraints.Count == 0)
            return;

        if (itemModel.EntityModel is NPlugItem_SVariantList variantList)
        {
            foreach (var v in variantList.Variants ?? [])
            {
                if (v.EntityModel is CPlugPrefab prefab)
                {
                    FinalizeKinematicConstraints(prefab);
                }
            }
        }
        else if (itemModel.EntityModel is CPlugPrefab prefab)
        {
            FinalizeKinematicConstraints(prefab);
        }

    }
    void FinalizeKinematicConstraints(CPlugPrefab root)
    {
        if (compileContext.PendingConstraints.Count == 0)
            return;

        var flatEnts = FlattenEnts(root).ToList();
        var dynaModelsInItem = new List<(CPlugPrefab prefab, EntRef ent, CPlugDynaObjectModel dynaModel)>();
        for (int i = 0; i < flatEnts.Count; i++)
        {
            if (flatEnts[i].entRef.Model is CPlugDynaObjectModel dynaModel)
                dynaModelsInItem.Add((flatEnts[i].parent, flatEnts[i].entRef, dynaModel));
        }

        var constraints = new List<(int dynaIndex, int parentIndex, PendingConstraint pending)>();
        for (int i = 0; i < dynaModelsInItem.Count; ++i)
        {
            if (!compileContext.PendingConstraints.TryGetValue(dynaModelsInItem[i].dynaModel, out var pendingConstraint))
                continue;

            // Ent1/Ent2 are indices into this prefab's dynas in flattened order (the game and ItemParser read them so).
            // The parent is the first dyna ent built from the parent cluster; -1 = no parent.
            int parentIndex = -1;
            if (pendingConstraint.ParentCluster is Guid parentCluster)
            {
                parentIndex = dynaModelsInItem.FindIndex(d =>
                    compileContext.DynaEntClusters.TryGetValue(d.ent, out var c) && c == parentCluster);
            }
            constraints.Add((i, parentIndex, pendingConstraint));
        }

        // parents first: a constraint whose parent dyna's constraint comes later in the ents crashed the game
        // (chained moving groups, TinyFactory Shell). Stable sort by chain depth keeps the dyna order otherwise.
        var parentOf = constraints.ToDictionary(c => c.dynaIndex, c => c.parentIndex);
        int Depth(int dynaIndex)
        {
            int depth = 0;
            for (int p = parentOf.GetValueOrDefault(dynaIndex, -1); p >= 0 && depth <= parentOf.Count; p = parentOf.GetValueOrDefault(p, -1))
                depth++;
            return depth;
        }

        foreach (var (i, parentIndex, pendingConstraint) in constraints.OrderBy(c => Depth(c.dynaIndex)))
        {
            var prefabParent = dynaModelsInItem[i].prefab;
            var kinematicConstraint = BuildKinematicConstraint(pendingConstraint);
            var kcParams = new NPlugDyna_SPrefabConstraintParams()
            {
                Ent1 = parentIndex,
                Ent2 = i,
                Pos1 = Vec3.Zero,
                Pos2 = Vec3.Zero,
            };
            var entRef = GbxItemUtils.CreateEntRef();
            entRef.Model = kinematicConstraint;
            entRef.Params = kcParams;
            prefabParent.Ents = [.. prefabParent.Ents, entRef];
        }
    }
    private IEnumerable<(CPlugPrefab parent, EntRef entRef)> FlattenEnts(CMwNod node)
    {
        if (node is CPlugPrefab prefab)
            foreach (var ent in prefab.Ents)
            {
                yield return (prefab, ent);
                foreach (var nested in FlattenEnts(ent.Model!))
                    yield return nested;
            }
    }
    NPlugDyna_SKinematicConstraint BuildKinematicConstraint(PendingConstraint pendingConstraint)
    {
        if (pendingConstraint.Constraint != null)
        {
            return pendingConstraint.Constraint;
        }
        else
        {
            return GbxTemplateLibrary.CreateKinematicConstraintTemplate().Value;
        }
    }

    void FinalizeWaypoints(CGameItemModel itemModel, NormalizedItem item)
    {
        if (compileContext.PendingWaypoints.Count == 0 && item.TriggerlessSpawn is null)
            return;

        if (itemModel.EntityModel is NPlugItem_SVariantList variantList)
        {
            foreach (var v in variantList.Variants ?? [])
            {
                if (v.EntityModel is CPlugPrefab prefab)
                {
                    FinalizeKinematicWaypoints(prefab);
                    AddTriggerlessSpawn(prefab, item);
                }
            }
        }
        else if (itemModel.EntityModel is CPlugPrefab prefab)
        {
            FinalizeKinematicWaypoints(prefab);
            AddTriggerlessSpawn(prefab, item);
        }
    }

    /// <summary>Start without waypoint trigger: only a spawn ent in the root prefab (valid in game, tested 2026-12-03).</summary>
    void AddTriggerlessSpawn(CPlugPrefab prefab, NormalizedItem item)
    {
        if (item.TriggerlessSpawn is not { } spawn)
            return;
        if (FlattenEnts(prefab).Any(e => e.entRef.Model is CPlugSpawnModel))
            return;
        var entRef = GbxItemUtils.CreateEntRef();
        entRef.Model = GbxItemUtils.CreateSpawnModel();
        entRef.Position = spawn.Position;
        entRef.Rotation = spawn.Rotation;
        prefab.Ents = [.. prefab.Ents ?? [], entRef];
    }

    void FinalizeKinematicWaypoints(CPlugPrefab root)
    {
        if (compileContext.PendingWaypoints.Count == 0)
            return;

        var flatEnts = FlattenEnts(root).ToList();
        var waypointsInItem = new List<(CPlugPrefab prefab, EntRef ent, NPlugTrigger_SWaypoint waypoint)>();
        for (int i = 0; i < flatEnts.Count; i++)
        {
            if (flatEnts[i].entRef.Model is NPlugTrigger_SWaypoint waypoint)
                waypointsInItem.Add((flatEnts[i].parent, flatEnts[i].entRef, waypoint));
        }

        for (int i = 0; i < waypointsInItem.Count; ++i)
        {
            var (prefabParent, _, waypoint) = waypointsInItem[i];

            if (!compileContext.PendingWaypoints.TryGetValue(waypoint, out var pendingWaypoint))
                continue;
            if (prefabParent.Ents.Any(e => e.Model is CPlugSpawnModel))
                continue;
            var spawnModel = GbxItemUtils.CreateSpawnModel();

            var entRef = GbxItemUtils.CreateEntRef();
            entRef.Model = spawnModel;
            entRef.Position = pendingWaypoint.SpawnPosition ?? Vec3.Zero;
            entRef.Rotation = pendingWaypoint.SpawnRotation ?? Quaternion.Identity;

            prefabParent.Ents = [.. prefabParent.Ents, entRef];
        }
    }

    void FinalizePodium(CGameItemModel itemModel, NormalizedItem normalizedItem)
    {
        if(normalizedItem.ModelPool.Any(m=>m.Value.AttachmentPoint?.Definition.Options.Any(o=>o.TryGetValue("Type", out var type) && type == "Podium") == true) || 
            normalizedItem.ModelPool.Any(m=>m.Value.AttachmentGroup.Any(g=>g.Definition.Options.Any(o=>o.TryGetValue("Type", out var type) && type == "Podium") == true)) == true)
            ItemPodiumCreator.CreatePodiumClipList(itemModel);
    }


    private string ComputeContentKey(NormalizedItem item, int modelKey, Guid entityId, BuildSettings settings)
    {
        var model = item.ModelPool[modelKey];

        return model.Type switch
        {
            ModelType.Container => ComputeContainerKey(item, model, modelKey, settings),
            ModelType.Variant_List => ComputeVariantListKey(item, model, modelKey, settings),
            _ => ComputeLeafKey(item, model, modelKey, settings), // NEW — leaves DO need a key for container-parent purposes
        };
    }
    private string ComputeContainerKey(NormalizedItem item, NormalizedModel model, int modelKey, BuildSettings settings)
    {
        var childKeys = model.Children
            .Select(c => $"{c.Position}|{c.Rotation}|{ComputeContentKey(item, c.ModelKey, c.Id, settings)}");
        return $"container:{modelKey}:[{string.Join(";", childKeys)}]";
    }

    private string ComputeVariantListKey(NormalizedItem item, NormalizedModel model, int modelKey, BuildSettings settings)
    {
        var variantKeys = model.Variants.Select(v => ComputeContentKey(item, v.ModelKey, v.Id, settings));
        return $"variantlist:{modelKey}:[{string.Join(";", variantKeys)}]";
    }
    private string ComputeLeafKey(NormalizedItem item, NormalizedModel model, int modelKey, BuildSettings settings)
    {
        var instanceIds = model.Meshes.Select(m => m.Id).Concat(model.Shapes.Select(s => s.Id)).Concat(model.Lights.Select(l => l.Id)).ToList();
        var byCluster = instanceIds
            .Select(id => (Id: id, Settings: settings.Instances[id]))
            .Where(i => i.Settings.Enabled)
            .GroupBy(i => i.Settings.ClusterKey)
            .OrderBy(g => g.Key); // stable order across calls

        var clusterKeys = byCluster.Select(g => ComputeClusterContentKey(g.Key, g.ToList(), settings.Clusters[g.Key], settings));
        return $"leaf:{modelKey}:[{string.Join(";", clusterKeys)}]";
    }

    private string ComputeClusterContentKey(Guid clusterKey, List<(Guid Id, InstanceSettings Settings)> instances,
        ClusterSettings cluster, BuildSettings settings)
    {
        var identityPart = cluster.Detached ? $":cluster={clusterKey}" : "";

        var parts = instances.OrderBy(i => i.Id).Select(i =>
            $"{i.Id}:{i.Settings.Enabled}:{i.Settings.Visible}:{i.Settings.Collidable}:{i.Settings.LODMaskOverride}");

        return $"cluster{identityPart}:{cluster.Type}:" +
               $"{cluster.WaypointType}:" +
               $"{cluster.WaypointNoRespawn}:" +
               $"{cluster.TriggerGameplayId}:" +
               $"{string.Join(",", cluster.VegetTreeModel?.TextureNames ?? [])}:" +
               $"{string.Join(",", cluster.LODDistances)}:" +
               $"[{string.Join(";", parts)}]";
    }

    private string ComputeSolidMeshKey(List<(Guid Id, InstanceSettings Instance)> visibleInstances)
    {
        var parts = visibleInstances
            .Select(ComputeSolidMeshInstanceKey)
            .OrderBy(p => p, StringComparer.Ordinal);

        return $"solidmesh:[{string.Join(";", parts)}]";
    }

    private string ComputeSolidMeshInstanceKey((Guid Id, InstanceSettings Instance) instance)
    {
        var refBase = compileContext.GuidToRef[instance.Id];
        var lodMask = refBase is MeshRef meshRef
            ? instance.Instance.LODMaskOverride ?? meshRef.LODMask
            : instance.Instance.LODMaskOverride ?? 0;

        return refBase switch
        {
            MeshRef mr => $"mesh:{mr.MeshKey}:lod={lodMask}:lm={FormatNullableFloat(instance.Instance.LightmapSizeOverride)}",
            ShapeRef sr => $"shape:{sr.ShapeKey}:lod={lodMask}",
            LightRef lr => $"light:{lr.LightKey}:type={instance.Instance.LightTypeOverride}:pos={FormatVector3(lr.Position)}:rot={FormatQuaternion(lr.Rotation)}",
            _ => throw new InvalidOperationException($"Unknown RefBase type: {refBase.GetType().Name}")
        };
    }

    private string ComputeIndexedTrianglesKey(RefBase refBase)
    {
        return refBase switch
        {
            MeshRef mr => $"mesh:{mr.MeshKey}",
            ShapeRef sr => $"shape:{sr.ShapeKey}",
            LightRef lr => $"light:{lr.LightKey}",
            _ => throw new InvalidOperationException($"Unknown RefBase type: {refBase.GetType().Name}")
        };
    }

    private string ComputeSurfaceKey(List<(Guid Id, InstanceSettings Instance)> collidableInstances)
        => ComputeSurfaceKey(collidableInstances, Vec3.Zero, false);
    private string ComputeSurfaceKey(List<(Guid Id, InstanceSettings Instance)> collidableInstances, Vec3 gameplayMainDir, bool trigger)
    {
        var parts = collidableInstances
            .Select(i => ComputeCollisionSourceKey(i.Id, i.Instance.Kind))
            .OrderBy(s => s, StringComparer.Ordinal);

        return $"surface:{trigger}:dir={FormatVec3(gameplayMainDir)}:[{string.Join(",", parts)}]";
    }

    private string ComputeCollisionSourceKey(Guid id, RefKind kind)
    {
        var refBase = compileContext.GuidToRef[id];

        return kind switch
        {
            RefKind.Mesh when refBase is MeshRef mr => $"mesh:{mr.MeshKey}",
            RefKind.Shape when refBase is ShapeRef sr => $"shape:{sr.ShapeKey}",
            _ => throw new InvalidOperationException($"Unexpected RefKind {kind} in collision source key"),
        };
    }

    private static string FormatNullableFloat(float? value)
        => value.HasValue ? value.Value.ToString("R", CultureInfo.InvariantCulture) : "-";

    private static string FormatVec3(Vec3 value)
        => $"{value.X.ToString("R", CultureInfo.InvariantCulture)},{value.Y.ToString("R", CultureInfo.InvariantCulture)},{value.Z.ToString("R", CultureInfo.InvariantCulture)}";

    private static string FormatVector3(Vector3 value)
        => $"{value.X.ToString("R", CultureInfo.InvariantCulture)},{value.Y.ToString("R", CultureInfo.InvariantCulture)},{value.Z.ToString("R", CultureInfo.InvariantCulture)}";

    private static string FormatQuaternion(Quaternion value)
        => $"{value.X.ToString("R", CultureInfo.InvariantCulture)},{value.Y.ToString("R", CultureInfo.InvariantCulture)},{value.Z.ToString("R", CultureInfo.InvariantCulture)},{value.W.ToString("R", CultureInfo.InvariantCulture)}";


    string ResolveAuthor(NormalizedItem item)
        => !string.IsNullOrWhiteSpace(_settings.Author) ? _settings.Author
            : !string.IsNullOrWhiteSpace(item.Author) ? item.Author
            : DefaultAuthor;

    void FillItemData(CGameItemModel item, NormalizedItem normalizedItem, BuildSettings buildSettings)
    {
        item.Name = string.IsNullOrWhiteSpace(normalizedItem.Name) ? "New Item" : normalizedItem.Name;
        ChunkSafeItemOperations.SetIcon(item, normalizedItem.Icon, normalizedItem.IconWebP);
        item.Description = string.IsNullOrWhiteSpace(normalizedItem.Description) ? "No Description" : normalizedItem.Description;
        item.Ident = new Ident("", 26, ResolveAuthor(normalizedItem));
        ItemMark.AddChunk(item, _markText);
        item.ItemFlags = normalizedItem.ItemFlags;
        if ((int)item.ItemFlags == 1)
            item.ItemFlags = EItemFlags.None;
        item.DefaultPlacement = normalizedItem.PlacementParam ?? GbxTemplateLibrary.CreatePlacementParamTemplate();
        if (item.EntityModel is CPlugPrefab prefab)
            prefab.FileWriteTime = ItemMark.WriteTime();

        if (buildSettings.Clusters.Any(c => c.Value.WaypointType.HasValue))
        {
            var waypointType = buildSettings.Clusters.FirstOrDefault(c => c.Value.WaypointType.HasValue).Value.WaypointType;
            if (waypointType.HasValue)
                item.WaypointType = (EWaypointType)waypointType.Value;
        }
        else
        {
            // a Start may have only a spawn and no waypoint trigger
            item.WaypointType = normalizedItem.TriggerlessSpawn is not null ? EWaypointType.Start : EWaypointType.None;
        }
    }

    //-----------------------
    // MeshModeler
    internal record CrystalCompileContext(
        List<CPlugCrystal.Layer> Layers,
        List<CPlugCrystal.Material> Materials,
        Dictionary<CPlugMaterialUserInst, CPlugMaterialUserInst> MaterialMap,
        List<int> SmoothingGroups,
        CPlugMaterialUserInst ErrorMat);

    CPlugCrystal BuildCrystal(NormalizedItem item, EntityRefBase entity, BuildSettings buildSettings)
    {
        var model = item.ModelPool[entity.ModelKey];

        var context = new CrystalCompileContext(new(), new(), new(), new(), GbxItemUtils.CreateErrorMat());
        BuildEntityCrystal(item, entity, Vector3.Zero, Quaternion.Identity, buildSettings, context);

        // Start without trigger: a spawn layer without trigger layer (valid in game, tested 2026-12-03)
        if (item.TriggerlessSpawn is { } triggerlessSpawn && !context.Layers.Any(l => l is CPlugCrystal.SpawnPositionLayer))
        {
            var spawnLayer = BuildSpawnLayer(triggerlessSpawn.Position, triggerlessSpawn.Rotation);
            spawnLayer.Mask = context.Layers.Select(l => new CPlugCrystal.PartInLayer { GroupIndex = 0, LayerId = l.LayerId }).ToArray();
            spawnLayer.LayerId = $"Layer{context.Layers.Count}";
            spawnLayer.LayerName = "Spawn Position";
            context.Layers.Add(spawnLayer);
        }

        CPlugCrystal crystal = GbxTemplateLibrary.CreateCPlugCrystalTemplate().Value;
        crystal.Layers = context.Layers;
        crystal.Materials = context.Materials;
        crystal.FaceSmoothingGroupIndices = context.SmoothingGroups.ToArray();

        // Chunk09003006 keeps its own lightmap coords (template data is stale). Size them to the new
        // vertex count so the chunk regenerates them from Face.Vertex.LightmapCoord on write.
        var lightmapChunk = crystal.Chunks.Get<CPlugCrystal.Chunk09003006>();
        if (lightmapChunk is not null)
        {
            var vertexCount = crystal.Layers.OfType<CPlugCrystal.GeometryLayer>()
                .Where(l => l.IsEnabled && l.IsVisible)
                .Select(l => l.Crystal)
                .OfType<CPlugCrystal.Crystal>()
                .SelectMany(c => c.Faces)
                .Sum(f => f.Vertices.Length);
            if (lightmapChunk.Version >= 2)
            {
                lightmapChunk.LightmapCoords = new Vec2[1];
                lightmapChunk.LightmapCoordIndices = new int[vertexCount];
            }
            else
            {
                lightmapChunk.LightmapCoords = new Vec2[vertexCount];
            }
        }
        return crystal;
    }

    void BuildEntityCrystal(NormalizedItem item,
        EntityRefBase entity,
        Vector3 parentPosition,
        Quaternion parentRotation,
        BuildSettings buildSettings,
        CrystalCompileContext context)
    {
        var model = item.ModelPool[entity.ModelKey];
        switch (model.Type)
        {
            case ModelType.Container:
                BuildPrefabCrystal(item, model.Children, parentPosition, parentRotation, buildSettings, context);
                break;
            case ModelType.Variant_List:
                BuildVariantListCrystal(item, model.Variants, parentPosition, parentRotation, buildSettings, context);
                break;
            default:
                BuildLeafCrystal(item, model, parentPosition, parentRotation, buildSettings, context);
                break;
        }

    }
    void BuildPrefabCrystal(NormalizedItem item,
        List<EntityRef> children,
        Vector3 parentPosition,
        Quaternion parentRotation,
        BuildSettings buildSettings,
        CrystalCompileContext context)
    {
        foreach (var ent in children)
        {
            var (globalPosition, globalRotation) = CalculateGlobalTransforms(ent, parentPosition, parentRotation);
            BuildEntityCrystal(item, ent, globalPosition, globalRotation, buildSettings, context);
        }
    }
    void BuildVariantListCrystal(NormalizedItem item,
        List<NormalizedVariant> variants,
        Vector3 parentPosition,
        Quaternion parentRotation,
        BuildSettings buildSettings,
        CrystalCompileContext context)
    {
        foreach (var variant in variants)
        {
            BuildEntityCrystal(item, variant, parentPosition, parentRotation, buildSettings, context);
        }
    }

    void BuildLeafCrystal(
        NormalizedItem item,
        NormalizedModel model,
        Vector3 parentPosition,
        Quaternion parentRotation,
        BuildSettings settings,
        CrystalCompileContext context)
    {
        var instanceIds = model.Meshes.Select(m => m.Id)
            .Concat(model.Shapes.Select(s => s.Id))
            .Concat(model.Lights.Select(l => l.Id));

        var instances = instanceIds
            .Select(id => (Id: id, Settings: settings.Instances[id]))
            .Where(i => i.Settings.Enabled)
            .ToList();

        var byCluster = instances.GroupBy(i => i.Settings.ClusterKey).ToList();

        foreach (var cluster in byCluster)
        {
            BuildLayers(item, cluster.ToList(), settings.Clusters[cluster.Key], parentPosition, parentRotation, settings, context);
        }

    }

    void BuildLayers(
        NormalizedItem item,
        List<(Guid Id, InstanceSettings Instance)> instances,
        ClusterSettings cluster,
        Vector3 parentPosition,
        Quaternion parentRotation,
        BuildSettings settings,
        CrystalCompileContext context)
    {
        foreach (var instance in instances)
        {
            if (instance.Instance.Kind == RefKind.Light)
                continue;
            var refBase = compileContext.GuidToRef[instance.Id];
            MeshRef? meshRef = refBase as MeshRef;
            NormalizedMesh? mesh = meshRef != null ? item.MeshPool[meshRef.MeshKey] : null;
            ShapeRef? shapeRef = refBase as ShapeRef;
            NormalizedShape? shape = shapeRef != null ? item.ShapePool[shapeRef.ShapeKey] : null;

            CPlugMaterialUserInst baseMaterialInstance;
            if (mesh != null)
                baseMaterialInstance = ResolveCPlugMaterialUserInst(item, meshRef!);
            else
                baseMaterialInstance = ObjectCloner.DeepCloneObject(context.ErrorMat)!;

            if (!context.MaterialMap.TryGetValue(baseMaterialInstance, out var materialInstance))
            {
                context.MaterialMap[baseMaterialInstance] = materialInstance = ObjectCloner.DeepCloneObject(baseMaterialInstance)!;
            }

            var material = new CPlugCrystal.Material
            {
                MaterialUserInst = materialInstance,
                MaterialName = string.Empty,
            };

            CPlugCrystal.Layer layer = null!;
            int layerIndex = context.Layers.Count;
            if (cluster.Type == ModelType.Trigger_Special || cluster.Type == ModelType.Trigger_Waypoint)
            {
                CPlugCrystal.TriggerLayer triggerLayer = BuildTriggerLayer(item, instance, material, parentPosition, parentRotation);
                triggerLayer.Crystal!.MaxMaterialIndex = layerIndex;
                layer = triggerLayer;
                foreach (var face in triggerLayer.Crystal!.Faces)
                    face.MaterialIndex = context.Materials.Count;
            }
            else
            {
                CPlugCrystal.GeometryLayer geometryLayer;
                if (mesh != null)
                {
                    geometryLayer = BuildGeometryLayer(
                        item,
                        instance,
                        cluster.LODDistances,
                        material,
                        parentPosition,
                        parentRotation);
                }
                else if (shape != null)
                {
                    geometryLayer = BuildGeometryLayer(
                        item,
                        instance,
                        cluster.LODDistances,
                        material,
                        parentPosition,
                        parentRotation);
                    materialInstance.SurfacePhysicId = shape.SurfaceMaterialIds.FirstOrDefault(MaterialId.Concrete);
                    materialInstance.SurfaceGameplayId = shape.SurfaceGameplayIds.FirstOrDefault(GameplayId.None);

                }
                else
                    continue;
                foreach (var face in geometryLayer.Crystal!.Faces)
                    face.MaterialIndex = context.Materials.Count;
                context.SmoothingGroups.AddRange(
                    geometryLayer.Crystal!.Faces.Select(_ =>
                    {
                        if (meshRef is null)
                            return 0;
                        if (instance.Instance.SmoothingGroupOverride.HasValue)
                            return instance.Instance.SmoothingGroupOverride.Value;
                        if (meshRef.SmoothingGroup.HasValue)
                            return meshRef.SmoothingGroup.Value;
                        return 0;
                    }));

                geometryLayer.Crystal!.MaxMaterialIndex = layerIndex;
                geometryLayer.IsVisible = instance.Instance.Visible;
                geometryLayer.Collidable = instance.Instance.Collidable;

                layer = geometryLayer;
            }
     

            context.Materials.Add(material);
            layer.LayerId = $"Layer{layerIndex}";
            context.Layers.Add(layer);
        }

        if (cluster.Type == ModelType.Trigger_Waypoint &&
              (cluster.WaypointType == EWaypointType.Checkpoint || cluster.WaypointType == EWaypointType.Start || cluster.WaypointType == EWaypointType.StartFinish))
        {
            var layerCount = context.Layers.Count;
            var spawnLayer = BuildSpawnLayer(cluster, parentPosition, parentRotation);
            List<CPlugCrystal.PartInLayer> parts = [];
            for (int i = 0; i < layerCount; ++i)
            {
                parts.Add(new CPlugCrystal.PartInLayer() { GroupIndex = 0, LayerId = context.Layers[i].LayerId });
            }

            spawnLayer.Mask = parts.ToArray();
            spawnLayer.LayerId = $"Layer{layerCount}";
            spawnLayer.LayerName = $"Spawn Position";

            context.Layers.Add(spawnLayer);
        }
    }
    CPlugCrystal.GeometryLayer BuildGeometryLayer(
        NormalizedItem item,
        (Guid Id, InstanceSettings Instance) instance,
        float[] lodDistances,
        CPlugCrystal.Material material,
        Vector3 parentPosition,
        Quaternion parentRotation)
    {
        var refBase = compileContext.GuidToRef[instance.Id];
        int? lodMask = null;
        string name = "";
        Vec3[] positions = null!;
        int[] indices = null!;
        Vec2[]? texCoords = null;
        Vec2[]? lightmapCoords = null;
        if (refBase is MeshRef meshRef)
        {
            var mesh = item.MeshPool[meshRef.MeshKey];
            lodMask = instance.Instance.LODMaskOverride.HasValue ? instance.Instance.LODMaskOverride.Value : meshRef!.LODMask;
            name = mesh.Name;
            positions = mesh.Positions;
            indices = mesh.Indices;
            texCoords = mesh.TexCoords0;
            lightmapCoords = mesh.LightmapCoords;
        }
        else if (refBase is ShapeRef shapeRef)
        {
            var shape = item.ShapePool[shapeRef.ShapeKey];
            positions = shape.Positions;
            indices = shape.Indices;
        }

        var layer = GbxTemplateLibrary.CreateGeometryLayerTemplate().Value;
        bool isLod = lodMask.HasValue ? !LODUtils.IsVisibleInAllLods(lodMask.Value, lodDistances.Length + 1) : false;
        layer.LayerName = $"Geometry {name}{(isLod ? " LOD-" + LodMaskToString(lodMask!.Value, lodDistances.Length + 1) : "")}";

        var crystal = GbxTemplateLibrary.CreateGeometryCrystalTemplate().Value;

        var localPositions = WeldPositions(positions, out var remap);

        // transform to global space
        crystal.Positions = localPositions.Select(p => (parentPosition + Vector3.Transform(p, parentRotation)).ToVec3()).ToArray();

        var group = crystal.Groups[0];
        group.Name = "part";
        crystal.Groups = [group];

        var faces = new List<CPlugCrystal.Face>();

        for (int i = 0; i < indices.Length; i += 3)
        {
            var vertices = new CPlugCrystal.Vertex[3];

            for (int v = 0; v < 3; v++)
            {
                var idx = indices[i + v];
                var texCoord = texCoords != null ? texCoords[idx] : Vec2.Zero;
                var lightmap = lightmapCoords != null ? lightmapCoords[idx] : Vec2.Zero;

                // always quantizing lightmap coord because gbx reader/writer also always does this
                lightmap = QuantizeLightmapCoord(lightmap);

                vertices[v] = new CPlugCrystal.Vertex(remap[idx], texCoord, lightmap);
            }

            faces.Add(new CPlugCrystal.Face(vertices, group, material, null));
        }

        crystal.Faces = faces.ToArray();
        layer.Crystal = crystal;
        return layer;
    }

    string LodMaskToString(int lodMask, int lodCount)
    {
        return Convert.ToString(lodMask, 2).PadLeft(lodCount, '0');
    }

    CPlugCrystal.TriggerLayer BuildTriggerLayer(
        NormalizedItem item,
        (Guid Id, InstanceSettings Instance) instance,
        CPlugCrystal.Material material,
        Vector3 parentPosition,
        Quaternion parentRotation)
    {
        var refBase = compileContext.GuidToRef[instance.Id];

        string name = "";
        Vec3[] positions = null!;
        int[] indices = null!;

        if (refBase is MeshRef meshRef)
        {
            var mesh = item.MeshPool[meshRef.MeshKey];
            name = mesh.Name;
            positions = mesh.Positions;
            indices = mesh.Indices;

        }
        else if (refBase is ShapeRef shapeRef)
        {
            var shape = item.ShapePool[shapeRef.ShapeKey];
            positions = shape.Positions;
            indices = shape.Indices;
        }

        var layer = GbxTemplateLibrary.CreateTriggerLayerTemplate().Value;
        layer.LayerName = $"Trigger {name}";
        var crystal = GbxTemplateLibrary.CreateTriggerCrystalTemplate().Value;

        var localPositions = WeldPositions(positions, out var remap);
        // transform to global space
        crystal.Positions = localPositions.Select(p => (parentPosition + Vector3.Transform(p, parentRotation)).ToVec3()).ToArray();

        var group = crystal.Groups[0];
        group.Name = "part";
        crystal.Groups = [group];

        var faces = new List<CPlugCrystal.Face>();

        for (int i = 0; i < indices.Length; i += 3)
        {
            var vertices = new CPlugCrystal.Vertex[3];

            for (int v = 0; v < 3; v++)
            {
                var idx = indices[i + v];
                var texCoord = Vec2.Zero;
                var lightmap = Vec2.Zero;

                // always quantizing lightmap coord because gbx reader/writer also always does this
                lightmap = QuantizeLightmapCoord(lightmap);

                vertices[v] = new CPlugCrystal.Vertex(remap[idx], texCoord, lightmap);
            }

            faces.Add(new CPlugCrystal.Face(vertices, group, material, null));
        }

        crystal.Faces = faces.ToArray();
        layer.Crystal = crystal;
        return layer;
    }

    CPlugCrystal.SpawnPositionLayer BuildSpawnLayer(ClusterSettings cluster, Vector3 parentPosition, Quaternion parentRotation)
    {
        var localSpawnRotation = cluster.WaypointSpawnRotation.HasValue ? cluster.WaypointSpawnRotation.Value : Quaternion.Identity;
        var localSpawnPosition = cluster.WaypointSpawnPosition.HasValue ? cluster.WaypointSpawnPosition.Value : Vector3.Zero;
        return BuildSpawnLayer(parentPosition + Vector3.Transform(localSpawnPosition, parentRotation), parentRotation * localSpawnRotation);
    }

    static CPlugCrystal.SpawnPositionLayer BuildSpawnLayer(Vector3 globalSpawnPosition, Quaternion globalSpawnRotation)
    {
        var layer = new CPlugCrystal.SpawnPositionLayer();
        layer.Ver = 2;
        layer.CrystalEnabled = false;
        layer.ModifierVersion = 0;
        layer.SpawnPositionVersion = 1;

        var pitchYawRoll = globalSpawnRotation.ToPitchYawRoll();
        layer.HorizontalAngle = pitchYawRoll.Y * MathUtils.Rad2Deg;
        layer.VerticalAngle = pitchYawRoll.X * MathUtils.Rad2Deg;
        layer.RollAngle = pitchYawRoll.Z * MathUtils.Rad2Deg;
        layer.SpawnPosition = globalSpawnPosition;

        return layer;
    }



    Vec3[] WeldPositions(Vec3[] positions, out int[] remap)
    {
        var unique = new List<Vec3>(positions.Length);
        var indexMap = new Dictionary<Vec3, int>(positions.Length);
        remap = new int[positions.Length];

        for (int i = 0; i < positions.Length; i++)
        {
            var p = positions[i];
            if (!indexMap.TryGetValue(p, out int newIdx))
            {
                newIdx = unique.Count;
                unique.Add(p);
                indexMap[p] = newIdx;
            }
            remap[i] = newIdx;
        }

        return [.. unique];
    }
    Vec2 QuantizeLightmapCoord(Vec2 coord)
    {
        return new Vec2((ushort)MathF.Round(coord.X * ushort.MaxValue) / (float)ushort.MaxValue,
            (ushort)MathF.Round(coord.Y * ushort.MaxValue) / (float)ushort.MaxValue);
    }

    (Vector3 position, Quaternion rotation) CalculateGlobalTransforms(
        EntityRef entityRef,
        Vector3 parentPosition,
        Quaternion parentRotation)
    {
        Vector3 globalPosition =
            parentPosition + Vector3.Transform(entityRef.Position, parentRotation);

        Quaternion globalRotation =
            parentRotation * entityRef.Rotation;

        return (globalPosition, globalRotation);
    }


    // -----------------------
    // CommonEntityModel
    bool CanConvertToCommonEntityModel(NormalizedItem item, BuildSettings buildSettings, CompileOptions compileOptions)
    {
        if (buildSettings.Variants.Count > 0)
            return false;
        int staticClusterCount = 0;
        int triggerClusterCount = 0;
        HashSet<float> lodDistances = [];

        HashSet<Guid> checkedClusters = [];

        if (buildSettings.Clusters.Any(c => c.Value.Type == ModelType.ItemAttachmentGroup || c.Value.Type == ModelType.ItemAttachmentPoint))
            return false;
        if(buildSettings.Clusters.Any(c=>c.Value.Type == ModelType.Variant_List))
            return false;
        if (buildSettings.Clusters.Any(c => c.Value.Type == ModelType.ParticleFx))
            return false; // fx systems only exist as prefab ents
        if (buildSettings.Clusters.Any(c => c.Value.Type == ModelType.PlacementPatch))
            return false; // placement patches only exist as prefab ents
        if (buildSettings.Clusters.Any(c => c.Value.Type == ModelType.ExternalPart))
            return false; // the common entity model merges geometry, shared parts are only references

        foreach(var instance in buildSettings.Instances)
        {
            if (!instance.Value.Enabled)
                continue;

            if (checkedClusters.Contains(instance.Value.ClusterKey))
                continue;            
            checkedClusters.Add(instance.Value.ClusterKey);

            var cluster = buildSettings.Clusters[instance.Value.ClusterKey];

            if (cluster.Type != ModelType.Static && cluster.Type != ModelType.Container && cluster.Type != ModelType.Trigger_Waypoint)
                return false;

            else if (cluster.Type == ModelType.Trigger_Waypoint)
                triggerClusterCount++;
            else
                staticClusterCount++;

            if (lodDistances.Count == 0)
                lodDistances = cluster.LODDistances.ToHashSet();
            else if (!lodDistances.SequenceEqual(cluster.LODDistances))
                return false;

            if (cluster.WaypointNoRespawn.HasValue && cluster.WaypointNoRespawn.Value)
                return false; // no respawn not possible with simple item

        }

        if (staticClusterCount > 1 && !compileOptions.Optimization.HasFlag(ItemCompilerOptimization.AllowMerging))
            return false;
        if (triggerClusterCount > 1 && !compileOptions.Optimization.HasFlag(ItemCompilerOptimization.AllowMerging))
            return false;

        return true;
    }

    ToolResult<CGameItemModel> ConvertToCommonEntityModel(NormalizedItem item, CPlugPrefab prefab, BuildSettings buildSettings)
    {
        var entities = ExtractEntities(prefab, Vector3.Zero, Quaternion.Identity).ToList();
        var commonEntityModel = GbxTemplateLibrary.CreateCommonItemEntityModelTemplate().Value;

        commonEntityModel.StaticObject!.Mesh = CreateEmptySolid2Model(item);

        var surface = GbxTemplateLibrary.CreateSurfaceTemplate().Value;
        var surfMesh = GbxTemplateLibrary.CreateSurfaceMeshTemplate().Value;
        surfMesh.Vertices = [];
        surfMesh.Triangles = [];
        surface.Surf = surfMesh;
        ChunkSafeItemOperations.SetSurfaceGameplayId(surface, 0u);
        bool hasTriggerShape = false;

        foreach (var entity in entities)
        {
            if(entity.ent.Model is CPlugStaticObjectModel staticObject)
            {
                var result = TransformAndMergeStaticObject(commonEntityModel.StaticObject, staticObject, entity.position, entity.rotation);
                if (result.IsFailure)
                    return ToolResult.Fail(result);
            }
            else if(entity.ent.Model is NPlugTrigger_SWaypoint waypoint)
            {
                hasTriggerShape = true;
                var result = TransformAndMergeWaypoint(surface, waypoint, entity.position, entity.rotation);
                if (result.IsFailure)
                    return ToolResult.Fail(result);
            }
        }

        if (!commonEntityModel.StaticObject.Mesh.Visuals!.Any())
            commonEntityModel.StaticObject.Mesh = null;
        else if (commonEntityModel.StaticObject.Mesh.CustomMaterials?.Length > 0)
            commonEntityModel.StaticObject.Mesh.Materials = null;

        if (IsMeshCollidable(buildSettings))
        {
            commonEntityModel.StaticObject.IsMeshCollidable = true;
            commonEntityModel.StaticObject.Shape = null;
        }
        else
        {
            commonEntityModel.StaticObject.IsMeshCollidable = false;
        }

        Iso4 waypointSpawn = Iso4.Identity;
        if (hasTriggerShape)
        {
            commonEntityModel.TriggerShape = surface;
            if(compileContext.PendingWaypoints.Count(pw=>pw.Value.SpawnPosition.HasValue) > 0)
            {
                var pendingWaypoint = compileContext.PendingWaypoints.First(pw=>pw.Value.SpawnPosition.HasValue);
                // the game reads SpawnLoc's rotation transposed (= inverse) compared to the prefab spawn quaternion and the
                // crystal spawn angles (tested in game 2026-12-03: yaw/pitch/roll came out mirrored), so write the inverse
                waypointSpawn = Iso4Utils.IsoFromTransform(pendingWaypoint.Value.SpawnPosition!.Value!, Quaternion.Conjugate(pendingWaypoint.Value.SpawnRotation!.Value!));
            }
        }
        else if (item.TriggerlessSpawn is { } triggerlessSpawn)
        {
            // Start without trigger: SpawnLoc only, TriggerShape stays null (valid in game, tested 2026-12-03)
            waypointSpawn = Iso4Utils.IsoFromTransform(triggerlessSpawn.Position, Quaternion.Conjugate(triggerlessSpawn.Rotation));
        }
        //commonEntityModel.GetChunk<CGameCommonItemEntityModel.Chunk2E027000>().U03 = waypointSpawn;

        // TODO:
        commonEntityModel.SpawnLoc = waypointSpawn;

        var itemModel = CreateItemTemplate();
       

        itemModel.Value.EntityModel = commonEntityModel;

        return ToolResult.Success(itemModel.Value, nameof(ItemCompiler));
    }
    IEnumerable<(Vector3 position, Quaternion rotation, EntRef ent)> ExtractEntities(CPlugPrefab prefab, Vector3 parentPosition, Quaternion parentRotation)
    {
        foreach (var ent in prefab.Ents)
        {
            var globalPosition = parentPosition + Vector3.Transform(ent.Position, parentRotation);
            var globalRotation = parentRotation * ent.Rotation.ToQuaternion();
            if (ent.Model is CPlugPrefab nestedPrefab)
            {
                foreach (var nested in ExtractEntities(nestedPrefab, globalPosition, globalRotation))
                {
                    yield return nested;
                }
            }
            else
                yield return (globalPosition, globalRotation, ent);
        }
    }

    bool IsMeshCollidable(BuildSettings buildSettings)
    {
        foreach(var cluster in buildSettings.Clusters)
        {
            if (cluster.Value.Type == ModelType.Trigger_Waypoint)
                continue;
            if (cluster.Value.GameplayMainDir.HasValue && cluster.Value.GameplayMainDir.Value != new Vector3(0, 0, 1))
                return false;
            foreach(var instance in buildSettings.Instances.Where(i=>i.Value.ClusterKey == cluster.Key))
            {
                if(!instance.Value.Visible || !instance.Value.Collidable)
                {
                    return false;
                }
                // Mesh collision only uses the Solid2's first LOD. A collidable mesh missing from it
                // would lose its collision, so build an explicit shape instead (it contains all LODs).
                if (!IsInFirstLod(instance.Key, instance.Value))
                {
                    return false;
                }
            }
        }
        return true;
    }

    // Same mask resolution as the ShadedGeom LodMask (bit 0 = the Solid2's first LOD).
    bool IsInFirstLod(Guid instanceId, InstanceSettings instance)
    {
        var lodMask = compileContext.GuidToRef.TryGetValue(instanceId, out var refBase) && refBase is MeshRef meshRef
            ? instance.LODMaskOverride ?? meshRef.LODMask
            : instance.LODMaskOverride ?? 0;
        return LODUtils.IsVisibleInLod(lodMask, 0);
    }

    ToolResult<None> TransformAndMergeStaticObject(CPlugStaticObjectModel target, CPlugStaticObjectModel staticObject, Vector3 position, Quaternion rotation)
    {
        var clone = ObjectCloner.DeepCloneObject(staticObject)!;
        var transformResult = TransformStaticObjectModel(clone, position, rotation);
        if (transformResult.IsFailure)
            return ToolResult.Fail(transformResult);
        MergeStaticObject(target, clone);
        return ToolResult.Success(None.Value, nameof(ItemCompiler));
    }
    ToolResult<None> TransformAndMergeWaypoint(CPlugSurface target, NPlugTrigger_SWaypoint waypoint, Vector3 position, Quaternion rotation)
    {
        var clone = ObjectCloner.DeepCloneObject(waypoint)!;
        var transformResult = TransformWaypointTrigger(clone, position, rotation);
        if (transformResult.IsFailure)
            return ToolResult.Fail(transformResult);
        MergeSurface(target, clone.TriggerShape!);
        return ToolResult.Success(None.Value, nameof(ItemCompiler));
    }

    ToolResult<None> TransformStaticObjectModel(CPlugStaticObjectModel staticObject, Vector3 position, Quaternion rotation)
    {
        if (position == Vector3.Zero && rotation == Quaternion.Identity)
            return ToolResult.Success(None.Value, nameof(ItemCompiler));
        var mesh = staticObject.Mesh;
        if(mesh is not null)
        {
            foreach (var visual in mesh.Visuals ?? [])
            {
                foreach (var vertexStream in visual.VertexStreams)
                {
                    vertexStream.Positions = vertexStream!.Positions!.Select(p => (position + Vector3.Transform(p, rotation)).ToVec3()).ToArray();
                    vertexStream.Normals = vertexStream!.Normals!.Select(n => Vector3.Transform(n, rotation).ToVec3()).ToArray();
                    var tangentUs = GbxItemUtils.GetTangentUs(vertexStream!);
                    if (tangentUs != null)
                        GbxItemUtils.SetTangentUs(vertexStream, tangentUs.Select(t => Vector3.Transform(t, rotation).ToVec3()).ToArray());

                    var tangentVs = GbxItemUtils.GetTangentVs(vertexStream);
                    if (tangentVs != null)
                        GbxItemUtils.SetTangentVs(vertexStream, tangentVs.Select(t => Vector3.Transform(t, rotation).ToVec3()).ToArray());
                }
                visual.BoundingBox = GbxItemUtils.BuildBoxAligned(visual);
            }
            if (mesh.LightUserModels?.Count > 0)
            {
                var skel = mesh.Skel!;
                var sockets = GbxItemUtils.ParseSockets(skel);
                foreach (var s in sockets)
                {
                    var currentRot = s.LocalTransform.GetRotationQuaternion();
                    var curPos = s.LocalTransform.GetPosition();
                    var newRot = currentRot * Quaternion.Inverse(rotation);
                    var newPos = position + Vector3.Transform(curPos, rotation);
                    s.LocalTransform = Iso4Utils.IsoFromTransform(newPos, newRot);
                }
                mesh.Skel = GbxItemUtils.CreateSkel(sockets);
            }
            if(mesh.Lights?.Length > 0)
            {
                foreach(var l in mesh.Lights)
                {
                    var currentRot = l.U05.GetRotationQuaternion();
                    var curPos = l.U05.GetPosition();
                    var newRot = currentRot * Quaternion.Inverse(rotation);
                    var newPos = position + Vector3.Transform(curPos, rotation);
                    l.U05 = Iso4Utils.IsoFromTransform(newPos, newRot);
                }
            }
        }
  
        var shape = staticObject.Shape;
        if (shape is not null)
        {
            TransformSurface(shape, position, rotation);
        }
        return ToolResult.Success(nameof(ItemCompiler));
    }
    ToolResult<None> TransformSurface(CPlugSurface surface, Vector3 position, Quaternion rotation)
    {
        if (surface.Surf is not CPlugSurface.Mesh surfaceMesh)
            return ToolResult.Fail(nameof(ItemCompiler), ErrorCodes.ItemCompiler.UnsupportedSurfaceType);

        surfaceMesh.Vertices = surfaceMesh.Vertices.Select(p => (position + Vector3.Transform(p, rotation)).ToVec3()).ToArray();
        return ToolResult.Success(nameof(ItemCompiler));
    }

    void MergeStaticObject(CPlugStaticObjectModel target, CPlugStaticObjectModel staticObject)
    {
        var targetMesh = target.Mesh;
        var staticObjectMesh = staticObject.Mesh;
        if(targetMesh is null)
            target.Mesh = staticObject.Mesh;
        else if (staticObjectMesh is not null)
            MergeSolid2Model(targetMesh, staticObjectMesh);
        var shape = target.Shape;
        var staticObjectShape = staticObject.Shape;
        if (shape is null)
            target.Shape = staticObject.Shape;
        else if (staticObjectShape is not null)
        {
            MergeSurface(shape, staticObjectShape);
            ChunkSafeItemOperations.SetSurfaceMaterialSlots(shape);   // slots of both parts
        }
    }
    void MergeSolid2Model(CPlugSolid2Model target, CPlugSolid2Model solid2Model)
    {
        bool targetHasLod = target.LodMaxDistAtFov90?.Length > 0;
        // same lod distances (meshes of one item / one shared part): every mesh keeps its own lod mask
        bool sameLods = targetHasLod && (solid2Model.LodMaxDistAtFov90 ?? []).SequenceEqual(target.LodMaxDistAtFov90!);
        target.LodMaxDistAtFov90 = targetHasLod ? target.LodMaxDistAtFov90 : solid2Model.LodMaxDistAtFov90;

        var matIndexOffset = target.Materials?.Count ?? 0;
        var visualIndexOffset = target.Visuals?.Count ?? 0;
        foreach (var geom in solid2Model.ShadedGeoms ?? [])
        {
            geom.MaterialIndex += matIndexOffset;
            geom.VisualIndex += visualIndexOffset;
            geom.LodMask = targetHasLod && !sameLods ? LODUtils.GetAllLodsMask(target.LodMaxDistAtFov90?.Length + 1 ?? 1) : geom.LodMask;
        }
        if (!targetHasLod)
        {
            foreach (var geom in target.ShadedGeoms ?? [])
            {
                geom.LodMask = LODUtils.GetAllLodsMask(target.LodMaxDistAtFov90?.Length + 1 ?? 1);
            }
        }
       
        target.CustomMaterials = [.. target.CustomMaterials ?? [], .. solid2Model.CustomMaterials ?? []];
        target.Visuals = [.. target.Visuals ?? [], .. solid2Model.Visuals ?? []];
        target.ShadedGeoms = [.. target.ShadedGeoms ?? [], .. solid2Model.ShadedGeoms ?? []];

        // lights if any
        MergeLights(target, solid2Model);

        target.PreLightGenerator = GbxItemUtils.MergePreLightGenerator(target.PreLightGenerator, solid2Model.PreLightGenerator);
        target.FileWriteTime = ItemMark.WriteTime();

    }
    void MergeLights(CPlugSolid2Model target, CPlugSolid2Model solid2Model)
    {
        bool targetHasPlugLights = target.Lights?.Length > 0;
        bool solid2ModelHasPlugLights = solid2Model.Lights?.Length > 0;

        if (targetHasPlugLights)
            _lightConverter.ConvertLightUserModels(solid2Model);
        if(solid2ModelHasPlugLights)
            _lightConverter.ConvertLightUserModels(target);

        if (targetHasPlugLights || solid2ModelHasPlugLights)
        {
            target.Lights = [.. target.Lights ?? [], .. solid2Model.Lights ?? []];
        }
        else
        {
            int lightModelOffset = target.LightUserModels?.Count ?? 0;
            foreach (var l in solid2Model.LightInsts ?? [])
            {
                l.ModelIndex += lightModelOffset;
                l.SocketIndex += lightModelOffset;
            }
            target.LightInsts = [.. target.LightInsts ?? [], .. solid2Model.LightInsts ?? []];
            target.LightUserModels = [.. target.LightUserModels ?? [], .. solid2Model.LightUserModels ?? []];
            if (target.LightInsts.Length > 0)
            {
                var sockets = target.Skel != null ? GbxItemUtils.ParseSockets(target.Skel) : [];
                sockets.AddRange(solid2Model.Skel != null ? GbxItemUtils.ParseSockets(solid2Model.Skel) : []);
                target.Skel = GbxItemUtils.CreateSkel(sockets);
            }
        }

    }

    void MergeSurface(CPlugSurface target, CPlugSurface surface)
    {
        if (target.Surf is not CPlugSurface.Mesh targetMesh || surface.Surf is not CPlugSurface.Mesh surfaceMesh)
            return;
        var vertexOffset = targetMesh.Vertices.Length;
        targetMesh.Vertices = [.. targetMesh.Vertices, .. surfaceMesh.Vertices];
        targetMesh.Triangles = [.. targetMesh.Triangles!, .. surfaceMesh.Triangles!.Select(i => i with { Indices = i.Indices + new Int3(vertexOffset, vertexOffset,vertexOffset)})];
    }
    ToolResult<None> TransformWaypointTrigger(NPlugTrigger_SWaypoint waypoint, Vector3 position, Quaternion rotation)
    {
        if (position == Vector3.Zero && rotation == Quaternion.Identity)
            return ToolResult.Success(nameof(ItemCompiler));
        return TransformSurface(waypoint.TriggerShape!, position, rotation);
    }



}
