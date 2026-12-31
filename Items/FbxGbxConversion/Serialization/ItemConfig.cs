using GBX.NET;
using GBX.NET.Engines.GameData;
using GBX.NET.Engines.Meta;
using GBX.NET.Engines.Plug;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using TM_GenericMapping.Common;
using TM_GenericMapping.Items.MeshCompilation;
using TM_GenericMapping.Templating;
using TmEssentials;
using static GBX.NET.Engines.GameData.CGameItemModel;
using static GBX.NET.Engines.Meta.NPlugDyna_SKinematicConstraint;
using static TM_GenericMapping.Items.ItemPlacementUtils;

namespace TM_GenericMapping.Items.FbxGbxConversion.Serialization;

[Flags]
public enum ItemConversionOptions
{
    None = 0,
    MeshConfigFromObjectNames = 1 << 0,
    IgnoreMeshesWithInvalidMaterials = 1 << 1,
    SkipStaticItemGrouping = 1 << 2,
}

/// <summary>How moving groups with the same mesh but different anchors share it, see MovingMeshSharing.</summary>
public enum MovingMeshSharingMode
{
    /// <summary>only what needs no additional moving object: same anchor to the mesh, or a group that doesn't turn</summary>
    Auto,
    /// <summary>the mesh becomes an attached moving object, every group keeps its own collision</summary>
    KeepCollision,
    /// <summary>mesh and collision become an attached moving object: smallest, but those groups can't be hit</summary>
    NoCollision,
}
public class ItemConfig
{
    [JsonPropertyName("Version")] 
    public int Version { get; set; } = 1;


    [JsonPropertyName("Type")]
    public string Type { get; init; } = "StaticObject";

    [JsonPropertyName("Collection")]
    public string Collection { get; init; } = "Stadium";

    [JsonPropertyName("AuthorName")]
    public string AuthorName { get; set; } = "";

    /// <summary>Tool that wrote the config, with its version ("Blendermania 4.6.0"): goes into the item's mark (<see cref="ItemMark"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("Generator")]
    public string? Generator { get; set; }

    [JsonPropertyName("Name")]
    public string? Name { get; set; } = null;

    [JsonPropertyName("Description")]
    public string? Description { get; set; } = null;


    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("Waypoint")]
    public Waypoint? Waypoint
    {
        get; set;
    }


    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("Placement")]
    public PlacementConfig? Placement
    {
        get; set;
    }

    /// <summary>Variant attachments (SPlacement / SPlacementGroup): points variants with fitting tags attach to.</summary>
    [JsonPropertyName("VariantAttachments")]
    public List<VariantAttachmentConfig> VariantAttachments { get; set; } = new List<VariantAttachmentConfig>();

    /// <summary>Patch attachments (CPlugPlacementPatch prefab entities): strips PlacementClass items snap to.</summary>
    [JsonPropertyName("PatchAttachments")]
    public List<PatchAttachmentConfig> PatchAttachments { get; set; } = new List<PatchAttachmentConfig>();

    [JsonPropertyName("Scale")]
    public float Scale { get; set; } = 1.0f;

    [JsonPropertyName("ScaleOptions")]
    public ScaleConfig? ScaleOptions { get; set; }


    [JsonPropertyName("MovingMeshSharing")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MovingMeshSharingMode MovingMeshSharing { get; set; } = MovingMeshSharingMode.Auto;

    /// <summary>
    /// Moving groups attached to another one (ParentMovingGroupId) have no collision in the game: true = their shape is
    /// replaced by one shared placeholder. Shared parts keep theirs, it is in their files.
    /// </summary>
    [JsonPropertyName("DiscardAttachedCollision")]
    public bool DiscardAttachedCollision { get; set; } = false;

    [JsonPropertyName("DisableAutoCreateSound")]
    public bool? DisableAutoCreateSound { get; set; } = null;


    [JsonPropertyName("Materials")]
    public List<MaterialConfig> Materials { get; set; } = new List<MaterialConfig>();

    [JsonPropertyName("Meshes")]
    public List<MeshConfig> Meshes { get; set; } = new List<MeshConfig>();

    [JsonPropertyName("Lights")]
    public List<LightConfig> Lights { get; set; } = new List<LightConfig>();

    [JsonPropertyName("MovingGroups")]
    public List<MovingGroupConfig> MovingGroups { get; set; } = new List<MovingGroupConfig>();

    /// <summary>Registry of referenced external files (textures etc.). Paths are relative to the config file unless absolute.</summary>
    [JsonPropertyName("Assets")]
    public List<AssetConfig> Assets { get; set; } = new List<AssetConfig>();

    [JsonPropertyName("VegetTrees")]
    public List<VegetTreeConfig> VegetTrees { get; set; } = new List<VegetTreeConfig>();

    [JsonPropertyName("ParticleFx")]
    public List<ParticleFxConfig> ParticleFx { get; set; } = new List<ParticleFxConfig>();

    /// <summary>
    /// Optional. Folder for the emitters of the particle fx: equal emitters of all items become one .ParticleModel.Gbx there.
    /// It holds a folder link to every folder with textures of the fx (see FxEmitterSharing). Null = emitters are embedded.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("FxEmitterFolder")]
    public string? FxEmitterFolder { get; set; } = null;

    /// <summary>Optional. If non-empty the item becomes a variant item with one variant per entry.</summary>
    [JsonPropertyName("Variants")]
    public List<VariantItemConfig> Variants { get; set; } = new List<VariantItemConfig>();

    [JsonPropertyName("Instances")]
    public List<InstanceConfig> Instances { get; set; } = new List<InstanceConfig>();
    [JsonPropertyName("InstanceCollections")]
    public List<InstanceCollectionConfig> InstanceCollections { get; set; } = new List<InstanceCollectionConfig>();

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("LodParameters")]
    public LodParameters? LodParameters
    {
        get; set;
    }

    /// <summary>Optional. Small badges drawn onto the icon (waypoint, moving, effect, scale, ...). Null = no badges.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("IconBadges")]
    public IconBadgeConfig? IconBadges { get; set; } = null;

    [JsonPropertyName("ConversionOptions")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ItemConversionOptions ConversionOptions
    {
        get; set;
    }




    /// <summary>Directory used to resolve relative asset paths. Set automatically when deserialized from a file.</summary>
    [JsonIgnore]
    public string? BaseDirectory { get; set; }

    /// <summary>Resolves an asset id to its path (relative to <see cref="BaseDirectory"/> unless absolute). Null if the id is unknown.</summary>
    public (string Path, AssetType Type)? ResolveAsset(string? assetId)
    {
        if (string.IsNullOrEmpty(assetId))
            return null;
        var asset = Assets.FirstOrDefault(a => a.Id == assetId);
        if (asset is null)
            return null;
        // A game texture is a path inside the game data, not a file next to the config.
        if (asset.Type == AssetType.GameTexture)
            return (asset.Path, asset.Type);
        var path = Path.IsPathRooted(asset.Path) || string.IsNullOrEmpty(BaseDirectory)
            ? asset.Path
            : Path.GetFullPath(Path.Combine(BaseDirectory, asset.Path));
        return (path, asset.Type);
    }

    public static ItemConfig Deserialize(string filePath)
    {
        using var itemInfoStream = File.OpenRead(filePath);
        var config = Deserialize(itemInfoStream);
        config.BaseDirectory = Path.GetDirectoryName(Path.GetFullPath(filePath));
        return config;
    }
    public static ItemConfig Deserialize(Stream itemInfoStream)
    {
        return JsonSerializer.Deserialize<ItemConfig>(itemInfoStream, serializerOptions) ?? throw new InvalidOperationException("Failed to deserialize ItemInfoJson.");
    }
    public static void Serialize(ItemConfig item, string filePath)
    {
        using var itemInfoStream = File.Create(filePath);
        Serialize(item, itemInfoStream);
    }
    public static void Serialize(ItemConfig item, Stream itemInfoStream)
    {
        JsonSerializer.Serialize(itemInfoStream, item, serializerOptions);
    }

    public List<ItemAttachmentLocation> CreateAttachmentLocations(string? variant = null)
    {
        List<ItemAttachmentLocation> locations = new List<ItemAttachmentLocation>();
        foreach(var attachment in VariantAttachments)
        {
            if (variant is not null && !string.IsNullOrEmpty(attachment.Variant) && attachment.Variant != variant)
                continue;
            var definition = new ItemAttachmentDefinition(
                attachment.Options.Select(o => new Dictionary<string, string>(o)).ToList(), 
                ILayout: attachment.Layout);
            for (int i = 0; i < attachment.Positions.Length; i++)
            {
                var location = new ItemAttachmentLocation(attachment.Positions[i], AttachmentRotation(attachment.Rotations[i]), definition);
                locations.Add(location);
            }
           
        }
        return locations;
    }

    /// <summary>An attachment rotation: yaw/pitch/roll in degrees in the config's X/Y/Z. Inverse: <see cref="AttachmentYawPitchRoll"/>.</summary>
    public static Quaternion AttachmentRotation(Vec3 yawPitchRoll)
        => Quaternion.CreateFromYawPitchRoll(yawPitchRoll.X * MathUtils.Deg2Rad, yawPitchRoll.Y * MathUtils.Deg2Rad, yawPitchRoll.Z * MathUtils.Deg2Rad);

    /// <summary>
    /// Inverse of <see cref="AttachmentRotation"/>. CreateFromYawPitchRoll is roll (Z), then pitch (X), then yaw (Y);
    /// its row-vector matrix has M32 = -sin(pitch), M31/M33 = yaw and M12/M22 = roll. At pitch +-90 degrees yaw and
    /// roll turn the same axis: roll is set to 0 and the whole turn goes into yaw.
    /// </summary>
    public static Vec3 AttachmentYawPitchRoll(Quaternion rotation)
    {
        var m = Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(rotation));
        float pitch = MathF.Asin(Math.Clamp(-m.M32, -1f, 1f));
        float yaw, roll;
        if (MathF.Abs(m.M32) < 0.99999f)
        {
            yaw = MathF.Atan2(m.M31, m.M33);
            roll = MathF.Atan2(m.M12, m.M22);
        }
        else
        {
            yaw = MathF.Atan2(-m.M13, m.M11);
            roll = 0;
        }
        return new Vec3(yaw * MathUtils.Rad2Deg, pitch * MathUtils.Rad2Deg, roll * MathUtils.Rad2Deg);
    }

    static JsonSerializerOptions serializerOptions = new JsonSerializerOptions
    {
        WriteIndented = true,
        Converters = {
            new Vec3Converter(),
            new QuaternionJsonConverter(),
            new JsonStringEnumConverter(),
            new ColorJsonConverter(),
            new PlacementParameterConverter(),
            new PatchLayoutConverter(),
            new NPlugItemPlacement_SClassConverter(),
            new NPlugDyna_SKinematicConstraintConverter(),
            new AnimFuncConverter(),
            new SubAnimFuncConverter(),
            new AnimFuncNatConverter(),
            new TransSubTextureInConverter(),
            new NPlugDynaObjectModel_SInstanceParamsConverter()

        }
    };
}

public class InstanceConfig
{
    [JsonPropertyName("Name")]
    public string Name { get; set; } = string.Empty;
    [JsonPropertyName("Collection")]
    public string Collection { get; set; } = string.Empty;

    [JsonPropertyName("MovingGroup")]
    public string? MovingGroup { get; set; } = null;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("Variant")]
    public string? Variant { get; set; } = null;

    [JsonPropertyName("Lods")]
    public List<int> Lods { get; set; } = [];
}
public class InstanceCollectionConfig
{
    [JsonPropertyName("Name")]
    public string Name { get; set; } = string.Empty;
    [JsonPropertyName("Meshes")]
    public List<string> Meshes { get; set; } = new List<string>();
    [JsonPropertyName("Lights")]
    public List<string> Lights { get; set; } = new List<string>();
    [JsonPropertyName("ParticleFx")]
    public List<string> ParticleFx { get; set; } = new List<string>();
    [JsonPropertyName("Instances")]
    public List<string> Instances { get; set; } = new List<string>();

    /// <summary>
    /// Asset ids (<see cref="AssetType.Part"/>) of the shared part files this collection was exported to. Set: instances
    /// of the collection reference these files instead of embedding the collection (the meshes/lights/fx lists above
    /// are then unused). Empty: embedded as usual.
    /// </summary>
    [JsonPropertyName("PartFiles")]
    public List<string> PartFiles { get; set; } = new List<string>();
}
/// <summary>Which badges <see cref="IconBadgeRenderer"/> draws onto the icon. One toggle per badge type.</summary>
public class IconBadgeConfig
{
    [JsonPropertyName("Enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>Optional folder with replacement badge PNGs (same file names as Templates/IconBadges). Missing files use the built-in ones.</summary>
    [JsonPropertyName("Directory")]
    public string? Directory { get; set; } = null;

    /// <summary>
    /// Size of the waypoint, top row, physics and ghost badges in pixels of the 64px icon, 8 to 24. Badges that don't
    /// fit any more are left out. The gameplay effects and the scale text keep their size.
    /// </summary>
    [JsonPropertyName("BadgeSize")]
    public int BadgeSize { get; set; } = IconBadgeRenderer.DefaultBadgeSize;

    [JsonPropertyName("Waypoint")]
    public bool Waypoint { get; set; } = true;
    [JsonPropertyName("Variant")]
    public bool Variant { get; set; } = true;
    [JsonPropertyName("Moving")]
    public bool Moving { get; set; } = true;
    [JsonPropertyName("Podium")]
    public bool Podium { get; set; } = true;
    [JsonPropertyName("Spectator")]
    public bool Spectator { get; set; } = true;
    /// <summary>Placement class with an attachment setup (size group, compatible groups) or patch layouts.</summary>
    [JsonPropertyName("Placement")]
    public bool Placement { get; set; } = true;
    [JsonPropertyName("ParticleFx")]
    public bool ParticleFx { get; set; } = true;
    [JsonPropertyName("Lights")]
    public bool Lights { get; set; } = true;
    [JsonPropertyName("VegetTree")]
    public bool VegetTree { get; set; } = true;
    [JsonPropertyName("Embedded")]
    public bool Embedded { get; set; } = true;
    [JsonPropertyName("Lods")]
    public bool Lods { get; set; } = true;
    [JsonPropertyName("Effect")]
    public bool Effect { get; set; } = true;
    [JsonPropertyName("Physics")]
    public bool Physics { get; set; } = true;
    /// <summary>
    /// Fixed physics badges (physics_&lt;name&gt;.png, e.g. "Ice", see IconBadgeRenderer.PhysicsBadges), bottom one
    /// first, at most <see cref="IconBadgeRenderer.MaxPhysicsBadges"/>. Drawn even when <see cref="Physics"/> is off.
    /// Null: chosen from the materials. Empty: no physics badge.
    /// </summary>
    [JsonPropertyName("PhysicsIcons")]
    public List<string>? PhysicsIcons { get; set; } = null;
    /// <summary>How many physics badges are chosen from the materials (stacked up the left edge), 1 to 4.</summary>
    [JsonPropertyName("MaxPhysics")]
    public int MaxPhysics { get; set; } = 1;
    /// <summary>
    /// Library materials (by Link name, '*' wildcard) whose own surface gets a physics badge without a PhysicsId
    /// override. Materials with an override (PhysicsId set, custom materials) always count.
    /// </summary>
    [JsonPropertyName("PhysicsMaterials")]
    public List<string> PhysicsMaterials { get; set; } = ["Custom*", "Road*", "Platform*", "Penalty"];
    [JsonPropertyName("Ghost")]
    public bool Ghost { get; set; } = true;
    [JsonPropertyName("Scale")]
    public bool Scale { get; set; } = true;
}
public class ScaleConfig
{
    [JsonPropertyName("ScaleAnimationDistance")]
    public bool ScaleAnimationDistance { get; set; } = false;
    [JsonPropertyName("ScaleAnimationTime")]
    public bool ScaleAnimationTime { get; set; } = false;

    [JsonPropertyName("ScalePivots")]
    public bool ScalePivots { get; set; } = true;

    [JsonPropertyName("ScaleMagnets")]
    public bool ScaleMagnets { get; set; } = true;
    
    [JsonPropertyName("ScaleLightRadius")]
    public bool ScaleLightRadius { get; set; } = true;

    [JsonPropertyName("ScaleLightmapSizeOverrides")]
    public bool ScaleLightmapSizeOverrides { get; set; } = true;

}
public class VariantAttachmentConfig
{
    /// <summary>Name of the variant (see ItemConfig.Variants) this attachment belongs to. Empty = part of every variant.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("Variant")]
    public string? Variant { get; set; } = null;

    [JsonPropertyName("Layout")]
    public int Layout { get; set; } = 0;

    [JsonPropertyName("Options")]
    public Dictionary<string, string>[] Options { get; set; } = [];

    [JsonPropertyName("Positions")]
    public Vec3[] Positions { get; set; } = [];

    [JsonPropertyName("Rotations")]
    public Vec3[] Rotations { get; set; } = [];
}

/// <summary>
/// One placement patch: two edge polylines (same point count; A = U 0, B = U 1, V runs along the points) and the
/// group PlacementClass items match with their CompatibleGroupsIds / OnlyOnGroups. Written as a CPlugPlacementPatch
/// prefab entity (identity transform), see PlacementPatchUtils.
/// </summary>
public class PatchAttachmentConfig
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("Name")]
    public string? Name { get; set; } = null;

    /// <summary>Name of the variant (see ItemConfig.Variants) this patch belongs to. Empty = part of every variant.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("Variant")]
    public string? Variant { get; set; } = null;

    [JsonPropertyName("Group")]
    public string Group { get; set; } = "Border";

    [JsonPropertyName("EdgeA")]
    public Vec3[] EdgeA { get; set; } = [];

    [JsonPropertyName("EdgeB")]
    public Vec3[] EdgeB { get; set; } = [];

    /// <summary>
    /// Curves on the surface between edge A and edge B (hump, bowl), each running like the edges. Empty = straight
    /// from edge A to edge B. Resampled to the point count of the edges.
    /// </summary>
    [JsonPropertyName("ProfileCurves")]
    public Vec3[][] ProfileCurves { get; set; } = [];

    /// <summary>
    /// Rotation of the patch frame around the up axis in degrees (chunk 09128000 U19). Vanilla: Border/BorderWall
    /// +-90, Top 180, curved Road 0. Effect not fully known.
    /// </summary>
    [JsonPropertyName("Yaw")]
    public float Yaw { get; set; } = 90f;
}



public class Waypoint
{
    [JsonPropertyName("Type")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public EWaypointType Type { get; set; } = EWaypointType.Checkpoint;

    [JsonPropertyName("NoRespawn")]
    public bool NoRespawn
    {
        get; set;
    }
    [JsonPropertyName("DefaultGravitySpawn")]
    public Vec3? DefaultGravitySpawn { get; set; } = new Vec3(0, -1, 0);

    [JsonPropertyName("TorqueX")]
    public float? TorqueX { get; set; } = 0;

    [JsonPropertyName("TorqueDuration")]
    public int? TorqueDuration { get; set; } = 0;
}


public class LodParameters
{
    /// <summary>
    /// Mismatch between distance value and actual ingame distance (value = 100 => 200 units ingame)
    /// </summary>
    [JsonPropertyName("MaxLodDistances")]
    public List<float> MaxLodDistances { get; set; } = [];
}

public class MovingGroupConfig
{
    [JsonPropertyName("MovingGroupId")]
    public string MovingGroupId
    {
        get; set;
    } = string.Empty;

    [JsonPropertyName("ParentMovingGroupId")]
    public string? ParentMovingGroupId { get; set; } = null;

    [JsonPropertyName("RotationAnchorNode")]
    public string? RotationAnchorNode { get; set; } = null;

    /// <summary>
    /// Collision the converter generates when the group has none of its own (a dyna needs a DynaShape, the game crashes
    /// without one): null = none (the conversion fails), "Point" = one zero-area triangle in the middle of the group's
    /// meshes, "Below" = the same zero-area triangle 10 km below them (TM space, the group's own -Y). Both are real collision: not noticed in tests, but not guaranteed
    /// unhittable (Items/Claude/CollisionOnlyParts CO_06 / CO_08), so the user opts in.
    /// </summary>
    [JsonPropertyName("CollisionPlaceholder")]
    public string? CollisionPlaceholder { get; set; } = null;

    [JsonPropertyName("KinematicMovement")]
    public KinematicMovement KinematicMovement
    {
        get; set;
    } = new KinematicMovement();

    [JsonPropertyName("KinematicModel")]
    public KinematicModelConfig KinematicModel
    {
        get; set;
    } = new KinematicModelConfig();

    public static NPlugDynaObjectModel_SInstanceParams ToInstanceParams(KinematicModelConfig kinematicModelConfig)
    {
        var instanceParams = new NPlugDynaObjectModel_SInstanceParams
        {
            Version = 2,
            PeriodSc = kinematicModelConfig.PeriodicSc,
            TextureId = kinematicModelConfig.TextureId,
            IsKinematic = kinematicModelConfig.IsKinematic,
            PeriodScMax = kinematicModelConfig.PeriodicScMax,
            Phase01 = kinematicModelConfig.Phase01,
            Phase01Max = kinematicModelConfig.Phase01Max,
            CastStaticShadow = kinematicModelConfig.CastStaticShadow,
        };
        return instanceParams;
    }
    public static KinematicModelConfig FromInstanceParams(NPlugDynaObjectModel_SInstanceParams instanceParams)
    {
        var kinematicModelConfig = new KinematicModelConfig
        {
            PeriodicSc = instanceParams.PeriodSc,
            TextureId = instanceParams.TextureId,
            IsKinematic = instanceParams.IsKinematic,
            PeriodicScMax = instanceParams.PeriodScMax,
            Phase01 = instanceParams.Phase01,
            Phase01Max = instanceParams.Phase01Max,
            CastStaticShadow = instanceParams.CastStaticShadow,
        };
        return kinematicModelConfig;
    }
    public static NPlugDyna_SKinematicConstraint ToKinematicConstraint(KinematicMovement kinematicMovementConfig)
    {
        var instanceParams = new NPlugDyna_SKinematicConstraint
        {
            Version = 0,
            TransAxis = kinematicMovementConfig.TransAxis,
            TransMin = kinematicMovementConfig.TransMin,
            TransMax = kinematicMovementConfig.TransMax,
            TransAnimFunc = new NPlugDyna_SKinematicConstraint.AnimFunc()
            {
                IsDuration = true,
                SubFuncs = kinematicMovementConfig.TranslationAnims.Select(sf =>
                {
                    return new NPlugDyna_SKinematicConstraint.SubAnimFunc
                    {
                        Ease = sf.Ease,
                        Reverse = sf.Reverse,
                        Duration = TimeInt32.FromMilliseconds(sf.Duration),
                    };
                }).ToArray()
            },

            RotAxis = kinematicMovementConfig.RotAxis,
            AngleMinDeg = kinematicMovementConfig.AngleMinDeg,
            AngleMaxDeg = kinematicMovementConfig.AngleMaxDeg,
            RotAnimFunc = new NPlugDyna_SKinematicConstraint.AnimFunc()
            {
                IsDuration = true,
                SubFuncs = kinematicMovementConfig.RotationAnims.Select(sf =>
                {
                    return new NPlugDyna_SKinematicConstraint.SubAnimFunc
                    {
                        Ease = sf.Ease,
                        Reverse = sf.Reverse,
                        Duration = TimeInt32.FromMilliseconds(sf.Duration),
                    };
                }).ToArray()
            },

            ShaderTcType = kinematicMovementConfig.MovingTexture != null ? NPlugDyna_SKinematicConstraint.EShaderTcType.TransSubTexture : NPlugDyna_SKinematicConstraint.EShaderTcType.None,
            ShaderTcVersion = 0,
            ShaderTcDataTransSub = new TransSubTextureIn()
            {
                NbSubTexture = kinematicMovementConfig.MovingTexture?.SubTextures ?? 0,
                NbSubTexturePerLine = kinematicMovementConfig.MovingTexture?.SubTexturesPerLine ?? 0,
                NbSubTexturePerColumn = kinematicMovementConfig.MovingTexture?.SubTexturesPerColumn ?? 0,
                TopToBottom = kinematicMovementConfig.MovingTexture?.TopToBottom ?? false
            },
            ShaderTcAnimFunc = kinematicMovementConfig.MovingTexture?.TextureAnims.Select(sf =>
            {
                return new NPlugDyna_SKinematicConstraint.AnimFuncNat
                {
                    Duration = TimeInt32.FromMilliseconds(sf.Duration),
                    TextureId = sf.TextureID,
                };
            }).ToArray() ?? Array.Empty<NPlugDyna_SKinematicConstraint.AnimFuncNat>(),
            SubVersion = 3,
        };
        return instanceParams;
    }
    public static KinematicMovement FromKinematicConstraint(NPlugDyna_SKinematicConstraint kinematicConstraint)
    {
        var kinematicMovement = new KinematicMovement()
        {
            TransAxis = kinematicConstraint.TransAxis,
            TransMin = kinematicConstraint.TransMin,
            TransMax = kinematicConstraint.TransMax,
            TranslationAnims = kinematicConstraint.TransAnimFunc?.SubFuncs?.Select(sf =>
            {
                return new SubAnimFunc
                {
                    Ease = sf.Ease,
                    Reverse = sf.Reverse,
                    Duration = (uint)sf.Duration.TotalMilliseconds, // Milliseconds is only the 0..999 part
                };
            }).ToList() ?? new List<SubAnimFunc>(),

            RotAxis = kinematicConstraint.RotAxis,
            AngleMinDeg = kinematicConstraint.AngleMinDeg,
            AngleMaxDeg = kinematicConstraint.AngleMaxDeg,
            RotationAnims = kinematicConstraint.RotAnimFunc?.SubFuncs?.Select(sf =>
            {
                return new SubAnimFunc
                {
                    Ease = sf.Ease,
                    Reverse = sf.Reverse,
                    Duration = (uint)sf.Duration.TotalMilliseconds, // Milliseconds is only the 0..999 part
                };
            }).ToList() ?? new List<SubAnimFunc>(),

            MovingTexture = kinematicConstraint.ShaderTcType == NPlugDyna_SKinematicConstraint.EShaderTcType.TransSubTexture ? new MovingTextureConfig
            {
                SubTextures = kinematicConstraint.ShaderTcDataTransSub!.NbSubTexture,
                SubTexturesPerLine = kinematicConstraint.ShaderTcDataTransSub.NbSubTexturePerLine,
                SubTexturesPerColumn = kinematicConstraint.ShaderTcDataTransSub.NbSubTexturePerColumn,
                TopToBottom = kinematicConstraint.ShaderTcDataTransSub.TopToBottom,
                TextureAnims = kinematicConstraint.ShaderTcAnimFunc?.Select(sf => new TextureAnim
                {
                    Duration = (uint)sf.Duration.TotalMilliseconds, // Milliseconds is only the 0..999 part
                    TextureID = sf.TextureId,
                }).ToList() ?? new List<TextureAnim>(),
            } : null,
        };

        return kinematicMovement;
    }
}
public class KinematicMovement
{
    [JsonPropertyName("TransAxis")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public EAxis TransAxis
    {
        get; set;
    }

    [JsonPropertyName("TransMin")]
    public float TransMin
    {
        get; set;
    }

    [JsonPropertyName("TransMax")]
    public float TransMax
    {
        get; set;
    }

    [JsonPropertyName("RotAxis")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public EAxis RotAxis
    {
        get; set;
    }

    [JsonPropertyName("AngleMinDeg")]
    public float AngleMinDeg
    {
        get; set;
    }

    [JsonPropertyName("AngleMaxDeg")]
    public float AngleMaxDeg
    {
        get; set;
    }

    [JsonPropertyName("TranslationAnims")]
    public List<SubAnimFunc> TranslationAnims { get; set; } = [];

    [JsonPropertyName("RotationAnims")]
    public List<SubAnimFunc> RotationAnims { get; set; } = [];

    [JsonPropertyName("MovingTexture")]
    public MovingTextureConfig? MovingTexture{ get; set; }


}

public class MovingTextureConfig
{
    /// <summary>
    /// Number of subtextures.. if anims contains texture ids that are not in the range of 0 to SubTextures-1, the last texture will be used instead. (e.g. SubTextures = 4, anims contains texture id 5, then texture id 3 will be used)
    /// </summary>
    [JsonPropertyName("SubTextures")]
    public int SubTextures { get; set; }

    /// <summary>
    /// Number of subtextures per line in the texture atlas. (e.g. 4x4 atlas, SubTexturePerLine = 4, SubTexturePerColumn = 4)
    /// </summary>
    [JsonPropertyName("SubTexturesPerLine")]
    public int SubTexturesPerLine { get; set; }

    /// <summary>
    /// Number of subtextures per column in the texture atlas. (e.g. 4x4 atlas, SubTexturePerLine = 4, SubTexturePerColumn = 4)
    /// </summary>
    [JsonPropertyName("SubTexturesPerColumn")]
    public int SubTexturesPerColumn { get; set; }

    /// <summary>
    /// If true, the texture indexes are counted from top to bottom, otherwise from bottom to top. 
    /// </summary>
    [JsonPropertyName("TopToBottom")]
    public bool TopToBottom { get; set; }

    [JsonPropertyName("TextureAnims")]
    public List<TextureAnim> TextureAnims { get; set; } = [];

}
public class TextureAnim
{
    [JsonPropertyName("Duration")]
    public uint Duration { get; set; }

    [JsonPropertyName("TextureID")]
    public int TextureID { get; set; }
}

public class KinematicModelConfig
{
    [JsonPropertyName("CastStaticShadow")]
    public bool CastStaticShadow { get; set; }

    [JsonPropertyName("IsKinematic")]
    public bool IsKinematic { get; set; } = true;

    [JsonPropertyName("PeriodicSc")]
    public float PeriodicSc { get; set; } = 1;

    [JsonPropertyName("PeriodicScMax")]
    public float PeriodicScMax { get; set; } = -1;

    [JsonPropertyName("Phase01")]
    public float Phase01 { get; set; } = -1;

    [JsonPropertyName("Phase01Max")]
    public float Phase01Max { get; set; } = -1;

    [JsonPropertyName("TextureId")]
    public int TextureId { get; set; } = 0;
}

public class SubAnimFunc
{
    [JsonPropertyName("Ease")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public AnimEase Ease
    {
        get; set;
    }

    [JsonPropertyName("Reverse")]
    public bool Reverse
    {
        get; set;
    }

    [JsonPropertyName("Duration")]
    public uint Duration
    {
        get; set;
    }
}

/// <summary>
/// Places a particle system at the FBX node named <see cref="Name"/> (usually an empty).
/// <see cref="Fx"/> is the inline "tm-fx/1" json whose root is a CPlugFxSystem (see <see cref="MeshCompilation.ParticleFxConverter"/>).
/// </summary>
public class ParticleFxConfig
{
    [JsonPropertyName("Name")]
    public string Name { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("Variant")]
    public string? Variant { get; set; } = null;

    /// <summary>
    /// Fx document ({"format","vfx"}) or a bare CPlugFxSystem node. Kept as raw json because the fx schema is
    /// generated from GBX.NET; .Gbx paths inside it resolve relative to the config file.
    /// </summary>
    [JsonPropertyName("Fx")]
    // nullable: a default (Undefined) JsonElement throws when the config is serialized
    public JsonElement? Fx { get; set; } = null;

    // Fx is shared, not deep-copied: instance clones load through the template's cached fx system anyway
    public ParticleFxConfig Clone() => new ParticleFxConfig
    {
        Name = Name,
        Variant = Variant,
        Fx = Fx,
    };
}

public class LightConfig
{
    [JsonPropertyName("Name")]
    public string Name
    {
        get; set;
    } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("Variant")]
    public string? Variant { get; set; } = null;

    [JsonPropertyName("Type")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MeshCompilation.LightType? Type
    {
        get; set;
    }

    [JsonPropertyName("Color")]
    public System.Drawing.Color Color
    {
        get; set;
    }

    [JsonPropertyName("Intensity")]
    public float Intensity
    {
        get; set;
    }

    [JsonPropertyName("Distance")]
    public float Distance
    {
        get; set;
    }

    [JsonPropertyName("NightOnly")]
    public bool NightOnly
    {
        get; set;
    }

    [JsonPropertyName("PointEmissionRadius")]
    public float PointEmissionRadius
    {
        get; set;
    }

    [JsonPropertyName("PointEmissionLength")]
    public float PointEmissionLength
    {
        get; set;
    }

    [JsonPropertyName("SpotInnerAngle")]
    public float SpotInnerAngle { get; set; } = 40;

    [JsonPropertyName("SpotOuterAngle")]
    public float SpotOuterAngle { get; set; } = 60;

    [JsonPropertyName("SpotEmissionRadius")]
    public float SpotEmissionRadius
    {
        get; set;
    }

    [JsonPropertyName("SpotEmissionLength")]
    public float SpotEmissionLength
    {
        get; set;
    }

    [JsonPropertyName("Advanced")]
    public AdvancedLightConfig? Advanced { get; set; }

    /// <summary>Brightness/colour animation from an image strip; null = not animated.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonPropertyName("Animation")]
    public LightAnimationConfig? Animation { get; set; }

    /// <summary>
    /// Spot only: number of spots side by side inside the cone (GxLightSpot.SubLightCountX), spread by
    /// SpotEmissionRadius. Tested in game: SubLightCountY only makes the light brighter, so it stays 1.
    /// </summary>
    [JsonPropertyName("SpotLightCount")]
    public int SpotLightCount { get; set; } = 1;

    /// <summary>Animation and sub lights only exist on a full CPlugLight, not on the simple light user model.</summary>
    [JsonIgnore]
    public bool RequiresPlugLight => Advanced is not null || Animation is not null || SpotLightCount > 1;


    public LightConfig Clone()
    {
        return new LightConfig
        {
            Name = this.Name,
            Variant = this.Variant,
            Type = this.Type,
            Color = this.Color,
            Intensity = this.Intensity,
            Distance = this.Distance,
            NightOnly = this.NightOnly,
            PointEmissionRadius = this.PointEmissionRadius,
            PointEmissionLength = this.PointEmissionLength,
            SpotInnerAngle = this.SpotInnerAngle,
            SpotOuterAngle = this.SpotOuterAngle,
            SpotEmissionRadius = this.SpotEmissionRadius,
            SpotEmissionLength = this.SpotEmissionLength,
            SpotLightCount = this.SpotLightCount,
            Animation = this.Animation?.Clone(),
            Advanced = this.Advanced != null ? new AdvancedLightConfig
            {
                LightingEnabled = this.Advanced.LightingEnabled,
                SpecularEnabled = this.Advanced.SpecularEnabled,
                CastShadows = this.Advanced.CastShadows,
                AttenuationTension = this.Advanced.AttenuationTension,
                AttenuationDerivativeAtZero = this.Advanced.AttenuationDerivativeAtZero,
                AttenuationHdrRadiusCoefficient = this.Advanced.AttenuationHdrRadiusCoefficient
            } : null
        };
    }
}

/// <summary>
/// CPlugLight.ImageAnim: the game multiplies the light (colour x intensity) with the image, read left -> right over
/// time. Verified in game: only the bottom row counts, the width must be a power of two (other widths stay static),
/// no alpha channel (RGBA never animates), one period covers 512 px of an RGB image (2048 px of a gray one).
/// </summary>
public class LightAnimationConfig
{
    /// <summary>Asset id (see ItemConfig.Assets) of an ImgFile asset (.tga / .png).</summary>
    [JsonPropertyName("Image")]
    public string Image { get; set; } = string.Empty;

    /// <summary>
    /// Game timer name (CPlugLight.AnimTimerName). Tested: RaceTime holds during the countdown and restarts on
    /// respawn, GameTime keeps running, TurboRoulette resets on respawn; other/unknown names behave like GameTime.
    /// </summary>
    [JsonPropertyName("Timer")]
    public string Timer { get; set; } = "RaceTime";

    /// <summary>Seconds per pass; each placed copy picks a random period between min and max.</summary>
    [JsonPropertyName("PeriodMin")]
    public float PeriodMin { get; set; } = 1;

    [JsonPropertyName("PeriodMax")]
    public float PeriodMax { get; set; } = 1;

    public LightAnimationConfig Clone() => new()
    {
        Image = Image,
        Timer = Timer,
        PeriodMin = PeriodMin,
        PeriodMax = PeriodMax,
    };
}

public class AdvancedLightConfig
{
    [JsonPropertyName("LightingEnabled")]
    public bool LightingEnabled { get; set; } = true;
    [JsonPropertyName("SpecularEnabled")]
    public bool SpecularEnabled { get; set; } = true;
    [JsonPropertyName("CastShadows")]
    public bool CastShadows { get; set; } = true;

    [JsonPropertyName("AttenuationTension")]
    public float AttenuationTension { get; set; } = 0.3f;
    [JsonPropertyName("AttenuationDerivativeAtZero")]
    public float AttenuationDerivativeAtZero { get; set; } = -1.5f;
    [JsonPropertyName("AttenuationHdrRadiusCoefficient")]
    public float AttenuationHdrRadiusCoefficient { get; set; } = 0.015625f;

    // possibly more but effect not known
}

public class PlacementConfig
{
    [JsonPropertyName("IsFreelyAnchorable")]
    public bool IsFreelyAnchorable { get; set; } = true;

    [JsonPropertyName("YawOnly")]
    public bool YawOnly { get; set; }

    [JsonPropertyName("NotOnObject")]
    public bool NotOnObject { get; set; }

    [JsonPropertyName("AutoRotation")]
    public bool AutoRotation { get; set; }

    [JsonPropertyName("SwitchPivotManually")]
    public bool SwitchPivotManually { get; set; }

    [JsonPropertyName("GhostMode")]
    public bool GhostMode { get; set; } = true;

    [JsonPropertyName("HasPath")]// not sure what it does
    public bool HasPath { get; set; }

    [JsonPropertyName("CubeCenter")]
    public Vec3? CubeCenter { get; set; }

    [JsonPropertyName("CubeSize")]
    public float CubeSize { get; set; }

    [JsonPropertyName("GridSnapHStep")]
    public float GridSnapHStep { get; set; }

    [JsonPropertyName("GridSnapVStep")]
    public float GridSnapVStep { get; set; }

    [JsonPropertyName("GridSnapHOffset")]
    public float GridSnapHOffset { get; set; }

    [JsonPropertyName("GridSnapVOffset")]
    public float GridSnapVOffset { get; set; }

    [JsonPropertyName("FlyVStep")]
    public float FlyVStep { get; set; }

    [JsonPropertyName("FlyVOffset")]
    public float FlyVOffset { get; set; }

    [JsonPropertyName("PivotSnapDistance")]
    public float PivotSnapDistance { get; set; } = 0;

    [JsonPropertyName("PivotPositions")]
    public List<Vec3>? PivotPositions { get; set; } = [];

    [JsonPropertyName("PivotRotations")]
    public List<Quaternion>? PivotRotations { get; set; } = [];

    [JsonPropertyName("MagnetPositions")]
    public List<Vec3> MagnetPositions { get; set; } = [];
    
    [JsonPropertyName("MagnetRotations")]
    public List<Vec3> MagnetRotations { get; set; } = [];


    [JsonPropertyName("PlacementClass")]
    public PlacementClass? PlacementClass { get; set; }


    public static CGameItemPlacementParam ToPlacementParam(PlacementConfig? placementConfig)
    {
        var placementParamsTemplate = placementConfig?.PlacementClass == null ?
             GbxTemplateLibrary.CreatePlacementParamTemplate() :
             GbxTemplateLibrary.CreatePlacementParamTemplateWithPlacementClass();

        if (placementConfig != null)
        {
            var placementParams = placementParamsTemplate.Value;

            placementParams.YawOnly = placementConfig.YawOnly;
            placementParams.NotOnObject = placementConfig.NotOnObject;
            placementParams.AutoRotation = placementConfig.AutoRotation;
            placementParams.SwitchPivotManually = placementConfig.SwitchPivotManually;
            placementParams.GhostMode = placementConfig.GhostMode;
            placementParams.HasPath = placementConfig.HasPath;
            placementParams.IsFreelyAnchorable = placementConfig.IsFreelyAnchorable;
            placementParams.CubeCenter = placementConfig.CubeCenter ?? Vec3.Zero;
            placementParams.CubeSize = placementConfig.CubeSize;
            placementParams.GridSnapHStep = placementConfig.GridSnapHStep;
            placementParams.GridSnapVStep = placementConfig.GridSnapVStep;
            placementParams.GridSnapHOffset = placementConfig.GridSnapHOffset;
            placementParams.GridSnapVOffset = placementConfig.GridSnapVOffset;
            placementParams.FlyVStep = placementConfig.FlyVStep;
            placementParams.FlyVOffset = placementConfig.FlyVOffset;
            placementParams.PivotSnapDistance = placementConfig.PivotSnapDistance;
            placementParams.PivotPositions = placementConfig.PivotPositions?.ToArray() ?? Array.Empty<Vec3>();
            placementParams.PivotRotations = placementConfig.PivotRotations?.Select(q=>q.ToQuat().Fixed()).ToArray() ?? Array.Empty<Quat>();
            placementParams.MagnetLocs = placementConfig.MagnetPositions.Zip(placementConfig.MagnetRotations, (pos, rot) =>
            {
                var pyr = rot;
                return new CGameItemPlacementParam.MagnetLoc
                {
                    Position = pos,
                    YawPitchRoll = new Vec3(pyr.X, pyr.Y, pyr.Z),
                };
            }).ToArray();

            if (placementConfig.PlacementClass != null)
            {
                var pClass = placementParams.PlacementClass!;

                pClass.SizeGroup = placementConfig.PlacementClass.SizeGroup;
                pClass.CompatibleGroupsIds = placementConfig.PlacementClass.CompatibleGroupsIds?.Select(gid => gid.ToString()).ToArray() ?? Array.Empty<string>();
                pClass.AlwaysUp = placementConfig.PlacementClass.AlwaysUp;
                pClass.AlignToInterior = placementConfig.PlacementClass.AlignToInterior;
                pClass.AlignToWorldDir = placementConfig.PlacementClass.AlignToWorldDir;
                pClass.WorldDir = placementConfig.PlacementClass.WorldDir ?? new Vec3(0, 0, 1);
                pClass.GroupCurPatchLayouts = placementConfig.PlacementClass.GroupCurPatchLayouts?.ToArray() ?? Array.Empty<int>();
                pClass.PatchLayouts = placementConfig.PlacementClass.PatchLayouts?.
                    Select(pl =>
                    {
                        var plc = new NPlugItemPlacement_SClass.PatchLayout
                        {
                            ItemCount = pl.ItemCount,
                            ItemSpacing = pl.ItemSpacing,
                            FillAlign = (int)pl.FillAlign,
                            FillDir = (int)pl.FillDir,
                            U01 = pl.FillOffsetV,
                            U02 = pl.FillOffsetU,
                            NormedPos = pl.NormedPos,
                            OnlyOnGroups = pl.OnlyOnGroups?.ToArray() ?? Array.Empty<string>(),
                            Altitude = pl.Altitude
                        };
                        return plc;
                    }).ToArray() ?? Array.Empty<NPlugItemPlacement_SClass.PatchLayout>();

            }
        }
        return placementParamsTemplate;
    }

    public static PlacementConfig FromPlacementParam(CGameItemPlacementParam placementParam)
    {
        var placementConfig = new PlacementConfig
        {
            YawOnly = placementParam.YawOnly,
            NotOnObject = placementParam.NotOnObject,
            AutoRotation = placementParam.AutoRotation,
            SwitchPivotManually = placementParam.SwitchPivotManually,
            GhostMode = placementParam.GhostMode,
            HasPath = placementParam.HasPath,
            IsFreelyAnchorable = placementParam.IsFreelyAnchorable,
            CubeCenter = placementParam.CubeCenter,
            CubeSize = placementParam.CubeSize,
            GridSnapHStep = placementParam.GridSnapHStep,
            GridSnapVStep = placementParam.GridSnapVStep,
            GridSnapHOffset = placementParam.GridSnapHOffset,
            GridSnapVOffset = placementParam.GridSnapVOffset,
            FlyVStep = placementParam.FlyVStep,
            FlyVOffset = placementParam.FlyVOffset,
            PivotSnapDistance = placementParam.PivotSnapDistance,
            PivotPositions = placementParam.PivotPositions?.ToList() ?? new List<Vec3>(),
            // the Gbx stores W first (see Quat.Fixed() in ToPlacementParam): GBX.NET's X holds W
            PivotRotations = placementParam.PivotRotations?.Select(q => new Quaternion(q.Y, q.Z, q.W, q.X)).ToList() ?? new List<Quaternion>(),
            MagnetPositions = placementParam.MagnetLocs?.Select(ml => ml.Position).ToList() ?? new List<Vec3>(),
            MagnetRotations = placementParam.MagnetLocs?.Select(ml => ml.YawPitchRoll).ToList() ?? new List<Vec3>(),
        };
        if (placementParam.PlacementClass != null)
        {
            var pClass = new PlacementClass
            {
                SizeGroup = placementParam.PlacementClass.SizeGroup,
                CompatibleGroupsIds = placementParam.PlacementClass.CompatibleGroupsIds?.ToList() ?? new List<string>(),
                AlwaysUp = placementParam.PlacementClass.AlwaysUp,
                AlignToInterior = placementParam.PlacementClass.AlignToInterior,
                AlignToWorldDir = placementParam.PlacementClass.AlignToWorldDir,
                WorldDir = placementParam.PlacementClass.WorldDir,
                GroupCurPatchLayouts = placementParam.PlacementClass.GroupCurPatchLayouts?.ToList() ?? new List<int>(),
                PatchLayouts = placementParam.PlacementClass.PatchLayouts?.Select(pl =>
                {
                    return new PlacementPatchLayout
                    {
                        ItemCount = pl.ItemCount,
                        ItemSpacing = pl.ItemSpacing,
                        FillAlign = (FillAlign)pl.FillAlign,
                        FillDir = (FillDir)pl.FillDir,
                        FillOffsetU = pl.U02,
                        FillOffsetV = pl.U01,
                        NormedPos = pl.NormedPos,
                        OnlyOnGroups = pl.OnlyOnGroups?.ToList() ?? new List<string>(),
                        Altitude = pl.Altitude
                    };
                }).ToList() ?? new List<PlacementPatchLayout>(),
            };
            placementConfig.PlacementClass = pClass;
        }
        return placementConfig;
    }
}


public class PlacementClass
{
    [JsonPropertyName("SizeGroup")]
    public string? SizeGroup { get; set; } = null;

    [JsonPropertyName("CompatibleGroupsIds")]
    public List<string>? CompatibleGroupsIds { get; set; } = [];

    [JsonPropertyName("AlwaysUp")]
    public bool AlwaysUp { get; set; } = false;

    [JsonPropertyName("AlignToInterior")]
    public bool AlignToInterior { get; set; } = false;

    [JsonPropertyName("AlignToWorldDir")]
    public bool AlignToWorldDir { get; set; } = false;

    [JsonPropertyName("WorldDir")]
    public Vec3? WorldDir { get; set; } = null;

    [JsonPropertyName("PatchLayouts")]
    public List<PlacementPatchLayout>? PatchLayouts { get; set; } = [];

    [JsonPropertyName("GroupCurPatchLayouts")]
    public List<int>? GroupCurPatchLayouts { get; set; } = [];
}

public class PlacementPatchLayout
{
    /// <summary>0 for automatic count depending on spacing</summary>
    [JsonPropertyName("ItemCount")]
    public int ItemCount { get; set; }

    /// <summary>Space between items</summary>
    [JsonPropertyName("ItemSpacing")]
    public float ItemSpacing { get; set; }

    [JsonPropertyName("FillAlign")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public FillAlign FillAlign { get; set; } = FillAlign.Center;


    [JsonPropertyName("FillDir")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public FillDir FillDir { get; set; } = FillDir.U;

    /// <summary>
    /// Horizontal offset for fill alignment
    /// </summary>
    [JsonPropertyName("FillOffsetU")]
    public float FillOffsetU { get; set; } = 0;

    /// <summary>
    /// Offset for fill alignment in back/front direction (perpendicular to patch plane)
    /// </summary>
    [JsonPropertyName("FillOffsetV")]
    public float FillOffsetV { get; set; } = 0;


    /// <summary>Horizontal position along patch width</summary>
    [JsonPropertyName("NormedPos")]
    public float NormedPos { get; set; } = 0.5f;



    /// <summary>For which patch groups this config applies</summary>
    [JsonPropertyName("OnlyOnGroups")]
    public List<string>? OnlyOnGroups { get; set; } = [];

    /// <summary>Height over patch</summary>
    [JsonPropertyName("Altitude")]
    public float Altitude { get; set; } = 0;
}

//
// Converter
//

public class Vec3Converter : JsonConverter<Vec3>
{
    public override Vec3 Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        var parts = reader.GetString()!.Split(' ');

        return new Vec3(
            float.Parse(parts[0], CultureInfo.InvariantCulture),
            float.Parse(parts[1], CultureInfo.InvariantCulture),
            float.Parse(parts[2], CultureInfo.InvariantCulture)
        );
    }

    public override void Write(Utf8JsonWriter writer, Vec3 value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(
            $"{value.X.ToString(CultureInfo.InvariantCulture)} " +
            $"{value.Y.ToString(CultureInfo.InvariantCulture)} " +
            $"{value.Z.ToString(CultureInfo.InvariantCulture)}"
        );
    }
}

public sealed class ColorJsonConverter : JsonConverter<System.Drawing.Color>
{
    public override System.Drawing.Color Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        var value = reader.GetString();

        return value != null
            ? ColorUtils.FromRGBHex(value)
            : System.Drawing.Color.Black;
    }

    public override void Write(
        Utf8JsonWriter writer,
        System.Drawing.Color value,
        JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToRGBHex());
    }
}

public sealed class PlacementParameterConverter : JsonConverter<CGameItemPlacementParam>
{
    public override CGameItemPlacementParam? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        JsonElement root = document.RootElement;

        var value = new CGameItemPlacementParam
        {
            YawOnly = root.TryGetProperty("YawOnly", out var yawOnly)
                && yawOnly.GetBoolean(),

            NotOnObject = root.TryGetProperty("NotOnObject", out var notOnObject)
                && notOnObject.GetBoolean(),

            AutoRotation = root.TryGetProperty("AutoRotation", out var autoRotation)
                && autoRotation.GetBoolean(),

            SwitchPivotManually = root.TryGetProperty("SwitchPivotManually", out var switchPivotManually)
                && switchPivotManually.GetBoolean(),

            CubeSize = root.GetProperty("CubeSize").GetSingle(),
            GridSnapHStep = root.GetProperty("GridSnapHStep").GetSingle(),
            GridSnapVStep = root.GetProperty("GridSnapVStep").GetSingle(),
            GridSnapHOffset = root.GetProperty("GridSnapHOffset").GetSingle(),
            GridSnapVOffset = root.GetProperty("GridSnapVOffset").GetSingle(),
            FlyVStep = root.GetProperty("FlyVStep").GetSingle(),
            FlyVOffset = root.GetProperty("FlyVOffset").GetSingle(),
            PivotSnapDistance = root.GetProperty("PivotSnapDistance").GetSingle()
        };

        if (root.TryGetProperty("CubeCenter", out var cubeCenter))
        {
            value.CubeCenter =
                cubeCenter.Deserialize<Vec3>(options);
        }

        if (root.TryGetProperty("PivotPositions", out var pivotPositions))
        {
            value.PivotPositions =
                pivotPositions.Deserialize<Vec3[]>(options);
        }

        if (root.TryGetProperty("PivotRotations", out var pivotRotations))
        {
            value.PivotRotations =
                pivotRotations.Deserialize<Quat[]>(options);
        }

        if (root.TryGetProperty("PlacementClass", out var placementClass))
        {
            value.PlacementClass =
                placementClass.Deserialize<NPlugItemPlacement_SClass>(options);
        }

        return value;
    }

    public override void Write(Utf8JsonWriter writer, CGameItemPlacementParam value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();

        writer.WriteBoolean("YawOnly", value.YawOnly);
        writer.WriteBoolean("NotOnObject", value.NotOnObject);
        writer.WriteBoolean("AutoRotation", value.AutoRotation);
        writer.WriteBoolean("SwitchPivotManually", value.SwitchPivotManually);

        writer.WritePropertyName("CubeCenter");
        JsonSerializer.Serialize(writer, value.CubeCenter, options);

        writer.WriteNumber("CubeSize", value.CubeSize);
        writer.WriteNumber("GridSnapHStep", value.GridSnapHStep);
        writer.WriteNumber("GridSnapVStep", value.GridSnapVStep);
        writer.WriteNumber("GridSnapHOffset", value.GridSnapHOffset);
        writer.WriteNumber("GridSnapVOffset", value.GridSnapVOffset);
        writer.WriteNumber("FlyVStep", value.FlyVStep);
        writer.WriteNumber("FlyVOffset", value.FlyVOffset);
        writer.WriteNumber("PivotSnapDistance", value.PivotSnapDistance);

        writer.WritePropertyName("PivotPositions");
        JsonSerializer.Serialize(writer, value.PivotPositions, options);

        writer.WritePropertyName("PivotRotations");
        JsonSerializer.Serialize(writer, value.PivotRotations, options);

        writer.WritePropertyName("PlacementClass");
        JsonSerializer.Serialize(writer, value.PlacementClass, options);

        writer.WriteEndObject();
    }
}
public sealed class PatchLayoutConverter : JsonConverter<NPlugItemPlacement_SClass.PatchLayout>
{
    public override void Write(
        Utf8JsonWriter writer,
        NPlugItemPlacement_SClass.PatchLayout value,
        JsonSerializerOptions options)
    {
        writer.WriteStartObject();

        writer.WriteNumber("ItemCount", value.ItemCount);
        writer.WriteNumber("ItemSpacing", value.ItemSpacing);
        writer.WriteNumber("FillAlign", value.FillAlign);
        writer.WriteNumber("FillDir", value.FillDir);
        writer.WriteNumber("NormedPos", value.NormedPos);
        writer.WriteNumber("U01", value.U01);

        writer.WritePropertyName("OnlyOnGroups");
        JsonSerializer.Serialize(writer, value.OnlyOnGroups, options);

        writer.WriteNumber("Altitude", value.Altitude);
        writer.WriteNumber("U02", value.U02);

        writer.WriteEndObject();
    }

    public override NPlugItemPlacement_SClass.PatchLayout Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        JsonElement root = document.RootElement;

        var value = new NPlugItemPlacement_SClass.PatchLayout
        {
            ItemCount = root.GetProperty("ItemCount").GetInt32(),
            ItemSpacing = root.GetProperty("ItemSpacing").GetSingle(),
            FillAlign = root.GetProperty("FillAlign").GetInt32(),
            FillDir = root.GetProperty("FillDir").GetInt32(),
            NormedPos = root.GetProperty("NormedPos").GetSingle(),
            U01 = root.GetProperty("U01").GetSingle(),
            Altitude = root.GetProperty("Altitude").GetSingle(),
            U02 = root.GetProperty("U02").GetSingle()
        };

        if (root.TryGetProperty("OnlyOnGroups", out var onlyOnGroups))
        {
            value.OnlyOnGroups =
                onlyOnGroups.Deserialize<string[]>(options);
        }

        return value;
    }
}
public sealed class NPlugItemPlacement_SClassConverter
    : JsonConverter<NPlugItemPlacement_SClass>
{
    public override void Write(
        Utf8JsonWriter writer,
        NPlugItemPlacement_SClass value,
        JsonSerializerOptions options)
    {
        writer.WriteStartObject();

        writer.WritePropertyName("SizeGroup");
        writer.WriteStringValue(value.SizeGroup);

        writer.WritePropertyName("CompatibleGroupsIds");
        JsonSerializer.Serialize(writer, value.CompatibleGroupsIds, options);

        writer.WriteBoolean("AlwaysUp", value.AlwaysUp);
        writer.WriteBoolean("AlignToInterior", value.AlignToInterior);
        writer.WriteBoolean("AlignToWorldDir", value.AlignToWorldDir);

        writer.WritePropertyName("WorldDir");
        JsonSerializer.Serialize(writer, value.WorldDir, options);

        writer.WritePropertyName("PatchLayouts");
        JsonSerializer.Serialize(writer, value.PatchLayouts, options);

        writer.WritePropertyName("GroupCurPatchLayouts");
        JsonSerializer.Serialize(writer, value.GroupCurPatchLayouts, options);

        writer.WriteEndObject();
    }

    public override NPlugItemPlacement_SClass Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        JsonElement root = document.RootElement;

        var value = new NPlugItemPlacement_SClass
        {
            SizeGroup =
                root.TryGetProperty("SizeGroup", out var sizeGroup)
                    ? sizeGroup.GetString()
                    : null,

            CompatibleGroupsIds =
                root.TryGetProperty("CompatibleGroupsIds", out var compatibleGroupsIds)
                    ? compatibleGroupsIds.Deserialize<string[]>(options)
                    : null,

            AlwaysUp =
                root.TryGetProperty("AlwaysUp", out var alwaysUp)
                    && alwaysUp.GetBoolean(),

            AlignToInterior =
                root.TryGetProperty("AlignToInterior", out var alignToInterior)
                    && alignToInterior.GetBoolean(),

            AlignToWorldDir =
                root.TryGetProperty("AlignToWorldDir", out var alignToWorldDir)
                    && alignToWorldDir.GetBoolean(),

            WorldDir =
                root.TryGetProperty("WorldDir", out var worldDir)
                    ? worldDir.Deserialize<Vec3>(options)
                    : default,

            PatchLayouts =
                root.TryGetProperty("PatchLayouts", out var patchLayouts)
                    ? patchLayouts.Deserialize<
                        NPlugItemPlacement_SClass.PatchLayout[]>(options)
                    : null,

            GroupCurPatchLayouts =
                root.TryGetProperty("GroupCurPatchLayouts", out var groupCurPatchLayouts)
                    ? groupCurPatchLayouts.Deserialize<int[]>(options)
                    : null
        };

        return value;
    }
}

public sealed class NPlugDyna_SKinematicConstraintConverter
    : JsonConverter<NPlugDyna_SKinematicConstraint>
{
    public override void Write(
        Utf8JsonWriter writer,
        NPlugDyna_SKinematicConstraint value,
        JsonSerializerOptions options)
    {
        writer.WriteStartObject();

        writer.WriteNumber("SubVersion", value.SubVersion);

        writer.WritePropertyName("TransAnimFunc");
        JsonSerializer.Serialize(writer, value.TransAnimFunc, options);

        writer.WritePropertyName("RotAnimFunc");
        JsonSerializer.Serialize(writer, value.RotAnimFunc, options);

        writer.WriteString("ShaderTcType", value.ShaderTcType.ToString());

        writer.WriteNumber("ShaderTcVersion", value.ShaderTcVersion);

        writer.WritePropertyName("ShaderTcAnimFunc");
        JsonSerializer.Serialize(writer, value.ShaderTcAnimFunc, options);

        writer.WritePropertyName("ShaderTcDataTransSub");
        JsonSerializer.Serialize(writer, value.ShaderTcDataTransSub, options);

        writer.WriteString("TransAxis", value.TransAxis.ToString());
        writer.WriteNumber("TransMin", value.TransMin);
        writer.WriteNumber("TransMax", value.TransMax);

        writer.WriteString("RotAxis", value.RotAxis.ToString());
        writer.WriteNumber("AngleMinDeg", value.AngleMinDeg);
        writer.WriteNumber("AngleMaxDeg", value.AngleMaxDeg);

        writer.WriteEndObject();
    }

    public override NPlugDyna_SKinematicConstraint Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;

        var value = new NPlugDyna_SKinematicConstraint
        {
            SubVersion = root.GetProperty("SubVersion").GetInt32(),

            TransAnimFunc = Deserialize<
                NPlugDyna_SKinematicConstraint.AnimFunc>(
                root, "TransAnimFunc", options),

            RotAnimFunc = Deserialize<
                NPlugDyna_SKinematicConstraint.AnimFunc>(
                root, "RotAnimFunc", options),

            ShaderTcType = Enum.Parse<
                NPlugDyna_SKinematicConstraint.EShaderTcType>(
                root.GetProperty("ShaderTcType").GetString()!),

            ShaderTcVersion =
                root.GetProperty("ShaderTcVersion").GetInt32(),

            ShaderTcAnimFunc = Deserialize<
                NPlugDyna_SKinematicConstraint.AnimFuncNat[]>(
                root, "ShaderTcAnimFunc", options),

            ShaderTcDataTransSub = Deserialize<
                NPlugDyna_SKinematicConstraint.TransSubTextureIn>(
                root, "ShaderTcDataTransSub", options),

            TransAxis = Enum.Parse<
                NPlugDyna_SKinematicConstraint.EAxis>(
                root.GetProperty("TransAxis").GetString()!),

            TransMin =
                root.GetProperty("TransMin").GetSingle(),

            TransMax =
                root.GetProperty("TransMax").GetSingle(),

            RotAxis = Enum.Parse<
                NPlugDyna_SKinematicConstraint.EAxis>(
                root.GetProperty("RotAxis").GetString()!),

            AngleMinDeg =
                root.GetProperty("AngleMinDeg").GetSingle(),

            AngleMaxDeg =
                root.GetProperty("AngleMaxDeg").GetSingle()
        };

        return value;
    }

    private static T? Deserialize<T>(
        JsonElement root,
        string property,
        JsonSerializerOptions options)
    {
        if (!root.TryGetProperty(property, out var element) ||
            element.ValueKind == JsonValueKind.Null)
        {
            return default;
        }

        return element.Deserialize<T>(options);
    }
}


// ============================================================
// AnimFunc
// ============================================================

public sealed class AnimFuncConverter
    : JsonConverter<NPlugDyna_SKinematicConstraint.AnimFunc>
{
    public override void Write(
        Utf8JsonWriter writer,
        NPlugDyna_SKinematicConstraint.AnimFunc value,
        JsonSerializerOptions options)
    {
        writer.WriteStartObject();

        writer.WriteBoolean("IsDuration", value.IsDuration);

        writer.WritePropertyName("SubFuncs");
        JsonSerializer.Serialize(writer, value.SubFuncs, options);

        writer.WriteEndObject();
    }

    public override NPlugDyna_SKinematicConstraint.AnimFunc Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;

        return new NPlugDyna_SKinematicConstraint.AnimFunc
        {
            IsDuration =
                root.GetProperty("IsDuration").GetBoolean(),

            SubFuncs = root.TryGetProperty("SubFuncs", out var subFuncs)
                ? subFuncs.Deserialize<
                    NPlugDyna_SKinematicConstraint.SubAnimFunc[]>(options)
                : null
        };
    }
}


// ============================================================
// SubAnimFunc
// ============================================================

public sealed class SubAnimFuncConverter
    : JsonConverter<NPlugDyna_SKinematicConstraint.SubAnimFunc>
{
    public override void Write(
        Utf8JsonWriter writer,
        NPlugDyna_SKinematicConstraint.SubAnimFunc value,
        JsonSerializerOptions options)
    {
        writer.WriteStartObject();

        writer.WriteString("Ease", value.Ease.ToString());

        writer.WriteBoolean("Reverse", value.Reverse);

        writer.WritePropertyName("Duration");
        JsonSerializer.Serialize(writer, value.Duration, options);

        writer.WriteEndObject();
    }

    public override NPlugDyna_SKinematicConstraint.SubAnimFunc Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;

        return new NPlugDyna_SKinematicConstraint.SubAnimFunc
        {
            Ease = Enum.Parse<
                NPlugDyna_SKinematicConstraint.AnimEase>(
                root.GetProperty("Ease").GetString()!),

            Reverse =
                root.GetProperty("Reverse").GetBoolean(),

            Duration = root.TryGetProperty("Duration", out var duration)
                ? duration.Deserialize<TimeInt32>(options)
                : default
        };
    }
}


// ============================================================
// AnimFuncNat
// ============================================================

public sealed class AnimFuncNatConverter
    : JsonConverter<NPlugDyna_SKinematicConstraint.AnimFuncNat>
{
    public override void Write(
        Utf8JsonWriter writer,
        NPlugDyna_SKinematicConstraint.AnimFuncNat value,
        JsonSerializerOptions options)
    {
        writer.WriteStartObject();

        writer.WritePropertyName("Duration");
        JsonSerializer.Serialize(writer, value.Duration, options);

        writer.WriteNumber("TextureId", value.TextureId);

        writer.WriteEndObject();
    }

    public override NPlugDyna_SKinematicConstraint.AnimFuncNat Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;

        return new NPlugDyna_SKinematicConstraint.AnimFuncNat
        {
            Duration = root.TryGetProperty("Duration", out var duration)
                ? duration.Deserialize<TimeInt32>(options)
                : default,

            TextureId =
                root.GetProperty("TextureId").GetInt32()
        };
    }
}


// ============================================================
// TransSubTextureIn
// ============================================================

public sealed class TransSubTextureInConverter
    : JsonConverter<NPlugDyna_SKinematicConstraint.TransSubTextureIn>
{
    public override void Write(
        Utf8JsonWriter writer,
        NPlugDyna_SKinematicConstraint.TransSubTextureIn value,
        JsonSerializerOptions options)
    {
        writer.WriteStartObject();

        writer.WriteNumber("NbSubTexture", value.NbSubTexture);
        writer.WriteNumber("NbSubTexturePerLine", value.NbSubTexturePerLine);
        writer.WriteNumber("NbSubTexturePerColumn", value.NbSubTexturePerColumn);
        writer.WriteBoolean("TopToBottom", value.TopToBottom);

        writer.WriteEndObject();
    }

    public override NPlugDyna_SKinematicConstraint.TransSubTextureIn Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;

        return new NPlugDyna_SKinematicConstraint.TransSubTextureIn
        {
            NbSubTexture =
                root.GetProperty("NbSubTexture").GetInt32(),

            NbSubTexturePerLine =
                root.GetProperty("NbSubTexturePerLine").GetInt32(),

            NbSubTexturePerColumn =
                root.GetProperty("NbSubTexturePerColumn").GetInt32(),

            TopToBottom =
                root.GetProperty("TopToBottom").GetBoolean()
        };
    }
}

public sealed class NPlugDynaObjectModel_SInstanceParamsConverter
    : JsonConverter<NPlugDynaObjectModel_SInstanceParams>
{
    public override void Write(
        Utf8JsonWriter writer,
        NPlugDynaObjectModel_SInstanceParams value,
        JsonSerializerOptions options)
    {
        writer.WriteStartObject();

        writer.WriteNumber("PeriodSc", value.PeriodSc);
        writer.WriteNumber("TextureId", value.TextureId);
        writer.WriteBoolean("IsKinematic", value.IsKinematic);
        writer.WriteNumber("PeriodScMax", value.PeriodScMax);
        writer.WriteNumber("Phase01", value.Phase01);
        writer.WriteNumber("Phase01Max", value.Phase01Max);
        writer.WriteBoolean("CastStaticShadow", value.CastStaticShadow);

        writer.WriteEndObject();
    }

    public override NPlugDynaObjectModel_SInstanceParams Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;

        var value = new NPlugDynaObjectModel_SInstanceParams
        {
            PeriodSc =
                root.GetProperty("PeriodSc").GetSingle(),

            TextureId =
                root.GetProperty("TextureId").GetInt32(),

            IsKinematic =
                root.GetProperty("IsKinematic").GetBoolean(),

            PeriodScMax =
                root.TryGetProperty("PeriodScMax", out var periodScMax)
                    ? periodScMax.GetSingle()
                    : 0f,

            Phase01 =
                root.TryGetProperty("Phase01", out var phase01)
                    ? phase01.GetSingle()
                    : 0f,

            Phase01Max =
                root.TryGetProperty("Phase01Max", out var phase01Max)
                    ? phase01Max.GetSingle()
                    : 0f,

            CastStaticShadow =
                root.TryGetProperty("CastStaticShadow", out var castStaticShadow)
                    && castStaticShadow.GetBoolean()
        };

        return value;
    }
}

public sealed class QuaternionJsonConverter : JsonConverter<Quaternion>
{
    public override Quaternion Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("Expected object for Quaternion");

        float x = 0, y = 0, z = 0, w = 1;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
                return new Quaternion(x, y, z, w);

            if (reader.TokenType != JsonTokenType.PropertyName)
                continue;

            var name = reader.GetString();
            reader.Read();
            var value = reader.GetSingle();
            switch (name?.ToUpperInvariant())
            {
                case "X": x = value; break;
                case "Y": y = value; break;
                case "Z": z = value; break;
                case "W": w = value; break;
            }
        }
        throw new JsonException("Unexpected end of Quaternion object");
    }

    public override void Write(Utf8JsonWriter writer, Quaternion value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteNumber("X", value.X);
        writer.WriteNumber("Y", value.Y);
        writer.WriteNumber("Z", value.Z);
        writer.WriteNumber("W", value.W);
        writer.WriteEndObject();
    }
}
