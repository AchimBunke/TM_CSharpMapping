using GBX.NET.Engines.Graphic;
using GBX.NET.Engines.Plug;
using GBX.NET.Inputs;
using System.Numerics;
using TM_GenericMapping.Common;
using TM_GenericMapping.Items.FbxGbxConversion.Importing;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;
using TM_GenericMapping.Messaging;
using static GBX.NET.Engines.Plug.CPlugSkel;
using Quaternion = System.Numerics.Quaternion;

namespace TM_GenericMapping.Items.FbxGbxConversion;

internal class LightDef
{
    public required NormalizedLight Light { get; set; }
    public required LightConfig LightConfig { get; set; }
    public Vector3 Position { get; set; }
    public Quaternion Rotation { get; set; }
    public int GroupIndex { get; set; } = -1;
}

internal class FbxLightConverter
{
    public static ToolResult<List<LightDef>> ExtractLights(ImportedScene scene, ConfigIndex configIndex)
    {
        List<LightDef> lights = new List<LightDef>();

        foreach (var light in scene.Lights)
        {
            if (!TryFindConfigForLight(light.NodeName, configIndex, out var lightConfig))
                return ToolResult.Fail(nameof(FbxLightConverter), ErrorCodes.FbxGbxConverter.MissingLightConfig, light.NodeName);

            string? animationImage = null;
            if (lightConfig!.Animation is { } animation)
            {
                var error = ResolveAnimationImage(animation, configIndex.ItemConfig, out animationImage);
                if (error is not null)
                    return ToolResult.Fail(nameof(FbxLightConverter), ErrorCodes.FbxGbxConverter.InvalidLightAnimation, $"light '{light.NodeName}': {error}");
            }

            var (normalizedLight, position, rotation) = ConvertLight(light, lightConfig!, animationImage);
            lights.Add(new LightDef { Light = normalizedLight, LightConfig = lightConfig!, Position = position, Rotation = rotation });
        }
        return ToolResult.Success(lights, nameof(FbxLightConverter));
    }

    static (NormalizedLight Light, Vector3 Position, Quaternion Rotation) ConvertLight(ImportedLight importedLight, LightConfig lightConfig, string? animationImage)
    {
        var normalizedLight = new NormalizedLight();

        MeshCompilation.LightType lightType = importedLight.Type switch
        {
            ImportedLightType.Directional => MeshCompilation.LightType.Point,
            ImportedLightType.Point => MeshCompilation.LightType.Point,
            ImportedLightType.Spot => MeshCompilation.LightType.Spot,
            ImportedLightType.Area => MeshCompilation.LightType.Area,
            _ => MeshCompilation.LightType.Point,
        };
        if (lightConfig.Type.HasValue)
            lightType = lightConfig.Type.Value;
        var lightUserModel = new CPlugLightUserModel
        {
            Intensity = lightConfig.Intensity,
            Distance = lightConfig.Distance,
            NightOnly = lightConfig.NightOnly,
            PointEmissionRadius = lightConfig.PointEmissionRadius,
            PointEmissionLength = lightConfig.PointEmissionLength,
            SpotInnerAngle = lightConfig.SpotInnerAngle,
            SpotOuterAngle = lightConfig.SpotOuterAngle,
            SpotEmissionSizeX = lightConfig.SpotEmissionRadius,
            SpotEmissionSizeY = lightConfig.SpotEmissionLength,
            Color = new GBX.NET.Vec3(lightConfig.Color.R / 255f, lightConfig.Color.G / 255f, lightConfig.Color.B / 255f)
        };
        var c = lightUserModel.CreateChunk<CPlugLightUserModel.Chunk090F9000>();
        c.Version = 1;
        c.U01 = (int)lightType;

        normalizedLight.LightModel = lightUserModel;
        normalizedLight.Name = lightConfig.Name;

        Matrix4x4.Decompose(importedLight.GlobalTransform, out _, out var nodeRotation, out var translation);

        var rotation = nodeRotation;
        var position = translation;

        if (lightConfig.RequiresPlugLight)
        {
            ItemLightConverter itemLightConverter = new();
            var fakeSocket = new Socket()
            {
                LocalTransform = Iso4Utils.IsoFromTransform(position, rotation),
                JointIndex = -1,
                Name = normalizedLight.Name
            };
            var light = itemLightConverter.ConvertLight(lightUserModel, fakeSocket);

            var cplugLight = light.U03!;
            var gxlight = cplugLight.GxLightModel!;

            if (lightConfig.Advanced is { } advancedLightConfig)
            {
                gxlight.DoLighting = advancedLightConfig.LightingEnabled;
                gxlight.DoSpecular = advancedLightConfig.SpecularEnabled;
                gxlight.IsShadowGen = advancedLightConfig.CastShadows;
                if (gxlight is GxLightBall gxBall)
                {
                    gxBall.AttHyper2DerivAt0 = advancedLightConfig.AttenuationDerivativeAtZero;
                    gxBall.AttHyper2Tension = advancedLightConfig.AttenuationTension;
                    gxBall.AttHdrRadiusCoef = advancedLightConfig.AttenuationHdrRadiusCoefficient;
                }
            }

            if (lightConfig.Animation is { } animation && animationImage is not null)
            {
                // external file reference: saved relative to the item file (e.g. "Anims\Blink.tga");
                // EmbedItems copies it into maps like any other referenced file
                cplugLight.References.ImageAnim.Descriptor = NodeRefUtils.CreateFile(animationImage);
                cplugLight.AnimTimerName = animation.Timer;
                cplugLight.AnimPeriodMin = animation.PeriodMin;
                cplugLight.AnimPeriodMax = Math.Max(animation.PeriodMin, animation.PeriodMax);
            }

            // SubLightCountY only adds brightness (tested in game), so only X is exposed
            if (gxlight is GxLightSpot spot)
                spot.SubLightCountX = (byte)Math.Clamp(lightConfig.SpotLightCount, 1, 255);

            normalizedLight.LightModel = null;
            normalizedLight.Light = light;
        }

        return (normalizedLight, position, rotation);
    }


    /// <summary>Finds the animation image and checks the rules found in game tests; returns an error text or null.</summary>
    static string? ResolveAnimationImage(LightAnimationConfig animation, ItemConfig itemConfig, out string? path)
    {
        path = null;
        if (itemConfig.ResolveAsset(animation.Image) is not { } asset)
            return $"animation image asset '{animation.Image}' is not in Assets";
        if (asset.Type != AssetType.ImgFile)
            return $"animation image asset '{animation.Image}' is a {asset.Type}, needs an ImgFile (.tga / .png)";
        if (!File.Exists(asset.Path))
            return $"animation image not found: {asset.Path}";
        if (animation.PeriodMin <= 0)
            return $"animation period must be > 0 (is {animation.PeriodMin})";

        var info = ReadImageHeader(asset.Path);
        if (info is null)
            return $"animation image must be an uncompressed .tga or a .png: {asset.Path}";
        var (width, hasAlpha) = info.Value;
        // a non power-of-two width keeps the light static in game; RGBA never animates
        if (width <= 0 || (width & (width - 1)) != 0)
            return $"animation image width must be a power of two (is {width}): {asset.Path}";
        if (hasAlpha)
            return $"animation image must not have an alpha channel (RGBA images don't animate): {asset.Path}";

        path = asset.Path;
        return null;
    }

    /// <summary>Width + alpha from the file header; null if it's not a TGA / PNG this check understands.</summary>
    internal static (int Width, bool HasAlpha)? ReadImageHeader(string path)
    {
        var header = new byte[32];
        using (var stream = File.OpenRead(path))
        {
            if (stream.Read(header, 0, header.Length) < 26)
                return null;
        }

        // PNG: IHDR width (big endian) at 16, colour type at 25 (4 = gray + alpha, 6 = RGBA)
        if (header[0] == 0x89 && header[1] == (byte)'P' && header[2] == (byte)'N' && header[3] == (byte)'G')
        {
            int width = (header[16] << 24) | (header[17] << 16) | (header[18] << 8) | header[19];
            return (width, header[25] is 4 or 6);
        }

        if (Path.GetExtension(path).Equals(".tga", StringComparison.OrdinalIgnoreCase))
        {
            // TGA: image type 2 (true colour) / 3 (gray), 10 / 11 = RLE; width (little endian) at 12, bits per pixel at 16
            if (header[2] is not (2 or 3 or 10 or 11))
                return null;
            int width = header[12] | (header[13] << 8);
            return (width, header[16] == 32 || (header[17] & 0x0F) != 0);
        }
        return null;
    }

    static bool TryFindConfigForLight(string lightName, ConfigIndex configIndex, out LightConfig? lightConfig)
    {
        return configIndex.LightConfigsByName.TryGetValue(lightName, out lightConfig);
    }

    static Quaternion FromTo(Vector3 from, Vector3 to)
    {
        from = Vector3.Normalize(from);
        to = Vector3.Normalize(to);

        float dot = Vector3.Dot(from, to);

        if (dot > 0.999999f)
            return Quaternion.Identity;

        if (dot < -0.999999f)
            return Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);

        Vector3 axis = Vector3.Normalize(Vector3.Cross(from, to));
        float angle = MathF.Acos(dot);

        return Quaternion.CreateFromAxisAngle(axis, angle);
    }
}
