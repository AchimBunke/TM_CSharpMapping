using GBX.NET;
using GBX.NET.Engines.Plug;
using System.Text.Json.Serialization;
using TM_GenericMapping.Items.MeshCompilation;
using static GBX.NET.Engines.GameData.CGameItemModel;
using static GBX.NET.Engines.Meta.CPlugVegetTreeModel;
using static GBX.NET.Engines.Plug.CPlugSurface;

namespace TM_GenericMapping.Items.FbxGbxConversion.Serialization;


public enum MaterialConfigType
{
    /// <summary>Nadeo material from the material library (<see cref="MaterialConfig.Link"/>).</summary>
    Link,
    /// <summary>Own or game textures on a Nadeo shading model (<see cref="MaterialConfig.Model"/>), written as UserTextures.</summary>
    Custom,
    /// <summary>VegetTree material. Also detected without this type when Color/Normal/RoughnessImage are set (older configs).</summary>
    TextureSet,
}

public class MaterialConfig
{
    [JsonPropertyName("Name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("Type")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MaterialConfigType Type { get; set; } = MaterialConfigType.Link;

    [JsonPropertyName("Link")]
    public string Link { get; set; } = "";


    [JsonPropertyName("Color")]
    public System.Drawing.Color? Color { get; set; } = null;


    [JsonPropertyName("PhysicsId")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public CPlugSurface.MaterialId? PhysicsId { get; set; } = null;

    [JsonPropertyName("GameplayId")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public GameplayId? GameplayId { get; set; } = null;

    [JsonPropertyName("BaseTexture")]
    public string? BaseTexture { get; set; } = null;

    /// <summary>Shading model of a Custom material: TDSN, TDOSN, TDOBSN, TDSNE, TDSNI, TDSNI_Night or TIAdd.</summary>
    [JsonPropertyName("Model")]
    public string? Model { get; set; } = null;

    /// <summary>
    /// Asset ids (see ItemConfig.Assets). Used by VegetTree materials (replaces Link) and by Custom materials, where they
    /// become UserTextures (ImgFile: a dds on disk; GameTexture: a path inside the game data).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("ColorImage")]
    public string? ColorImage { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("NormalImage")]
    public string? NormalImage { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("RoughnessImage")]
    public string? RoughnessImage { get; set; }

    /// <summary>Custom materials only: self-illumination texture (TDSNI, TDSNI_Night, TIAdd).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("SelfIllumImage")]
    public string? SelfIllumImage { get; set; }

    /// <summary>Custom materials only: energy texture (TDSNE).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("EnergyImage")]
    public string? EnergyImage { get; set; }

    /// <summary>Custom materials only: glow strength (TDSNI), written as the "SelfIllumScale" constant.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("SelfIllumScale")]
    public float? SelfIllumScale { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("TilingU")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public CPlugMaterialUserInst.ETexAddress? TilingU { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("TilingV")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public CPlugMaterialUserInst.ETexAddress? TilingV { get; set; }

    /// <summary>Custom materials only: texture coordinate animations (at most 2 are used by the game importer).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("UvAnims")]
    public List<UvAnimConfig>? UvAnims { get; set; }

    /// <summary>Asset ids (see ItemConfig.Assets). Only used by materials of meshes that are part of a VegetTree (replaces Link).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("DiffuseBitmap")]
    public string? DiffuseBitmap { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("NormalBitmap")]
    public string? NormalBitmap { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("RoughnessBitmap")]
    public string? RoughnessBitmap { get; set; }

    /// <summary>
    /// VegetTree materials only: kind of the texture set (CPlugVegetTreeModel.TextureSet.U09). Found in the game's
    /// trees: 0 = bark/trunk (UV1 = unwrap/lightmap), 1 = leaf/branch cards (UV1 = per card data, no lightmap),
    /// 2 = bark variant (only VegetMapleTrunk/VegetOakBark, meaning unknown). Null: 0 with PhysicsId, 1 without.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("VegetMaterialKind")]
    public int? VegetMaterialKind { get; set; }
}



/// <summary>
/// Texture coordinate animation of a Custom material (CPlugMaterialUserInst.UvAnims). In-game tests: only works on
/// Model TIAdd with Layer "SelfIllum" on static items; Type "TransLinear" scrolls, "TransSubTexture" plays a flip-book.
/// </summary>
public class UvAnimConfig
{
    [JsonPropertyName("Layer")]
    public string Layer { get; set; } = "SelfIllum";

    /// <summary>TransLinear, TransSubTexture, TransCircular, Rotate, Scale, ... (written as given).</summary>
    [JsonPropertyName("Type")]
    public string Type { get; set; } = "TransLinear";

    /// <summary>Seconds per animation cycle.</summary>
    [JsonPropertyName("Period")]
    public float Period { get; set; } = 1;

    [JsonPropertyName("InputVal")]
    public string InputVal { get; set; } = "GameTime";

    /// <summary>TransLinear: scroll per period along U / V.</summary>
    [JsonPropertyName("SpeedU")]
    public float SpeedU { get; set; } = 0;

    [JsonPropertyName("SpeedV")]
    public float SpeedV { get; set; } = 0;

    /// <summary>TransSubTexture: number of frames and the atlas layout.</summary>
    [JsonPropertyName("FrameCount")]
    public int FrameCount { get; set; } = 0;

    [JsonPropertyName("FramesX")]
    public int FramesX { get; set; } = 0;

    [JsonPropertyName("FramesY")]
    public int FramesY { get; set; } = 0;

    /// <summary>Raw UvAnim.Data; when set it's written instead of the value encoded from the fields above.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("Data")]
    public ulong? Data { get; set; }
}

/// <summary>Entry of the top-level asset registry. Path is relative to the config file unless absolute.</summary>
public class AssetConfig
{
    [JsonPropertyName("Id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("Path")]
    public string Path { get; set; } = string.Empty;

    [JsonPropertyName("Type")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public AssetType Type { get; set; } = AssetType.ImgFile;
}

public class VegetTreeConfig
{
    [JsonPropertyName("Name")]
    public string Name { get; set; } = string.Empty;


    [JsonPropertyName("AngleMaxRotXZDeg")]
    public float AngleMaxRotXZDeg { get; set; } = 0; // not sure what this does.

    [JsonPropertyName("EnableRandomRotationY")]
    public bool EnableRandomRotationY { get; set; } = false; // rotation around Y axis is randomized when placed.

    [JsonPropertyName("ForceNoCollision")]
    public bool ForceNoCollision { get; set; } = false;

    [JsonPropertyName("ImpostorAllPlanesVisible")]
    public bool ImpostorAllPlanesVisible { get; set; } = false;

    [JsonPropertyName("LodDistAtFov90")]
    public float LodDistAtFov90 { get; set; } = 100;

    [JsonPropertyName("PlaneComputeMode")]
    public EPlaneComputeMode PlaneComputeMode { get; set; } = EPlaneComputeMode.Zero; // how is the importer plane positioned

    //  propagation (particle fx)

    [JsonPropertyName("EnablePropagation")]
    public bool EnablePropagation { get; set; } = false;

    [JsonPropertyName("PropagationAtlasGrid")]
    public Int2 PropagationAtlasGrid { get; set; } = (1, 1);

    [JsonPropertyName("PropagationBaseColorBitmap")]
    public string PropagationBaseColorBitmap { get; set; } = string.Empty;

    [JsonPropertyName("PropagationNormalBitmap")]
    public string PropagationNormalBitmap { get; set; } = string.Empty;

    [JsonPropertyName("PropagationConeHalfAngleDeg")]
    public float PropagationConeHalfAngleDeg { get; set; } = 45;

    [JsonPropertyName("PropagationEmissionPositions")]
    public Vec3[] PropagationEmissionPositions { get; set; } = [];

    [JsonPropertyName("PropagationEmissionSpawnRadius")]
    public float PropagationEmissionSpawnRadius { get; set; } = 2.5f;

    [JsonPropertyName("PropagationGroundGenPointCount")]
    public int PropagationGroundGenPointCount { get; set; } = 300;

    [JsonPropertyName("PropagationLeafPerSecondCount")]
    public int PropagationLeafPerSecondCount { get; set; } = 20;

    [JsonPropertyName("PropagationLeafSize")]
    public float PropagationLeafSize { get; set; } = 0.1f;


    [JsonPropertyName("ReceivesPSSM")]
    public bool ReceivesPSSM { get; set; } = true; // probably Parallel-Split Shadow Maps.

    [JsonPropertyName("MaxRandomScaleReductionPerInstance")]
    public float MaxRandomScaleReductionPerInstance { get; set; } = 0.1f;
}

public class MeshConfig
{
    /// <summary>Name of the vegetation tree (see ItemConfig.VegetTrees) this mesh is part of.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("VegetTree")]
    public string? VegetTree { get; set; } = null;

    [JsonPropertyName("Name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("MeshFlags")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MeshFlags MeshFlags { get; set; }

    [JsonPropertyName("TriggerEffect")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public LegacyGameplayId? TriggerEffect { get; set; } = null;

    [JsonPropertyName("WaypointType")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public EWaypointType? WaypointType { get; set; } = null;

    [JsonPropertyName("GameplayMainDir")]
    public Vec3? GameplayMainDir { get; set; } = null;

    [JsonPropertyName("MovingGroup")]
    public string? MovingGroup { get; set; }

    [JsonPropertyName("LightmapSize")]
    public float? LightmapSize { get; set; } = null;

    /// <summary>Name of the variant (see ItemConfig.Variants) this mesh belongs to. Empty = part of every variant.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("Variant")]
    public string? Variant { get; set; } = null;

    [JsonPropertyName("Group")]
    public string? Group { get; set; } = string.Empty;

    /// <summary>
    /// Global LOD indices this mesh has actual geometry for, e.g. [1, 3, 5].
    /// Not necessarily contiguous. Empty = mesh has no LOD variance.
    /// </summary>
    [JsonPropertyName("Lods")]
    public List<int> Lods { get; set; } = [];

    public MeshConfig Clone() => new MeshConfig
    {
        Name = this.Name,
        MeshFlags = this.MeshFlags,
        TriggerEffect = this.TriggerEffect,
        WaypointType = this.WaypointType,
        GameplayMainDir = this.GameplayMainDir,
        MovingGroup = this.MovingGroup,
        LightmapSize = this.LightmapSize,
        Variant = this.Variant,
        VegetTree = this.VegetTree,
        Lods = [.. this.Lods]
    };
}

[Flags]
public enum MeshFlags
{
    None,
    NonCollidable = 1 << 0,
    Invisible = 1 << 1,
    Moving = 1 << 2,
    TriggerEffect = 1 << 3,
    TriggerWaypoint = 1 << 4,
    Socket = 1 << 5,
    SingleMesh = 1 << 6,
    Skip = 1 << 7,

}

public static class MeshFlagsUtils
{
    public static bool HasMeshData(this MeshFlags flags)
    {
        return (flags & (MeshFlags.Socket | MeshFlags.Skip)) == 0;
    }

    public static bool IsTrigger(this MeshFlags flags)
    {
        return (flags & (MeshFlags.TriggerWaypoint | MeshFlags.TriggerEffect)) != 0;
    }
}