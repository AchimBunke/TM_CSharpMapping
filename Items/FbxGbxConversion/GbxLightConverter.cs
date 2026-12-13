using GBX.NET.Engines.Graphic;
using GBX.NET.Engines.Plug;
using System.Numerics;
using TM_GenericMapping.Items.FbxGbxConversion.Importing;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;

namespace TM_GenericMapping.Items.FbxGbxConversion;

/// <summary>
/// Reverse of <see cref="FbxLightConverter"/>: a model's lights -> LightConfig + scene light. A light is stored either
/// as CPlugLightUserModel (plain config) or, for configs with Advanced settings, as a full CPlugSolid2Model.Light built
/// by ItemLightHelper; both are read back here.
/// </summary>
internal static class GbxLightConverter
{
    public static void AddLights(GbxFbxContext ctx, NormalizedModel model, Matrix4x4 world)
    {
        if (model.Lights.Count == 0)
            return;
        Matrix4x4.Decompose(world, out _, out var anchorRotation, out _);

        foreach (var lightRef in model.Lights)
        {
            if (!ctx.Item.LightPool.TryGetValue(lightRef.LightKey, out var light))
                continue;
            var config = ToLightConfig(ctx, light, ctx.UniqueName("Light"));
            if (config is null)
                continue;

            // reverse of FbxGbxConverter.AssignLightsToGroups:
            // local rotation = rotation * anchor rotation, local position = (position - anchor) rotated by the inverse anchor
            var rotation = lightRef.Rotation * Quaternion.Inverse(anchorRotation);
            var transform = Matrix4x4.CreateFromQuaternion(rotation);
            transform.Translation = Vector3.Transform(lightRef.Position, world);

            ctx.Config.Lights.Add(config);
            ctx.Scene.Lights.Add(new ImportedLight
            {
                NodeName = config.Name,
                Type = config.Type == MeshCompilation.LightType.Spot ? ImportedLightType.Spot : ImportedLightType.Point,
                GlobalTransform = transform,
                Color = new Vector3(config.Color.R, config.Color.G, config.Color.B) / 255f,
                Range = config.Distance,
                SpotInnerAngle = config.SpotInnerAngle,
                SpotOuterAngle = config.SpotOuterAngle,
            });
        }
    }

    static LightConfig? ToLightConfig(GbxFbxContext ctx, NormalizedLight light, string name)
    {
        if (light.LightModel is { } userModel)
            return FromUserModel(userModel, name);
        if (light.Light?.U03?.GxLightModel is { } gxLight)
            return FromGxLight(ctx, light.Light.U03, gxLight, name);
        ctx.Warn($"light '{light.Name}' has no light model, skipped");
        return null;
    }

    /// <summary>Reverse of FbxLightConverter.ConvertLight without Advanced settings.</summary>
    static LightConfig FromUserModel(CPlugLightUserModel userModel, string name) => new()
    {
        Name = name,
        // the type is the chunk's U01, written as (int)LightType by the forward converter
        Type = (MeshCompilation.LightType)(userModel.GetChunk<CPlugLightUserModel.Chunk090F9000>()?.U01 ?? 0),
        Color = ToColor(userModel.Color),
        Intensity = userModel.Intensity,
        Distance = userModel.Distance,
        NightOnly = userModel.NightOnly,
        PointEmissionRadius = userModel.PointEmissionRadius,
        PointEmissionLength = userModel.PointEmissionLength,
        SpotInnerAngle = userModel.SpotInnerAngle,
        SpotOuterAngle = userModel.SpotOuterAngle,
        SpotEmissionRadius = userModel.SpotEmissionSizeX,
        SpotEmissionLength = userModel.SpotEmissionSizeY,
    };

    /// <summary>
    /// Reverse of ItemLightHelper.LightUserModelToLightProperties + the Advanced settings of FbxLightConverter. A spot
    /// is a ball light too: the ball's emitting radius/length hold the spot emission size (the spot fill overwrites
    /// them), so the point emission values of a spot are lost and stay 0.
    /// </summary>
    static LightConfig? FromGxLight(GbxFbxContext ctx, CPlugLight plugLight, GxLight gxLight, string name)
    {
        var config = new LightConfig
        {
            Name = name,
            Color = ToColor(gxLight.Color),
            Intensity = gxLight.Intensity,
            NightOnly = plugLight.NightOnly,
            Advanced = new AdvancedLightConfig
            {
                LightingEnabled = gxLight.DoLighting,
                SpecularEnabled = gxLight.DoSpecular,
                CastShadows = gxLight.IsShadowGen,
            },
        };

        if (gxLight is GxLightBall ball)
        {
            config.Distance = ball.Radius;
            config.Advanced.AttenuationDerivativeAtZero = ball.AttHyper2DerivAt0;
            config.Advanced.AttenuationTension = ball.AttHyper2Tension;
            config.Advanced.AttenuationHdrRadiusCoefficient = ball.AttHdrRadiusCoef;
        }

        switch (gxLight)
        {
            case GxLightSpot spot:
                config.Type = MeshCompilation.LightType.Spot;
                config.SpotLightCount = Math.Max(1, (int)spot.SubLightCountX);
                config.SpotInnerAngle = spot.AngleInner;
                config.SpotOuterAngle = spot.AngleOuter;
                config.SpotEmissionRadius = spot.EmittingRadius;
                config.SpotEmissionLength = spot.EmittingCylinderLenZ;
                break;
            case GxLightBall point:
                config.Type = MeshCompilation.LightType.Point;
                config.PointEmissionRadius = point.EmittingRadius;
                config.PointEmissionLength = point.EmittingCylinderLenZ;
                break;
            default:
                ctx.Warn($"light '{name}': {gxLight.GetType().Name} lights are not converted, skipped");
                return null;
        }

        // the animation image is an external file next to the item (an embedded image can't be written back)
        var imageAnim = plugLight.References.ImageAnim;
        if (ctx.ResolveRef(imageAnim.File) is { } imagePath)
        {
            config.Animation = new LightAnimationConfig
            {
                Image = GbxMaterialConverter.GetOrAddAsset(ctx, imagePath, AssetType.ImgFile),
                Timer = plugLight.AnimTimerName ?? "",
                PeriodMin = plugLight.AnimPeriodMin,
                PeriodMax = plugLight.AnimPeriodMax,
            };
        }
        else if (imageAnim.Node is not null)
            ctx.Warn($"light '{name}': embedded animation image is not imported");
        return config;
    }

    /// <summary>Light colors are stored as 0..1 floats of the config's byte color (no sRGB conversion, see FbxLightConverter).</summary>
    static System.Drawing.Color ToColor(GBX.NET.Vec3 c)
    {
        static int ToByte(float v) => (int)MathF.Round(Math.Clamp(v, 0f, 1f) * 255f);
        return System.Drawing.Color.FromArgb(ToByte(c.X), ToByte(c.Y), ToByte(c.Z));
    }
}
