using System.Numerics;
using TM_GenericMapping.Items.FbxGbxConversion.Importing;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;
using TM_GenericMapping.Messaging;

namespace TM_GenericMapping.Items.FbxGbxConversion;

/// <summary>A shared part an item references: its config collection name, files and the model read from them.</summary>
internal sealed record GbxPartSource(string Name, List<string> Files, NormalizedModel Model);

/// <summary>A converted shared part: written next to the item as "&lt;item stem&gt;.parts/&lt;Name&gt;.glb/.json".</summary>
public sealed record GbxFbxPart(string Name, IReadOnlyList<string> Files, GbxFbxResult Result);

/// <summary>
/// Reverse of FbxGbxConverter's shared parts (InstanceCollectionConfig.PartFiles): a static or dyna object whose mesh
/// is an external file (<see cref="NormalizedModel.SourcePartFiles"/>) becomes an instance of the part instead of
/// copies of its meshes. Same config shape as the export: an InstanceCollection listing the files as Part assets, one
/// Instance per placement (an empty scene node at the placement, moving group and variant like a mesh). Each part's
/// content is converted on its own (<see cref="ConvertParts"/>), so an importer can create it once and instance it.
/// </summary>
internal static class GbxPartConverter
{
    public static void AddInstance(GbxFbxContext ctx, NormalizedModel model, Matrix4x4 world, string? movingGroup)
    {
        var files = model.SourcePartFiles.Select(f => ctx.ResolveItemFile(f) ?? f).ToList();
        string key = string.Join("|", files.Select(f => f.Replace('/', '\\').ToLowerInvariant()));
        if (!ctx.Parts.TryGetValue(key, out var part))
        {
            string name = ctx.UniqueName(PartBaseName(files[0]));
            var collection = new InstanceCollectionConfig { Name = name };
            for (int i = 0; i < files.Count; i++)
            {
                string assetId = $"SharedPart:{name}:{i}";
                ctx.Config.Assets.Add(new AssetConfig { Id = assetId, Path = files[i], Type = AssetType.Part });
                collection.PartFiles.Add(assetId);
            }
            ctx.Config.InstanceCollections.Add(collection);
            part = new GbxPartSource(name, files, model);
            ctx.Parts[key] = part;
        }

        string nodeName = ctx.UniqueName($"{part.Name}_Instance");
        ctx.Scene.RootNode.Children.Add(new ImportedNode
        {
            Name = nodeName,
            LocalTransform = world,
            GlobalTransform = world,
            Parent = ctx.Scene.RootNode,
        });
        ctx.Config.Instances.Add(new InstanceConfig { Name = nodeName, Collection = part.Name, MovingGroup = movingGroup });
    }

    /// <summary>"..\_Shared\Blend\Wall.Mesh.Gbx" -> "Wall"</summary>
    static string PartBaseName(string file)
    {
        string name = Path.GetFileName(file.Replace('\\', '/'));
        int dot = name.IndexOf('.');
        return dot > 0 ? name[..dot] : name;
    }

    /// <summary>Each part as an item of its own: one static model at the origin with the part's content.</summary>
    public static List<GbxFbxPart> ConvertParts(GbxFbxContext ctx, DMaterialLibrary materialLibrary, string? itemFilePath)
    {
        var parts = new List<GbxFbxPart>();
        foreach (var part in ctx.Parts.Values)
        {
            var converted = new GbxFbxConverter(materialLibrary).Convert(PartItem(ctx.Item, part), itemFilePath);
            if (converted.IsFailure)
            {
                ctx.Warn($"shared part '{part.Name}' ({string.Join(", ", part.Files.Select(Path.GetFileName))}) could not be converted: {converted.ErrorCode}");
                continue;
            }
            foreach (var warning in converted.Value.Warnings)
                ctx.Warn($"shared part '{part.Name}': {warning}");
            parts.Add(new GbxFbxPart(part.Name, part.Files, converted.Value));
        }
        return parts;
    }

    static NormalizedItem PartItem(NormalizedItem item, GbxPartSource part)
    {
        var source = part.Model;
        // a dyna part collides through its dynamic shape; as a part (static at the origin) that is its static shape
        var shapes = source.Shapes.Where(s => s.Role == ShapeRole.Static).ToList();
        if (shapes.Count == 0)
            shapes = source.Shapes.Where(s => s.Role == ShapeRole.Dynamic)
                .Select(s => new ShapeRef { ShapeKey = s.ShapeKey, Role = ShapeRole.Static }).ToList();
        var model = new NormalizedModel
        {
            Type = ModelType.Static,
            Meshes = source.Meshes,
            Shapes = shapes,
            LODDistances = source.LODDistances,
            GameplayMainDir = source.GameplayMainDir,
        };
        var root = new NormalizedModel { Type = ModelType.Container };
        root.Children.Add(new EntityRef { ModelKey = 1, Position = Vector3.Zero, Rotation = Quaternion.Identity });
        return new NormalizedItem
        {
            Name = part.Name,
            MeshPool = item.MeshPool,
            ShapePool = item.ShapePool,
            LightPool = item.LightPool,
            MaterialPool = item.MaterialPool,
            ModelPool = new Dictionary<int, NormalizedModel> { [0] = root, [1] = model },
            Model = root,
        };
    }
}
