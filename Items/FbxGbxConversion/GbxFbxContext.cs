using TM_GenericMapping.Items.FbxGbxConversion.Importing;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;

namespace TM_GenericMapping.Items.FbxGbxConversion;

/// <summary>State shared by the Gbx*Converters while one item is converted back.</summary>
internal class GbxFbxContext
{
    public required NormalizedItem Item { get; init; }
    public required DMaterialLibrary MaterialLibrary { get; init; }

    public ItemConfig Config { get; } = new();
    public ImportedScene Scene { get; } = new() { RootNode = new ImportedNode { Name = "Root", LocalTransform = System.Numerics.Matrix4x4.Identity, GlobalTransform = System.Numerics.Matrix4x4.Identity } };
    public List<string> Warnings { get; } = [];

    /// <summary>NormalizedItem.MaterialPool key -> index in Scene.Materials. Missing = material could not be converted.</summary>
    public Dictionary<int, int> SceneMaterialByMaterialKey { get; } = [];

    /// <summary>(physics id, gameplay id) of collision-only geometry -> index in Scene.Materials.</summary>
    public Dictionary<(GBX.NET.Engines.Plug.CPlugSurface.MaterialId, GBX.NET.Engines.Plug.CPlugSurface.GameplayId), int> CollisionMaterials { get; } = [];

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

    public void Warn(string message)
    {
        if (!Warnings.Contains(message))
            Warnings.Add(message);
    }
}
