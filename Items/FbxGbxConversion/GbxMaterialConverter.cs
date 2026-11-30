using GBX.NET.Engines.Plug;
using System.Drawing;
using System.Numerics;
using TM_GenericMapping.Items.FbxGbxConversion.Importing;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;
using static GBX.NET.Engines.Plug.CPlugSurface;

namespace TM_GenericMapping.Items.FbxGbxConversion;

/// <summary>
/// Reverse of <see cref="FbxMaterialConverter"/> (+ <see cref="CustomMaterialUtils.ApplyCustomMaterial"/>):
/// CPlugMaterialUserInst -> MaterialConfig (+ AssetConfigs) and a scene material of the same name.
/// Only identity is written (link, model, asset paths, ids, color). How a material looks in Blender is resolved by the
/// Blender side from that identity.
/// </summary>
internal static class GbxMaterialConverter
{
    public static void Convert(GbxFbxContext ctx)
    {
        foreach (var (key, material) in ctx.Item.MaterialPool)
        {
            if (material.Type != MaterialType.UserInstance || material.MaterialUserInst is null)
            {
                ctx.Warn($"material '{material.Name}': {material.Type} materials are not converted yet, meshes using it are skipped");
                continue;
            }
            var config = ConvertMaterial(material.MaterialUserInst, ctx.UniqueName(material.Name), ctx);
            ctx.SceneMaterialByMaterialKey[key] = AddSceneMaterial(ctx, config);
        }
    }

    /// <summary>
    /// Material for collision-only geometry (CPlugSurface triangles have physics/gameplay ids but no material). The
    /// mesh is exported invisible, so the link only has to be valid: a library material with the same surface id if
    /// there is one. Like Link materials, only ids that differ from the library material are written.
    /// </summary>
    public static int GetOrAddCollisionMaterial(GbxFbxContext ctx, MaterialId physicsId, GameplayId gameplayId)
    {
        if (ctx.CollisionMaterials.TryGetValue((physicsId, gameplayId), out int existing))
            return existing;
        string baseName = gameplayId == GameplayId.None ? $"Collision_{physicsId}" : $"Collision_{physicsId}_{gameplayId}";

        var libraryMaterial = ctx.MaterialLibrary.Materials.Values.FirstOrDefault(m => m.SurfaceIdValue == physicsId.ToString())
            ?? ctx.MaterialLibrary.Materials.Values.FirstOrDefault();
        var config = new MaterialConfig
        {
            Name = ctx.UniqueName(baseName),
            Type = MaterialConfigType.Link,
            Link = libraryMaterial?.Name ?? "",
            PhysicsId = libraryMaterial?.SurfaceId == physicsId ? null : physicsId,
            GameplayId = libraryMaterial?.GameplayId == gameplayId ? null : gameplayId,
        };
        if (libraryMaterial is null)
            ctx.Warn("material library is empty: collision materials have no link");
        int index = AddSceneMaterial(ctx, config);
        ctx.CollisionMaterials[(physicsId, gameplayId)] = index;
        return index;
    }

    /// <summary>
    /// Removes materials no converted mesh uses (e.g. those of moving parts or other variants, which are not converted
    /// yet) and assets only they used. Runs after the meshes: scene material indices are renumbered.
    /// </summary>
    public static void RemoveUnused(GbxFbxContext ctx)
    {
        var used = ctx.Scene.Meshes.Select(m => m.MaterialIndex).ToHashSet();
        var newIndex = new Dictionary<int, int>();
        for (int i = 0; i < ctx.Scene.Materials.Count; i++)
            if (used.Contains(i))
                newIndex[i] = newIndex.Count;

        var unusedNames = ctx.Scene.Materials.Where((_, i) => !used.Contains(i)).Select(m => m.Name).ToHashSet();
        ctx.Scene.Materials.RemoveAll(m => unusedNames.Contains(m.Name));
        ctx.Config.Materials.RemoveAll(m => unusedNames.Contains(m.Name));
        foreach (var mesh in ctx.Scene.Meshes)
            mesh.MaterialIndex = newIndex[mesh.MaterialIndex];

        var usedAssets = ctx.Config.Materials
            .SelectMany(m => new[] { m.ColorImage, m.RoughnessImage, m.NormalImage, m.EnergyImage, m.SelfIllumImage })
            .Where(id => id is not null)
            .ToHashSet();
        ctx.Config.Assets.RemoveAll(a => !usedAssets.Contains(a.Id));
    }

    static int AddSceneMaterial(GbxFbxContext ctx, MaterialConfig config)
    {
        ctx.Config.Materials.Add(config);
        ctx.Scene.Materials.Add(new ImportedMaterial { Name = config.Name, BaseColor = PreviewColor(config) });
        return ctx.Scene.Materials.Count - 1;
    }

    internal static MaterialConfig ConvertMaterial(CPlugMaterialUserInst material, string name, GbxFbxContext ctx)
    {
        // same order as FbxMaterialConverter.ConvertMaterial: UserTextures mean a Custom material
        if (material.UserTextures?.Length > 0)
            return ConvertCustomMaterial(material, name, ctx);
        return ConvertLinkMaterial(material, name, ctx);
    }

    static MaterialConfig ConvertLinkMaterial(CPlugMaterialUserInst material, string name, GbxFbxContext ctx)
    {
        var config = new MaterialConfig { Name = name, Type = MaterialConfigType.Link };

        // the alias with the item's surface id needs no PhysicsId override
        var libraryMaterial = ctx.MaterialLibrary.FindByLinkFull(material.Link, material.SurfacePhysicId);
        // items made in the in-game editor store bare links ("TrackBorders"); recompiling writes the full link instead
        if (libraryMaterial is null && !string.IsNullOrEmpty(material.Link) && !material.Link.Contains('\\'))
            libraryMaterial = ctx.MaterialLibrary.Materials.GetValueOrDefault(material.Link);
        if (libraryMaterial is not null)
        {
            config.Link = libraryMaterial.Name;
            // the library defines default ids; the config only overrides them when the item differs
            if (material.SurfacePhysicId != libraryMaterial.SurfaceId)
                config.PhysicsId = material.SurfacePhysicId;
            if (material.SurfaceGameplayId != libraryMaterial.GameplayId)
                config.GameplayId = material.SurfaceGameplayId;
        }
        else
        {
            // FbxMaterialConverter writes an unknown link as given, so the raw link still compiles to the same reference
            ctx.Warn($"material '{name}': link '{material.Link}' is not in the material library, written as is");
            config.Link = material.Link ?? "";
            config.PhysicsId = material.SurfacePhysicId;
            config.GameplayId = material.SurfaceGameplayId;
        }

        if (!string.IsNullOrEmpty(material.BaseTexture))
            config.BaseTexture = material.BaseTexture;
        if (!string.IsNullOrEmpty(material.Model))
            config.Model = material.Model;
        config.Color = ReadTargetColor(material);
        return config;
    }

    static MaterialConfig ConvertCustomMaterial(CPlugMaterialUserInst material, string name, GbxFbxContext ctx)
    {
        var config = new MaterialConfig
        {
            Name = name,
            Type = MaterialConfigType.Custom,
            Model = material.Model,
            BaseTexture = string.IsNullOrEmpty(material.BaseTexture) ? null : material.BaseTexture,
            // ApplyCustomMaterial only writes ids that are set, a Custom material always has both
            PhysicsId = material.SurfacePhysicId,
            GameplayId = material.SurfaceGameplayId,
            TilingU = material.TilingU,
            TilingV = material.TilingV,
            Color = ReadTargetColor(material),
        };

        foreach (var texture in material.UserTextures ?? [])
        {
            string? slot = CustomMaterialUtils.SlotForLayer(texture.Layer, material.Model);
            if (slot is null || string.IsNullOrEmpty(texture.Texture))
            {
                ctx.Warn($"material '{name}': texture layer {texture.Layer} ('{texture.Texture}') has no config field, left out");
                continue;
            }
            string assetId = GetOrAddAsset(ctx, texture.Texture);
            switch (slot)
            {
                case nameof(MaterialConfig.ColorImage): config.ColorImage = assetId; break;
                case nameof(MaterialConfig.RoughnessImage): config.RoughnessImage = assetId; break;
                case nameof(MaterialConfig.NormalImage): config.NormalImage = assetId; break;
                case nameof(MaterialConfig.EnergyImage): config.EnergyImage = assetId; break;
                case nameof(MaterialConfig.SelfIllumImage): config.SelfIllumImage = assetId; break;
            }
        }

        if (CustomMaterialUtils.TryGetRealConstant(material, "SelfIllumScale", out var scale) && scale.Length > 0)
            config.SelfIllumScale = scale[0];

        if (material.UvAnims?.Length > 0)
        {
            config.UvAnims = material.UvAnims.Select(a =>
            {
                var anim = new UvAnimConfig { Layer = a.Layer ?? "", Type = a.Type ?? "", Period = a.Period, InputVal = a.InputVal ?? "" };
                CustomMaterialUtils.DecodeUvAnimData(anim, a.Data);
                return anim;
            }).ToList();
        }
        return config;
    }

    /// <summary>One asset per distinct texture path, id derived from the file name.</summary>
    static string GetOrAddAsset(GbxFbxContext ctx, string userTexture)
    {
        var (path, type) = CustomMaterialUtils.FromUserTexturePath(userTexture);
        var existing = ctx.Config.Assets.FirstOrDefault(a => a.Type == type && string.Equals(a.Path, path, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
            return existing.Id;

        // "RoadIce_D.dds" -> "RoadIce_D"
        string fileName = Path.GetFileName(path);
        int dot = fileName.IndexOf('.');
        var asset = new AssetConfig { Id = ctx.UniqueName(dot > 0 ? fileName[..dot] : fileName), Path = path, Type = type };
        ctx.Config.Assets.Add(asset);
        return asset.Id;
    }

    /// <summary>TargetColor is stored as linear float bits, the config holds sRGB bytes (see FbxMaterialConverter.ApplyTargetColor).</summary>
    static Color? ReadTargetColor(CPlugMaterialUserInst material)
    {
        if (!CustomMaterialUtils.TryGetRealConstant(material, "TargetColor", out var rgb) || rgb.Length < 3)
            return null;
        static int ToByte(float linear) => (int)MathF.Round(Math.Clamp(FbxMaterialConverter.LinearToSrgb(linear), 0f, 1f) * 255f);
        return Color.FromArgb(ToByte(rgb[0]), ToByte(rgb[1]), ToByte(rgb[2]));
    }

    static Vector4? PreviewColor(MaterialConfig config)
    {
        if (config.Color is not { } c)
            return null;
        // config colors are sRGB, glTF base colors linear
        return new Vector4(FbxMaterialConverter.SrgbToLinear(c.R / 255f), FbxMaterialConverter.SrgbToLinear(c.G / 255f), FbxMaterialConverter.SrgbToLinear(c.B / 255f), 1f);
    }
}
