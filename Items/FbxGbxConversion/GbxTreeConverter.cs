using GBX.NET.Engines.Meta;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;

namespace TM_GenericMapping.Items.FbxGbxConversion;

/// <summary>
/// Reverse of <see cref="FbxVegetTreeConverter.CreateModelTemplate"/>: a CPlugVegetTreeModel -> VegetTreeConfig. Its
/// meshes are written by GbxMeshConverter with MeshConfig.VegetTree set to the returned name.
/// </summary>
internal static class GbxTreeConverter
{
    public static string AddTree(GbxFbxContext ctx, CPlugVegetTreeModel tree)
    {
        var config = new VegetTreeConfig
        {
            Name = ctx.UniqueName("Tree"),
            AngleMaxRotXZDeg = tree.AngleMax_RotXZ_Deg,
            EnableRandomRotationY = tree.EnableRandomRotationY,
            ForceNoCollision = tree.Force_No_Collision,
            ImpostorAllPlanesVisible = tree.Impostor_AllPlanesVisible,
            LodDistAtFov90 = tree.LodDistAtFov90,
            MaxRandomScaleReductionPerInstance = tree.ScaleVar01,
            PropagationEmissionSpawnRadius = tree.PropagationEmissionSpawnRadius,
            PropagationLeafPerSecondCount = tree.PropagationLeafPerSecondCount,
            PropagationLeafSize = tree.PropagationLeafSize,
            PlaneComputeMode = tree.PlaneComputeMode,
            PropagationAtlasGrid = tree.PropagationAtlasGrid,
            PropagationConeHalfAngleDeg = tree.PropagationConeHalfAngleDeg,
            PropagationEmissionPositions = tree.PropagationEmissionPositions ?? [],
            EnablePropagation = tree.PropagationEnable,
            PropagationGroundGenPointCount = tree.PropagationGroundGenPointCount,
            ReceivesPSSM = tree.ReceivesPSSM,
        };

        // the propagation bitmaps are file references relative to the item (Texture.Gbx files)
        if (ctx.ResolveRef(tree.References.PropagationBaseColor.File) is { } baseColor)
            config.PropagationBaseColorBitmap = GbxMaterialConverter.GetOrAddAsset(ctx, baseColor, AssetType.Bitmap);
        if (ctx.ResolveRef(tree.References.PropagationNormal.File) is { } normal)
            config.PropagationNormalBitmap = GbxMaterialConverter.GetOrAddAsset(ctx, normal, AssetType.Bitmap);

        ctx.Config.VegetTrees.Add(config);
        return config.Name;
    }
}
