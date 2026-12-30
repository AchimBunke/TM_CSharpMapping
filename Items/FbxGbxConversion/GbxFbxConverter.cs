using GBX.NET.Engines.GameData;
using TM_GenericMapping.Items.FbxGbxConversion.Exporting;
using TM_GenericMapping.Items.FbxGbxConversion.Importing;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;
using TM_GenericMapping.Messaging;
using static GBX.NET.Engines.GameData.CGameItemModel;

namespace TM_GenericMapping.Items.FbxGbxConversion;

/// <param name="Config">Same format the forward converter (and Blendermania's export) reads.</param>
/// <param name="Scene">Geometry in the converter's target space, node/material names match the config.</param>
/// <param name="Warnings">Everything that could not be converted. Empty = the config describes the whole item.</param>
/// <param name="Parts">Shared parts the item references (GbxPartConverter), each converted on its own.</param>
public record GbxFbxResult(ItemConfig Config, ImportedScene Scene, IReadOnlyList<string> Warnings, IReadOnlyList<GbxFbxPart>? Parts = null);

/// <summary>
/// Gbx item -> ItemConfig + scene: the reverse of <see cref="FbxGbxConversion.FbxGbxConverter"/>.
///
/// Adding a feature (moving groups, variants, lights, ...):
/// 1. its config class in ItemConfig (usually exists already)
/// 2. its forward converter (FbxGbxConversion)
/// 3. a <c>GbxXConverter</c> here + one line in <see cref="Convert(NormalizedItem)"/>
/// 4. anything encoded in both directions (names, axes, packed values) goes into one helper with both directions
///    (e.g. CustomMaterialUtils.Encode/DecodeUvAnimData, DMaterialLibrary.FindByLinkFull, ConfigAxes for Blender space)
/// 5. a round-trip test (Gbx -> GbxFbxConverter -> FbxGbxConverter -> GbxFbxConverter again)
/// </summary>
public class GbxFbxConverter(DMaterialLibrary materialLibrary)
{
    /// <summary>Folder for nodes embedded in the item that are written out as their own file (particle fx sounds,
    /// <see cref="GbxFxConverter"/>): &lt;folder&gt;/&lt;item name&gt;/. Null = they are left out with a warning.</summary>
    public string? ExtractDirectory { get; init; }

    /// <param name="itemFilePath">Where the item was loaded from: texture and bitmap references in the Gbx are relative to it.</param>
    public ToolResult<GbxFbxResult> Convert(CGameItemModel item, string? itemFilePath = null)
    {
        var parsed = new ItemParser().Parse(item);
        if (parsed.IsFailure)
            return ToolResult.Fail(parsed);
        return Convert(parsed.Value, itemFilePath);
    }

    public ToolResult<GbxFbxResult> Convert(NormalizedItem item, string? itemFilePath = null)
    {
        var ctx = new GbxFbxContext
        {
            Item = item,
            MaterialLibrary = materialLibrary,
            ItemDirectory = itemFilePath is null ? null : Path.GetDirectoryName(Path.GetFullPath(itemFilePath)),
            ItemFilePath = itemFilePath is null ? null : Path.GetFullPath(itemFilePath),
            ExtractDirectory = ExtractDirectory,
        };

        foreach (var warning in item.ParseWarnings)
            ctx.Warnings.Add(warning);
        ConvertMetadata(ctx);
        // materials first: meshes reference them by scene index
        GbxMaterialConverter.Convert(ctx);
        GbxMeshConverter.Convert(ctx);
        GbxMaterialConverter.RemoveUnused(ctx);
        var parts = GbxPartConverter.ConvertParts(ctx, materialLibrary, itemFilePath);
        // everything above works in target space; the config is stored in Blender space like Blendermania writes it
        ConfigAxes.ToBlender(ctx.Config);

        return ToolResult.Success(new GbxFbxResult(ctx.Config, ctx.Scene, ctx.Warnings, parts), nameof(GbxFbxConverter));
    }

    /// <summary>
    /// Writes the scene as .glb and the config as .json (Blendermania imports both). Shared parts go next to the config:
    /// "&lt;config stem&gt;.parts/&lt;InstanceCollection name&gt;.glb/.json".
    /// </summary>
    public static void Save(GbxFbxResult converted, string glbPath, string configPath)
    {
        using (var glb = File.Create(glbPath))
            new SharpGltfSceneExporter().Export(converted.Scene, glb);
        ItemConfig.Serialize(converted.Config, configPath);
        if (converted.Parts is not { Count: > 0 } parts)
            return;
        var folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath))!, Path.GetFileNameWithoutExtension(configPath) + ".parts");
        Directory.CreateDirectory(folder);
        foreach (var part in parts)
            Save(part.Result, Path.Combine(folder, part.Name + ".glb"), Path.Combine(folder, part.Name + ".json"));
    }

    static void ConvertMetadata(GbxFbxContext ctx)
    {
        var item = ctx.Item;
        ctx.Config.Name = item.Name;
        ctx.Config.AuthorName = item.Author;
        ctx.Config.Description = string.IsNullOrEmpty(item.Description) ? null : item.Description;
        // names come from the config, nothing is encoded in node names
        ctx.Config.ConversionOptions = ItemConversionOptions.None;

        if (item.WaypointType != EWaypointType.None)
        {
            ctx.Config.Waypoint = new Waypoint
            {
                Type = item.WaypointType,
                // the trigger models carry NoRespawn (GbxMeshConverter). Gravity and torque of the spawn are not in
                // NormalizedItem (and the forward converter does not write them either): left unset
                DefaultGravitySpawn = null,
                TorqueX = null,
                TorqueDuration = null,
            };
        }
        if (item.PlacementParam is not null)
            ctx.Config.Placement = PlacementConfig.FromPlacementParam(item.PlacementParam);
    }
}
