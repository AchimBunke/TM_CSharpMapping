using GBX.NET.Engines.Plug;
using System.Numerics;
using System.Text.Json;
using TM_GenericMapping.Items.FbxGbxConversion.Importing;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;

namespace TM_GenericMapping.Items.FbxGbxConversion;

/// <summary>
/// Reverse of <see cref="FbxParticleFxConverter"/>: a placed CPlugFxSystem -> ParticleFxConfig with the fx as
/// "tm-fx/1" json (ParticleFxJsonWriter, the inverse of ParticleFxConverter) + an empty scene node at its place.
/// </summary>
internal static class GbxFxConverter
{
    public static void AddFx(GbxFbxContext ctx, CPlugFxSystem fxSystem, Matrix4x4 world)
    {
        string name = ctx.UniqueName("ParticleFx");
        var writer = new ParticleFxJsonWriter
        {
            // the forward converter reads a bitmap member as asset id (FbxParticleFxConverter.ResolveFileRef); any
            // other string is taken as .Gbx file to embed. The Gbx has the bitmap as file relative to the item.
            BitmapReference = path => ctx.ResolveItemFile(path) is { } file ? GbxMaterialConverter.GetOrAddAsset(ctx, file, AssetType.Bitmap) : path,
        };
        var document = writer.WriteDocument(fxSystem);
        foreach (var warning in writer.Warnings)
            ctx.Warn($"particle fx: {warning}");

        ctx.Config.ParticleFx.Add(new ParticleFxConfig { Name = name, Fx = JsonSerializer.SerializeToElement(document) });
        ctx.Scene.RootNode.Children.Add(new ImportedNode
        {
            Name = name,
            LocalTransform = world,
            GlobalTransform = world,
            Parent = ctx.Scene.RootNode,
        });
    }
}
