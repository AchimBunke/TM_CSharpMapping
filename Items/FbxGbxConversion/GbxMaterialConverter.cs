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
            MaterialConfig config;
            if (material.Type == MaterialType.TextureSet)
            {
                // ItemParser makes one pool entry per tree material slot, also for the same TextureSet: equal ones share
                config = ConvertTextureSetMaterial(material, material.Name, ctx);
                var same = ctx.Config.Materials.FirstOrDefault(m => m.Type == MaterialConfigType.TextureSet && m.Name.StartsWith(material.Name)
                    && SameContent(m, config));
                if (same is not null)
                {
                    ctx.SceneMaterialByMaterialKey[key] = ctx.Scene.Materials.FindIndex(m => m.Name == same.Name);
                    continue;
                }
                config.Name = ctx.UniqueName(material.Name);
            }
            else if (material.ExternalMaterialFile is not null && material.MaterialUserInst is not null)
                config = ConvertExternalMaterial(material.MaterialUserInst.Link, ctx.UniqueName(material.Name), ctx);
            else if (material.MaterialUserInst is not null)
                config = ConvertMaterial(material.MaterialUserInst, ctx.UniqueName(material.Name), ctx);
            else
            {
                ctx.Warn($"material '{material.Name}' has no material data, meshes using it are skipped");
                continue;
            }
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
            .SelectMany(m => new[] { m.ColorImage, m.RoughnessImage, m.NormalImage, m.EnergyImage, m.SelfIllumImage, m.DiffuseBitmap, m.NormalBitmap, m.RoughnessBitmap })
            .Concat(ctx.Config.VegetTrees.SelectMany(t => new[] { t.PropagationBaseColorBitmap, t.PropagationNormalBitmap }))
            .Concat(ctx.Config.Lights.Select(l => l.Animation?.Image))
            .Where(id => !string.IsNullOrEmpty(id))
            .ToHashSet();
        // particle fx reference their bitmaps by asset id somewhere inside the fx json
        var fxJson = string.Join("\n", ctx.Config.ParticleFx.Select(f => f.Fx?.GetRawText()));
        var partAssets = ctx.Config.InstanceCollections.SelectMany(c => c.PartFiles).ToHashSet();   // GbxPartConverter
        ctx.Config.Assets.RemoveAll(a => !usedAssets.Contains(a.Id) && !partAssets.Contains(a.Id) && !fxJson.Contains($"\"{a.Id}\""));
    }

    static bool SameContent(MaterialConfig a, MaterialConfig b)
    {
        var x = System.Text.Json.JsonSerializer.SerializeToNode(a)!.AsObject();
        var y = System.Text.Json.JsonSerializer.SerializeToNode(b)!.AsObject();
        x.Remove("Name");
        y.Remove("Name");
        return x.ToJsonString() == y.ToJsonString();
    }

    /// <summary>A copy of a tree's TextureSet material with the given collision ids (see GbxMeshConverter.AddCollisionShape).</summary>
    public static int GetOrAddTreeCollisionMaterial(GbxFbxContext ctx, MaterialConfig treeMaterial, MaterialId physicsId, GameplayId gameplayId)
    {
        string baseName = $"{treeMaterial.Name}_Collision_{physicsId}";
        var existing = ctx.Config.Materials.FirstOrDefault(m => m.Name.StartsWith(baseName) && m.Type == MaterialConfigType.TextureSet
            && m.PhysicsId == physicsId && (m.GameplayId ?? GameplayId.None) == gameplayId);
        if (existing is not null)
            return ctx.Scene.Materials.FindIndex(m => m.Name == existing.Name);

        var config = new MaterialConfig
        {
            Name = ctx.UniqueName(baseName),
            Type = MaterialConfigType.TextureSet,
            ColorImage = treeMaterial.ColorImage,
            NormalImage = treeMaterial.NormalImage,
            RoughnessImage = treeMaterial.RoughnessImage,
            PhysicsId = physicsId,
            GameplayId = gameplayId == GameplayId.None ? null : gameplayId,
        };
        return AddSceneMaterial(ctx, config);
    }

    static int AddSceneMaterial(GbxFbxContext ctx, MaterialConfig config)
    {
        ctx.Config.Materials.Add(config);
        ctx.Scene.Materials.Add(new ImportedMaterial { Name = config.Name, BaseColor = PreviewColor(config) });
        return ctx.Scene.Materials.Count - 1;
    }

    /// <summary>
    /// Material referenced as an external CPlugMaterial file (Nadeo items, see ItemParser.TryParseSolid2Material): only the
    /// link is known, so the library entry decides the ids. The file path is relative to some game folder, so a library
    /// entry whose LinkFull ends with the same folders counts too.
    /// </summary>
    static MaterialConfig ConvertExternalMaterial(string? link, string name, GbxFbxContext ctx)
    {
        var config = new MaterialConfig { Name = name, Type = MaterialConfigType.Link };
        var libraryMaterial = ctx.MaterialLibrary.FindByLinkFull(link);
        if (libraryMaterial is null && !string.IsNullOrEmpty(link))
        {
            string tail = link.StartsWith("Media\\", StringComparison.OrdinalIgnoreCase) ? link["Media\\".Length..] : link;
            libraryMaterial = ctx.MaterialLibrary.Materials.Values.FirstOrDefault(m =>
                m.LinkFull.Replace('/', '\\').EndsWith("\\" + tail, StringComparison.OrdinalIgnoreCase));
        }
        if (libraryMaterial is not null)
            config.Link = libraryMaterial.Name;
        else
        {
            ctx.Warn($"material '{name}': game material '{link}' is not in the material library, written as is");
            config.Link = link ?? "";
        }
        return config;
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

    /// <summary>
    /// Reverse of FbxVegetTreeConverter.ResolveTextureAssets + ItemCompiler.ResolveTextureSet: a tree material. A Gbx
    /// has the TextureSet with file references relative to the item; FbxGbxConverter's NormalizedItem (before
    /// ItemCompiler) has the resolved assets. Images are .dds files (ImgFile), bitmaps .Texture.Gbx files (Bitmap).
    /// </summary>
    static MaterialConfig ConvertTextureSetMaterial(NormalizedMaterial material, string name, GbxFbxContext ctx)
    {
        var config = new MaterialConfig { Name = name, Type = MaterialConfigType.TextureSet };
        string? Asset(string? path, AssetType type) => path is null ? null : GetOrAddAsset(ctx, path, type);

        if (material.TextureSet is { } textureSet)
        {
            var refs = textureSet.References;
            config.ColorImage = Asset(ctx.ResolveRef(refs.ColorImage.File), AssetType.ImgFile);
            config.NormalImage = Asset(ctx.ResolveRef(refs.NormalImage.File), AssetType.ImgFile);
            config.RoughnessImage = Asset(ctx.ResolveRef(refs.RoughnessImage.File), AssetType.ImgFile);
            config.DiffuseBitmap = Asset(ctx.ResolveRef(refs.U01.File), AssetType.Bitmap);
            config.NormalBitmap = Asset(ctx.ResolveRef(refs.U02.File), AssetType.Bitmap);
            config.RoughnessBitmap = Asset(ctx.ResolveRef(refs.U03.File), AssetType.Bitmap);
            // U09 = material kind (0 bark, 1 leaf cards, 2 bark variant). The physics id itself is not stored in a
            // texture set; leaf cards have none (old configs derive the kind from it), bark gets any id
            config.VegetMaterialKind = textureSet.U09;
            config.PhysicsId = textureSet.U09 == 1 ? null : MaterialId.Concrete;
        }
        else if (material.TextureAssets is { } assets)
        {
            config.ColorImage = Asset(assets.ColorImage?.Path, assets.ColorImage?.Type ?? AssetType.ImgFile);
            config.NormalImage = Asset(assets.NormalImage?.Path, assets.NormalImage?.Type ?? AssetType.ImgFile);
            config.RoughnessImage = Asset(assets.RoughnessImage?.Path, assets.RoughnessImage?.Type ?? AssetType.ImgFile);
            config.DiffuseBitmap = Asset(assets.DiffuseBitmap?.Path, assets.DiffuseBitmap?.Type ?? AssetType.Bitmap);
            config.NormalBitmap = Asset(assets.NormalBitmap?.Path, assets.NormalBitmap?.Type ?? AssetType.Bitmap);
            config.RoughnessBitmap = Asset(assets.RoughnessBitmap?.Path, assets.RoughnessBitmap?.Type ?? AssetType.Bitmap);
            config.PhysicsId = assets.SurfacePhysicsId;
            config.GameplayId = assets.SurfaceGameplayId;
            config.VegetMaterialKind = assets.VegetMaterialKind;
        }
        else
            ctx.Warn($"material '{name}': TextureSet without textures");
        return config;
    }

    /// <summary>One asset per distinct texture path, id derived from the file name.</summary>
    static string GetOrAddAsset(GbxFbxContext ctx, string userTexture)
    {
        var (path, type) = CustomMaterialUtils.FromUserTexturePath(userTexture);
        return GetOrAddAsset(ctx, path, type);
    }

    internal static string GetOrAddAsset(GbxFbxContext ctx, string path, AssetType type)
    {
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
