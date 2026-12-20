using TM_GenericMapping.Items.FbxGbxConversion.Importing;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;

namespace TM_GenericMapping.Items.FbxGbxConversion;

/// <summary>State shared by the Gbx*Converters while one item is converted back.</summary>
internal class GbxFbxContext
{
    public required NormalizedItem Item { get; init; }
    public required DMaterialLibrary MaterialLibrary { get; init; }
    /// <summary>Folder of the item file. Gbx file references (TextureSets, tree bitmaps) are relative to it.</summary>
    public string? ItemDirectory { get; init; }
    /// <summary>The item file (its name names extracted files).</summary>
    public string? ItemFilePath { get; init; }
    /// <summary>Where nodes embedded in the item that the config can only reference as files (sounds of particle fx)
    /// are written. Null = they are left out with a warning.</summary>
    public string? ExtractDirectory { get; init; }

    public ItemConfig Config { get; } = new();
    public ImportedScene Scene { get; } = new() { RootNode = new ImportedNode { Name = "Root", LocalTransform = System.Numerics.Matrix4x4.Identity, GlobalTransform = System.Numerics.Matrix4x4.Identity } };
    public List<string> Warnings { get; } = [];

    /// <summary>NormalizedItem.MaterialPool key -> index in Scene.Materials. Missing = material could not be converted.</summary>
    public Dictionary<int, int> SceneMaterialByMaterialKey { get; } = [];

    /// <summary>(physics id, gameplay id) of collision-only geometry -> index in Scene.Materials.</summary>
    public Dictionary<(GBX.NET.Engines.Plug.CPlugSurface.MaterialId, GBX.NET.Engines.Plug.CPlugSurface.GameplayId), int> CollisionMaterials { get; } = [];

    /// <summary>Dynamic model key -> id of its moving group (to resolve RelativeMovingParentKey after the walk).</summary>
    public Dictionary<int, string> MovingGroupIdByModelKey { get; } = [];
    /// <summary>Constraint/params/parent/transform of a moving entity -> its group id (LOD-split groups share one).</summary>
    public Dictionary<string, string> MovingGroupIdBySignature { get; } = [];
    /// <summary>Moving groups whose parent (a model key) is resolved after the walk.</summary>
    public List<(MovingGroupConfig Group, int ParentModelKey)> PendingMovingParents { get; } = [];

    /// <summary>Shared parts the item references, by their files (GbxPartConverter).</summary>
    public Dictionary<string, GbxPartSource> Parts { get; } = [];

    // Blender cuts names at 63 bytes; the forward converter matches nodes and materials by exact name, so a cut name
    // would lose its config. Stay well below that.
    const int MaxNameLength = 56;
    readonly HashSet<string> usedNames = new(StringComparer.Ordinal);

    /// <summary>A name that is unique in the item (meshes, materials and assets share one namespace) and survives Blender.</summary>
    public string UniqueName(string baseName)
    {
        var clean = new string(baseName.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray()).Trim('_');
        if (clean.Length == 0)
            clean = "Unnamed";
        if (clean.Length > MaxNameLength)
            clean = clean[..MaxNameLength];

        string name = clean;
        for (int i = 2; !usedNames.Add(name); i++)
            name = $"{clean}_{i}";
        return name;
    }

    /// <summary>
    /// A file reference of the Gbx as absolute path (how the forward converter resolves asset paths). Without the
    /// item's folder a relative reference stays as it is.
    /// </summary>
    public string? ResolveItemFile(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return null;
        if (Path.IsPathRooted(path))
            return path;
        if (ItemDirectory is null)
        {
            Warn("file references are relative to the item file, but its path is unknown (pass itemFilePath): written as they are");
            return path;
        }
        return Path.GetFullPath(Path.Combine(ItemDirectory, path));
    }

    /// <summary>
    /// A file reference as absolute path, relative to the Gbx file that holds the reference (e.g. an external
    /// VegetTreeModel of a game item refers to textures relative to itself, not to the item). Falls back to
    /// <see cref="ResolveItemFile"/> when the holder's folder is unknown.
    /// </summary>
    public string? ResolveRef(GBX.NET.Components.GbxRefTableFile? file)
    {
        if (file is null || string.IsNullOrEmpty(file.FilePath))
            return null;
        try
        {
            var full = file.GetFullPath();
            if (Path.IsPathRooted(full))
                return Path.GetFullPath(full);
        }
        catch (Exception)
        {
            // no file system path on the ref table: resolve against the item
        }
        return ResolveItemFile(file.FilePath);
    }

    public void Warn(string message)
    {
        if (!Warnings.Contains(message))
            Warnings.Add(message);
    }
}
