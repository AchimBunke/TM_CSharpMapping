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
    /// <summary>
    /// A sound embedded in the item (the converter of old Blendermania versions embedded a .Sound.Gbx given as path)
    /// -> its own .Sound.Gbx in ctx.ExtractDirectory/&lt;item&gt;/, added as Sound asset. Its audio files stay where
    /// they are (references rewritten from the item's folder to the new file).
    /// </summary>
    static string? ExtractSound(GbxFbxContext ctx, CPlugSound sound)
    {
        if (ctx.ExtractDirectory is null || ctx.ItemFilePath is null)
            return null;
        try
        {
            // the sound's audio files, resolved from the item's ref table (null = not found)
            var refs = sound.References;
            var slots = new List<(string? Path, Action<string> Set)>
            {
                (refs.PlugFile.Descriptor is GBX.NET.Components.GbxRefTableFile plug ? ctx.ResolveRef(plug) : null,
                 path => refs.PlugFile.Descriptor = Common.NodeRefUtils.CreateFile(path)),
            };
            if (sound is CPlugSoundMulti { AdditionalSounds2: { } more })
                for (var i = 0; i < more.Count; i++)
                {
                    var slot = more.Get(i);
                    slots.Add((slot.Descriptor is GBX.NET.Components.GbxRefTableFile f ? ctx.ResolveRef(f) : null,
                               path => slot.Descriptor = Common.NodeRefUtils.CreateFile(path)));
                }
            string baseName = slots[0].Path is { } first ? Path.GetFileNameWithoutExtension(first) : "Sound";
            string item = Path.GetFileName(ctx.ItemFilePath);
            item = item.Contains('.') ? item[..item.IndexOf('.')] : item;
            string dir = Path.Combine(ctx.ExtractDirectory, item);
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, baseName + ".Sound.Gbx");
            for (var n = 2; ctx.Config.Assets.Any(a => string.Equals(a.Path, file, StringComparison.OrdinalIgnoreCase)); n++)
                file = Path.Combine(dir, $"{baseName}_{n}.Sound.Gbx");    // same audio, other settings
            // copy the audio next to the sound (folder named after it: two sounds may use audio files of the same
            // name), so the extracted sound is self-contained like the addon's own sounds. FxSound7 R1: an extracted
            // sound whose audio stayed in another item's folder lost its sound in game.
            string audioDir = Path.Combine(dir, Path.GetFileName(file)[..^".Sound.Gbx".Length]);
            foreach (var (path, set) in slots)
            {
                if (path is null)
                    continue;
                if (!File.Exists(path))
                {
                    set(path);
                    continue;
                }
                Directory.CreateDirectory(audioDir);
                string copy = Path.Combine(audioDir, Path.GetFileName(path));
                File.Copy(path, copy, overwrite: true);
                set(copy);
            }
            sound.Save(file);
            ctx.Warn($"particle fx: sound embedded in the item written to {file}");
            return GbxMaterialConverter.GetOrAddAsset(ctx, file, AssetType.Sound);
        }
        catch (Exception e)
        {
            ctx.Warn($"particle fx: embedded sound could not be written: {e.Message}");
            return null;
        }
    }

    public static void AddFx(GbxFbxContext ctx, CPlugFxSystem fxSystem, Matrix4x4 world)
    {
        string name = ctx.UniqueName("ParticleFx");
        var writer = new ParticleFxJsonWriter
        {
            // the forward converter reads a bitmap member as asset id (FbxParticleFxConverter.ResolveFileRef); any
            // other string is taken as .Gbx file to embed. The Gbx has the bitmap as file relative to the file
            // holding the reference (the item, or the .ParticleModel.Gbx of a shared emitter).
            BitmapReference = reference => ctx.ResolveRef(reference) is { } file ? GbxMaterialConverter.GetOrAddAsset(ctx, file, AssetType.Bitmap) : reference.FilePath,
            // sound emitters reference their .Sound.Gbx like bitmaps (FbxParticleFxConverter: AssetType.Sound)
            SoundReference = reference => ctx.ResolveRef(reference) is { } file ? GbxMaterialConverter.GetOrAddAsset(ctx, file, AssetType.Sound) : reference.FilePath,
            EmbeddedSound = (sound, _) => ExtractSound(ctx, sound),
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
