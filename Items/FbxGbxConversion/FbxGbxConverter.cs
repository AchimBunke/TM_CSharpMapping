using GBX.NET.Engines.GameData;
using GBX.NET.Engines.Plug;
using System.Numerics;
using TM_GenericMapping.Items.FbxGbxConversion.Importing;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;
using TM_GenericMapping.Items.SharedParts;
using GBX.NET.Engines.MwFoundations;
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

    // instances of shared part collections (not flattened), found by ResolveInstances
    public List<PartPlacement> PartPlacements { get; } = [];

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

/// <summary>A file written by <see cref="FbxGbxConverter.ConvertPart"/>: absolute path + node class name.</summary>
public record PartFile(string Path, string Class);
public record PartConversionResult(List<PartFile> Files);

/// <summary>An instance of a shared part collection: item-space transform (scale 1) + the part files it references.</summary>
internal record PartPlacement(InstanceConfig Instance, string Collection, List<string> Files, Vector3 Position, Quaternion Rotation);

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
        var compiler = new ItemCompiler(new() { Generator = conversionInput.ItemConfig.Generator });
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

    /// <summary>
    /// Converts a shared part: the part's fbx + config (static meshes only) become one static object in part space,
    /// and every node of it listed in <see cref="ExternalizableNodes"/> (mesh, shape) is written to
    /// <paramref name="outputDirectory"/> as "&lt;partName&gt;.&lt;ext&gt;.Gbx". Items reference those files through
    /// <see cref="InstanceCollectionConfig.PartFiles"/>.
    /// </summary>
    public ToolResult<PartConversionResult> ConvertPart(FbxGbxConversionInput conversionInput, string outputDirectory, string partName)
    {
        var contentCheck = CheckPartContent(conversionInput.ItemConfig, partName);
        if (contentCheck.IsFailure)
            return ToolResult.Fail(contentCheck);

        var normalizedItemResult = ConvertToNormalizedItem(conversionInput);
        if (normalizedItemResult.IsFailure)
            return ToolResult.Fail(normalizedItemResult);
        AddCollisionOnlyPlaceholder(normalizedItemResult.Value);

        var buildSettings = BuildSettings.DefaultFromItem(normalizedItemResult.Value);
        var partResult = new ItemCompiler(new() { Generator = conversionInput.ItemConfig.Generator }).CompileSharedPart(normalizedItemResult.Value, buildSettings,
            new CompileOptions { Target = ItemModel.Prefab, Optimization = ItemCompilerOptimization.None });
        if (partResult.IsFailure)
            return ToolResult.Fail(partResult);

        // externalize: every registered node directly referenced by the part root becomes its own file
        Directory.CreateDirectory(outputDirectory);
        var files = new List<PartFile>();
        foreach (var reference in partResult.Value.EnumerateReferences())
        {
            if (reference.Value.Node is not { } node || !ExternalizableNodes.IsExternalizable(node))
                continue;
            var path = Path.GetFullPath(Path.Combine(outputDirectory, ExternalizableNodes.FileName(partName, node)));
            node.Save(path);
            files.Add(new PartFile(path, node.GetType().Name));
        }
        return ToolResult.Success(new PartConversionResult(files), nameof(FbxGbxConverter));
    }

    /// <summary>Size of the placeholder triangle of a collision-only part (single triangle and 1 mm / 1 cm cubes tested in game: invisible, no crash).</summary>
    const float CollisionOnlyPlaceholderSize = 0.001f;

    /// <summary>"Below" collision placeholder: metres below the group's meshes (TM space, the group's own -Y).</summary>
    const float CollisionPlaceholderBelow = 10000f;

    /// <summary>
    /// A part with collision but no visible mesh gets a tiny visible, not collidable triangle in the middle of its collision.
    /// The game needs real mesh geometry in a static object of a prefab and in a dyna (no mesh, an empty mesh or a
    /// visual without triangles crash: Items/Claude/RequiredNodes), so a part file pair (.Mesh.Gbx + .Shape.Gbx)
    /// works for every use: static, moving, with or without other meshes in the item.
    /// </summary>
    static void AddCollisionOnlyPlaceholder(NormalizedItem item)
    {
        var models = item.ModelPool.Values.Where(m => m.Meshes.Count > 0).ToList();
        if (models.Any(m => m.Meshes.Any(r => r.Properties.HasFlag(MeshProperties.Visible))))
            return;
        var model = models.FirstOrDefault(m => m.Meshes.Any(r => r.Properties.HasFlag(MeshProperties.Collidable)));
        if (model is null)
            return;   // nothing at all: CompileSharedPart reports it

        // centre of the collision meshes' bounds (model space)
        var collision = model.Meshes.Where(r => r.Properties.HasFlag(MeshProperties.Collidable)).ToList();
        var positions = collision.SelectMany(r => item.MeshPool[r.MeshKey].Positions).ToList();
        var min = new Vector3(positions.Min(p => p.X), positions.Min(p => p.Y), positions.Min(p => p.Z));
        var max = new Vector3(positions.Max(p => p.X), positions.Max(p => p.Y), positions.Max(p => p.Z));
        var mesh = PlaceholderTriangle((min + max) / 2, CollisionOnlyPlaceholderSize / 2);

        int meshKey = item.MeshPool.Count == 0 ? 0 : item.MeshPool.Keys.Max() + 1;
        item.MeshPool[meshKey] = mesh;
        model.Meshes.Add(new MeshRef
        {
            MeshKey = meshKey,
            MaterialKey = collision[0].MaterialKey,   // a material the part has already, no extra files
            Properties = MeshProperties.Enabled | MeshProperties.Visible,
            PreLightGenerator = GbxItemUtils.ComputePreLightGenFromMeshData(mesh),
        });
    }

    /// <summary>
    /// A collision-only part (written by <see cref="ConvertPart"/>): its mesh file is only the tiny placeholder.
    /// Returns its shape file.
    /// </summary>
    static string? CollisionOnlyPartShape(IEnumerable<string> files)
    {
        string? meshFile = null, shapeFile = null;
        foreach (var f in files)
        {
            var cls = ExternalizableNodes.ClassOfFile(f);
            if (cls == typeof(CPlugSolid2Model)) meshFile = f;
            else if (cls == typeof(CPlugSurface)) shapeFile = f;
        }
        if (meshFile is null || shapeFile is null)
            return null;
        if (GBX.NET.Gbx.ParseNode(meshFile) is not CPlugSolid2Model solid || solid.Visuals is not { Count: 1 } visuals
            || visuals[0] is not CPlugVisualIndexedTriangles { VertexStreams: [{ Positions: { Length: > 0 } positions }] })
            return null;
        float extent = Math.Max(positions.Max(p => p.X) - positions.Min(p => p.X),
            Math.Max(positions.Max(p => p.Y) - positions.Min(p => p.Y), positions.Max(p => p.Z) - positions.Min(p => p.Z)));
        return extent <= CollisionOnlyPlaceholderSize * 1.5f ? shapeFile : null;
    }

    /// <summary>moving group nodes the user made collidable (else the group's dyna has no DynaShape of its own)</summary>
    internal static bool HasOwnCollision(NodeDefGroup group)
        => group.Nodes.Any(n => !n.NodeDef.NodeConfig.MeshFlags.HasFlag(MeshFlags.NonCollidable));

    /// <summary>
    /// The shape of a collision-only part becomes the collision of its moving group's dyna (copied, in group space)
    /// when the group has no collision of its own: the user's own collision, nothing generated. The part then needs no
    /// dyna of its own.
    /// </summary>
    static ToolResult<None> MergePartShapeIntoGroup(NormalizedItem item, NormalizedModel model, string shapeFile,
        PartPlacement placement, Vector3 anchorPos, Quaternion anchorRot)
    {
        if (GBX.NET.Gbx.ParseNode(shapeFile) is not CPlugSurface { Surf: CPlugSurface.Mesh surfMesh } || surfMesh.Triangles is null)
            return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.SharedPartFile,
                $"Shared part '{placement.Collection}': '{Path.GetFileName(shapeFile)}' is not a mesh collision shape.");
        var toGroup = Quaternion.Inverse(anchorRot);
        var triangles = surfMesh.Triangles;
        var shape = new NormalizedShape
        {
            Positions = surfMesh.Vertices.Select(v =>
            {
                var world = placement.Position + Vector3.Transform(new Vector3(v.X, v.Y, v.Z), placement.Rotation);
                var local = Vector3.Transform(world - anchorPos, toGroup);
                return new GBX.NET.Vec3(local.X, local.Y, local.Z);
            }).ToArray(),
            Indices = triangles.SelectMany(t => new[] { t.Indices.X, t.Indices.Y, t.Indices.Z }).ToArray(),
            SurfaceMaterialIds = triangles.Select(t => (CPlugSurface.MaterialId)t.U02).ToArray(),
            SurfaceGameplayIds = triangles.Select(t => (CPlugSurface.GameplayId)t.U03).ToArray(),
        };
        AddGroupShape(item, model, shape);
        return ToolResult.Success(nameof(FbxGbxConverter));
    }

    /// <summary>static + dynamic slot, as for a collidable mesh of a moving group (one shape, two refs)</summary>
    /// <param name="existingKey">key of the shape if it is in the pool already</param>
    static int AddGroupShape(NormalizedItem item, NormalizedModel model, NormalizedShape shape, int? existingKey = null)
    {
        int shapeKey = existingKey ?? (item.ShapePool.Count == 0 ? 0 : item.ShapePool.Keys.Max() + 1);
        item.ShapePool.TryAdd(shapeKey, shape);
        model.Shapes.Add(new ShapeRef { ShapeKey = shapeKey, Role = ShapeRole.Static });
        model.Shapes.Add(new ShapeRef { ShapeKey = shapeKey, Role = ShapeRole.Dynamic });
        return shapeKey;
    }

    /// <summary>
    /// One zero-area triangle with all corners on <paramref name="at"/>: a valid DynaShape (CollisionOnlyParts CO_06 /
    /// CO_10) with nothing to hit (a zero-area LINE collides, CO_07).
    /// </summary>
    static NormalizedShape PointShape(Vector3 at)
    {
        var p = new GBX.NET.Vec3(at.X, at.Y, at.Z);
        return new NormalizedShape
        {
            Positions = [p, p, p],
            Indices = [0, 1, 2],
            SurfaceMaterialIds = [CPlugSurface.MaterialId.Concrete],
            SurfaceGameplayIds = [CPlugSurface.GameplayId.None],
        };
    }

    /// <summary>a NotCollidable material (water, decals) adds no collision triangles (ItemCompiler skips them)</summary>
    static bool HasPhysics(NormalizedItem item, MeshRef meshRef)
    {
        if (!item.MaterialPool.TryGetValue(meshRef.MaterialKey, out var mat))
            return true;
        var id = mat.Type == MaterialType.TextureSet ? mat.TextureAssets?.SurfacePhysicsId : mat.MaterialUserInst?.SurfacePhysicId;
        return id is not null && id != CPlugSurface.MaterialId.NotCollidable;
    }

    /// <summary>
    /// A moving group still without collision: the placeholder the user chose (<see cref="MovingGroupConfig.CollisionPlaceholder"/>),
    /// else a clear error (the game crashes on a dyna without DynaShape, RequiredNodes D03/D05). Never added silently:
    /// any generated collision can be hit (CollisionOnlyParts CO_04 / CO_07).
    /// </summary>
    static ToolResult<None> EnsureGroupCollision(NormalizedItem item, NormalizedModel model, string groupId, string? placeholder)
    {
        if (model.Shapes.Count > 0 || model.Meshes.Any(r => r.Properties.HasFlag(MeshProperties.Collidable) && HasPhysics(item, r)))
            return ToolResult.Success(nameof(FbxGbxConverter));
        var positions = model.Meshes.SelectMany(r => item.MeshPool[r.MeshKey].Positions).ToList();
        var center = positions.Count == 0 ? Vector3.Zero : new Vector3(
            (positions.Min(p => p.X) + positions.Max(p => p.X)) / 2,
            (positions.Min(p => p.Y) + positions.Max(p => p.Y)) / 2,
            (positions.Min(p => p.Z) + positions.Max(p => p.Z)) / 2);
        NormalizedShape shape;
        switch (placeholder)
        {
            case "Point":
            case "Below":
            {
                // "Below": 10 km down, TM space (Y up) in the group's own frame: a rotating group swings it around its pivot
                var at = placeholder == "Below" ? center - new Vector3(0, CollisionPlaceholderBelow, 0) : center;
                shape = PointShape(at);
                break;
            }
            default:
                return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.ItemCompiler.MissingDynaCollisionShape,
                    $"Moving group '{groupId}' has no collision: make one of its meshes collidable, add a collision-only shared part " +
                    "to the group, or let the converter generate a placeholder collision (export setting 'Moving Group w/o Collision').");
        }
        AddGroupShape(item, model, shape);
        return ToolResult.Success(nameof(FbxGbxConverter));
    }

    /// <summary>
    /// One flat triangle around <paramref name="center"/>, in the XZ plane facing up (+Y), corners <paramref name="half"/>
    /// from the centre: the smallest real geometry (a zero-area triangle doesn't count as a mesh, RequiredNodes S06/D08).
    /// </summary>
    static NormalizedMesh PlaceholderTriangle(Vector3 center, float half)
    {
        GBX.NET.Vec3 P(float x, float z) => new(center.X + x * half, center.Y, center.Z + z * half);
        var up = new GBX.NET.Vec3(0, 1, 0);
        GBX.NET.Vec2[] uvs = [new(0, 0), new(1, 0), new(0, 1)];
        return new NormalizedMesh
        {
            Name = "CollisionOnlyPlaceholder",
            Positions = [P(-1, -1), P(-1, 1), P(1, -1)],   // counter-clockwise seen from above
            Normals = [up, up, up],
            TexCoords0 = uvs,
            LightmapCoords = uvs,
            Indices = [0, 1, 2],
        };
    }

    /// <summary>A shared part holds geometry + collision only; anything else fails with the list of what was found.</summary>
    static ToolResult<None> CheckPartContent(ItemConfig config, string partName)
    {
        static string Names(IEnumerable<string> names) => string.Join(", ", names.Select(n => $"'{n}'"));
        var found = new List<string>();
        if (config.Lights.Count > 0)
            found.Add($"lights ({Names(config.Lights.Select(l => l.Name))})");
        if (config.ParticleFx.Count > 0)
            found.Add($"particle fx ({Names(config.ParticleFx.Select(f => f.Name))})");
        if (config.VegetTrees.Count > 0)
            found.Add($"veget trees ({Names(config.VegetTrees.Select(t => t.Name))})");
        if (config.MovingGroups.Count > 0)
            found.Add($"moving groups ({Names(config.MovingGroups.Select(m => m.MovingGroupId))})");
        if (config.Variants.Count > 0)
            found.Add($"variants ({Names(config.Variants.Select(v => v.Name))})");
        var special = config.Meshes
            .Where(m => (m.MeshFlags & (MeshFlags.TriggerEffect | MeshFlags.TriggerWaypoint | MeshFlags.Socket)) != 0)
            .Select(m => m.Name).ToList();
        if (special.Count > 0)
            found.Add($"triggers / spawns ({Names(special)})");
        var nestedParts = config.InstanceCollections.Where(c => c.PartFiles.Count > 0).Select(c => c.Name).ToList();
        if (nestedParts.Count > 0)
            found.Add($"other shared parts ({Names(nestedParts)})");

        if (found.Count == 0)
            return ToolResult.Success(nameof(FbxGbxConverter));
        return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.SharedPartUnsupportedContent,
            $"Shared part '{partName}' can only contain meshes and collision, but it contains {string.Join("; ", found)}. " +
            "Remove them from the collection, or don't share it.");
    }

    /// <summary>
    /// Absolute paths of every external file a node tree references, transitively (an item -> its part files -> their
    /// textures). Paths are as the references hold them before saving (absolute when created by this converter).
    /// </summary>
    public static List<string> ReferencedFiles(CMwNod root)
    {
        var files = new List<string>();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNodes = new HashSet<CMwNod>(ReferenceEqualityComparer.Instance);

        void AddFile(string path)
        {
            if (!seenFiles.Add(path))
                return;
            files.Add(path);
            if (!File.Exists(path))
                return;
            try
            {
                var gbx = GBX.NET.Gbx.ParseHeader(path);
                foreach (var file in gbx.RefTable?.Files ?? [])
                    AddFile(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, gbx.RefTable!.GetFilePath(file))));
            }
            catch (Exception)
            {
                // not a Gbx (e.g. a .dds image): no further references
            }
        }

        void Visit(CMwNod? node)
        {
            if (node is null || !seenNodes.Add(node))
                return;
            foreach (var reference in node.EnumerateReferences())
            {
                if (reference.Value.File is { } file)
                    AddFile(Path.GetFullPath(file.FilePath));
                else
                    Visit(reference.Value.Node);
            }
            switch (node)
            {
                case CGameItemModel item:
                    Visit(item.EntityModel);
                    break;
                case CPlugPrefab prefab:
                    foreach (var ent in prefab.Ents ?? [])
                        Visit(ent.Model);
                    break;
                case GBX.NET.Engines.Meta.NPlugItem_SVariantList variantList:
                    foreach (var variant in variantList.Variants ?? [])
                        Visit(variant.EntityModel);
                    break;
            }
        }

        Visit(root);
        return files;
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
                    Tags = [.. variantConfig.Tags],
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

        groups = MovingMeshSharing.Apply(groups, config.ItemConfig.MovingMeshSharing, scene);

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

        // shared part instances: one entity (and model) each at the instance transform. A part in a moving group gets
        // that group's movement: it becomes its own dyna next to the group's meshes, moving in sync with them.
        var partEntities = new List<(EntityRef Entity, string? MovingGroup, string? ParentMovingGroup)>();
        foreach (var placement in configIndex.PartPlacements.Where(p => IsInVariant(p.Instance.Variant, variant)))
        {
            // collision-only part in a moving group without collision of its own: its shape becomes the group's collision
            if (!string.IsNullOrEmpty(placement.Instance.MovingGroup))
            {
                int groupIdx = groups.FindIndex(g => g.OriginalGroupId == placement.Instance.MovingGroup && g.Type == ModelType.Dynamic);
                if (groupIdx >= 0 && !HasOwnCollision(groups[groupIdx]) && CollisionOnlyPartShape(placement.Files) is { } shapeFile)
                {
                    var merged = MergePartShapeIntoGroup(item, item.ModelPool[groupIndexToModelKey[groupIdx]], shapeFile, placement,
                        groupIndexToAnchorPosition[groupIdx], groupIndexToAnchorRotation[groupIdx]);
                    if (merged.IsFailure)
                        return ToolResult.Fail(merged);
                    continue;
                }
            }

            int partKey = item.ModelPool.Keys.Max() + 1;   // the root container is in the pool already
            item.ModelPool[partKey] = new NormalizedModel { Type = ModelType.ExternalPart, PartFiles = placement.Files.ToList() };
            var partEntity = new EntityRef { ModelKey = partKey, Position = placement.Position, Rotation = placement.Rotation };

            string? movingGroup = string.IsNullOrEmpty(placement.Instance.MovingGroup) ? null : placement.Instance.MovingGroup;
            string? parentMovingGroup = null;
            if (movingGroup is not null)
            {
                if (!configIndex.MovingGroupConfigsByName.TryGetValue(movingGroup, out var movingConfig))
                    return ToolResult.Fail<NormalizedModel>(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.MissingMeshConfig,
                        $"Instance '{placement.Instance.Name}' of shared part '{placement.Collection}': unknown moving group '{movingGroup}'.");
                partEntity.KinematicConstraint = MovingGroupConfig.ToKinematicConstraint(movingConfig.KinematicMovement);
                partEntity.DynaObjectModelParams = MovingGroupConfig.ToInstanceParams(movingConfig.KinematicModel);
                parentMovingGroup = movingConfig.ParentMovingGroupId;
            }
            rootModel.Children.Add(partEntity);
            partEntities.Add((partEntity, movingGroup, parentMovingGroup));
        }

        // model key of the first entity moving with a moving group (mesh group first, else a shared part in it)
        int? MovingGroupModelKey(string movingGroupId)
        {
            for (int groupIdx = 0; groupIdx < groups.Count; groupIdx++)
                if (groups[groupIdx].OriginalGroupId == movingGroupId)
                    return groupIndexToModelKey[groupIdx];
            foreach (var part in partEntities)
                if (part.MovingGroup == movingGroupId)
                    return part.Entity.ModelKey;
            return null;
        }

        // resolve relative moving parents now that all groups have model keys
        for (int i = 0; i < groups.Count; i++)
        {
            var group = groups[i];
            if (group.RelativeMovingParentGroup is { } parentGroup)
                groupIndexToEntityRef[i].RelativeMovingParentKey = groupIndexToModelKey[groups.IndexOf(parentGroup)];
            else if (!string.IsNullOrEmpty(group.RelativeMovingParentGroupId))
                groupIndexToEntityRef[i].RelativeMovingParentKey = MovingGroupModelKey(group.RelativeMovingParentGroupId);
        }
        foreach (var part in partEntities)
        {
            if (!string.IsNullOrEmpty(part.ParentMovingGroup))
                part.Entity.RelativeMovingParentKey = MovingGroupModelKey(part.ParentMovingGroup);
        }

        int? placeholderShapeKey = null;   // one for all groups without their own collision
        for (int i = 0; i < groups.Count; i++)
        {
            if (config.ItemConfig.DiscardAttachedCollision && groups[i].Type == ModelType.Dynamic
                && groupIndexToEntityRef[i].RelativeMovingParentKey is not null)
                groups[i].SkipCollision = true;
            if (!groups[i].SkipCollision)
                continue;
            var model = item.ModelPool[groupIndexToModelKey[i]];
            model.Shapes.Clear();
            model.GameplayMainDir = null;   // part of the shape, all groups share one
            placeholderShapeKey = AddGroupShape(item, model, PointShape(Vector3.Zero), placeholderShapeKey);
        }

        var meshResult = FbxMeshConverter.ExtractMeshes(scene, groups, materials, nodes, config, item,
            groupIndexToModelKey, groupIndexToAnchorPosition, groupIndexToAnchorRotation, reuseCache);
        if (meshResult.IsFailure)
            return ToolResult.Fail(meshResult);

        for (int i = 0; i < groups.Count; i++)
        {
            if (groups[i].Type != ModelType.Dynamic)
                continue;
            string groupId = groups[i].OriginalGroupId ?? groups[i].GroupKey;
            var placeholder = configIndex.MovingGroupConfigsByName.GetValueOrDefault(groupId)?.CollisionPlaceholder;
            var ensured = EnsureGroupCollision(item, item.ModelPool[groupIndexToModelKey[i]], groupId, placeholder);
            if (ensured.IsFailure)
                return ToolResult.Fail(ensured);
        }

        var lightResult = AssignLightsToGroups(item, lights, groups, groupIndexToModelKey, groupIndexToAnchorPosition, groupIndexToAnchorRotation);
        if (lightResult.IsFailure)
            return ToolResult.Fail(lightResult);

        SetAttachmentLocations(item, rootModel, config, variant);
        AddPlacementPatches(item, rootModel, config, variant);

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
            lightGroupIndex = groups.FindIndex(g => g.Type == ModelType.Dynamic && !g.SkipVisible);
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
        {
            IconBadgeRenderer.AddBadges(item.Icon, config.ItemConfig, config.MaterialLibrary);   // after the resize to 64px, so the pixel art stays sharp
            IconCodec.PremultiplyAlpha(item.Icon);
        }
        item.Name = !string.IsNullOrWhiteSpace(config.ItemConfig.Name) ? config.ItemConfig.Name! : "Unnamed Item";
        item.Author = config.ItemConfig.AuthorName?.Trim() ?? "";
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
    /// <summary>One PlacementPatch child per patch of the config (identity transform, the edges are in item space).</summary>
    void AddPlacementPatches(NormalizedItem item, NormalizedModel containerModel, FbxGbxConversionInput config, string? variant)
    {
        foreach (var patch in config.ItemConfig.PatchAttachments.Where(p => IsInVariant(p.Variant, variant)))
        {
            int modelKey = item.ModelPool.Count == 0 ? 0 : item.ModelPool.Keys.Max() + 1;
            item.ModelPool[modelKey] = new NormalizedModel
            {
                Type = ModelType.PlacementPatch,
                PlacementPatch = PlacementPatchUtils.CreatePlacementPatch(patch),
            };
            containerModel.Children.Add(new EntityRef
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

        // patches are surfaces of the mesh: always scaled with it
        foreach (var patch in itemConfig.PatchAttachments)
        {
            patch.EdgeA = patch.EdgeA.Select(v => (GBX.NET.Vec3)Vector3.Multiply(v, itemConfig.Scale)).ToArray();
            patch.EdgeB = patch.EdgeB.Select(v => (GBX.NET.Vec3)Vector3.Multiply(v, itemConfig.Scale)).ToArray();
            patch.ProfileCurves = patch.ProfileCurves
                .Select(c => c.Select(v => (GBX.NET.Vec3)Vector3.Multiply(v, itemConfig.Scale)).ToArray()).ToArray();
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

        ToolResult<None> AddPartPlacement(InstanceConfig instanceDef, InstanceCollectionConfig collection, ImportedNode node)
        {
            var files = new List<string>();
            foreach (var assetId in collection.PartFiles)
            {
                if (itemConfig.ResolveAsset(assetId) is not { } asset)
                    return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.MissingAsset,
                        $"Shared part '{collection.Name}': unknown asset id '{assetId}'.");
                if (asset.Type != AssetType.Part)
                    return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.MissingAsset,
                        $"Shared part '{collection.Name}': asset '{assetId}' is a {asset.Type}, expected a Part file.");
                if (!File.Exists(asset.Path))
                    return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.MissingAsset,
                        $"Shared part '{collection.Name}': file '{asset.Path}' doesn't exist. Export the part first.");
                files.Add(asset.Path);
            }

            // entities have position + rotation only: a scaled instance can't reference unscaled part files
            if (!Matrix4x4.Decompose(node.GlobalTransform, out var scale, out var rotation, out var position))
                return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.SharedPartScaled,
                    $"Instance '{instanceDef.Name}' of shared part '{collection.Name}' has a transform that can't be split into position and rotation.");
            if (Math.Abs(scale.X - 1) > 1e-3 || Math.Abs(scale.Y - 1) > 1e-3 || Math.Abs(scale.Z - 1) > 1e-3)
                return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.SharedPartScaled,
                    $"Instance '{instanceDef.Name}' of shared part '{collection.Name}' is scaled ({scale.X:0.###}, {scale.Y:0.###}, {scale.Z:0.###}). " +
                    "Shared parts can't be scaled per instance: apply the scale to the part's collection, or don't share it.");

            configIndex.PartPlacements.Add(new PartPlacement(instanceDef, collection.Name, files, position, Quaternion.Normalize(rotation)));
            return ToolResult.Success(nameof(FbxGbxConverter));
        }

        // shared part collections nested inside an embedded collection (parts inside parts come later)
        string? FindNestedPart(InstanceCollectionConfig collection)
        {
            foreach (var nestedInstanceName in collection.Instances)
            {
                if (!configIndex.InstanceConfigsByName.TryGetValue(nestedInstanceName, out var nested) ||
                    !configIndex.InstanceCollectionConfigsByName.TryGetValue(nested.Collection, out var nestedCollection))
                    continue;
                if (nestedCollection.PartFiles.Count > 0)
                    return nested.Collection;
                if (FindNestedPart(nestedCollection) is { } deeper)
                    return deeper;
            }
            return null;
        }

        ToolResult<None> Visit(ImportedNode node)
        {
            if (configIndex.InstanceConfigsByName.TryGetValue(node.Name, out var instanceDef))
            {
                if (!configIndex.InstanceCollectionConfigsByName.TryGetValue(instanceDef.Collection, out var instanceCollection))
                    return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.MissingInstanceCollection);

                // shared part: the instance references the part files, its content isn't in this fbx
                if (instanceCollection.PartFiles.Count > 0)
                    return AddPartPlacement(instanceDef, instanceCollection, node);

                if (FindNestedPart(instanceCollection) is { } nestedPart)
                    return ToolResult.Fail(nameof(FbxGbxConverter), ErrorCodes.FbxGbxConverter.SharedPartNested,
                        $"Instance '{instanceDef.Name}' (collection '{instanceDef.Collection}') contains an instance of the shared part '{nestedPart}'. " +
                        "Shared parts can only be placed directly in the item for now: move that instance out of the collection, or don't share it.");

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
                    // lods of the instance win; without them the objects keep their own (lod variants inside a collection)
                    newConfig.Lods = instanceDef.Lods?.Count > 0 ? instanceDef.Lods : templateConfig.Lods;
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
