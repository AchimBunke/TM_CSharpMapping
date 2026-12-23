using GBX.NET;
using GBX.NET.Components;
using GBX.NET.Engines.MwFoundations;
using GBX.NET.Engines.Plug;
using GBX.NET.Serialization.Chunking;
using System.Security.Cryptography;
using TM_GenericMapping.Common;

namespace TM_GenericMapping.Items.FbxGbxConversion;

/// <summary>
/// Saves the emitter models of a particle fx as files of their own (.ParticleModel.Gbx, as Nadeo's Fogger8M) and lets the
/// effect nodes reference them. The game counts the emitter models of all different items on a map: above about 1000 some
/// effects keep glowing, above 2048 it logs an overrun. An emitter file counts once for all items that use it, while
/// identical embedded emitters each count (tested in game 2026-12-22).
/// The file name holds a hash of the content, so equal emitters of different items meet in one file and a changed emitter
/// gets a new one: a file never changes once written, items exported earlier keep working.
/// </summary>
internal static class FxEmitterSharing
{
    public const string Extension = ".ParticleModel.Gbx";

    /// <param name="emitterFolder">
    /// Folder for the files. It holds a folder link to every folder with textures of the emitters, their references go
    /// through it; an emitter with a file in a folder without link stays embedded. The game follows such a reference from
    /// the unresolved path of the emitter file (item\..\..\_Assets_FxEmitters\Library_Texture\Image) and loads nothing when that has
    /// more than 13 folders below Items, ".." counted (tested in game 2026-12-23, FxShare4): only one short hop fits.
    /// </param>
    public static void Share(CPlugFxSystem fxSystem, string emitterFolder)
    {
        var folder = FileUtils.ResolveRealPath(emitterFolder)!;
        if (!Directory.Exists(folder))
            return;
        var links = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);       // texture folder -> link to it
        foreach (var link in Directory.GetDirectories(folder).Order(StringComparer.OrdinalIgnoreCase))
            links.TryAdd(FileUtils.ResolveRealPath(link)!, link);

        // one reference table entry per file, however many nodes use it
        var files = new Dictionary<string, GbxRefTableFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var node in EmitterNodes(fxSystem.Root))
        {
            if (node.Emitter is not { } emitter || node.References.Emitter.Descriptor is GbxRefTableFile)
                continue;
            if (!LinkFiles(emitter, links))
                continue;
            var path = SaveOnce(emitter, folder);
            if (!files.TryGetValue(path, out var file))
                files[path] = file = NodeRefUtils.CreateFile(path);
            node.References.Emitter.Descriptor = file;
        }
    }

    static IEnumerable<CPlugFxSystem.EffectNode> EmitterNodes(CPlugFxSystem.EffectNode? node)
    {
        if (node is null)
            yield break;
        if (node.Type == 4)
            yield return node;
        foreach (var child in (node.Children ?? []).Append(node.Child).Append(node.SubSystem?.Root))
            foreach (var found in EmitterNodes(child))
                yield return found;
    }

    /// <summary>Lets the file references of the emitter go through the links. False: not possible, nothing changed.</summary>
    static bool LinkFiles(CPlugParticleEmitterModel emitter, Dictionary<string, string> links)
    {
        var references = new List<NodeRef>();
        CollectFiles(emitter, references, new HashSet<CMwNod>(ReferenceEqualityComparer.Instance));
        var linked = new List<(NodeRef Reference, string Path)>();
        foreach (var reference in references)
        {
            var file = FileUtils.ResolveRealPath(reference.File!.FilePath)!;
            if (!links.TryGetValue(Path.GetDirectoryName(file)!, out var link))
                return false;
            linked.Add((reference, Path.Combine(link, Path.GetFileName(file))));
        }
        foreach (var (reference, path) in linked)   // not NodeRefUtils.CreateFile, which resolves the link
            reference.Descriptor = new GbxRefTable { FileSystemPath = path }.CreateFile(path, 1, false);
        return true;
    }

    static void CollectFiles(CMwNod node, List<NodeRef> files, HashSet<CMwNod> seen)
    {
        if (!seen.Add(node))
            return;
        // the gpu models with the texture hang on anonymous chunk members, not on the node itself
        foreach (var reference in node.EnumerateReferences().Concat(node.Chunks.OfType<Chunk>().SelectMany(c => c.EnumerateReferences())))
        {
            if (reference.Value.File is not null)
                files.Add(reference.Value);
            else if (reference.Value.Node is { } child)
                CollectFiles(child, files, seen);
        }
    }

    static string SaveOnce(CPlugParticleEmitterModel emitter, string folder)
    {
        Directory.CreateDirectory(folder);
        // saved to a file, not to memory: the references are written relative to it
        var temp = Path.Combine(folder, $"~{Guid.NewGuid():N}.tmp");
        try
        {
            emitter.Save(temp);
            var path = Path.Combine(folder, ContentHash(temp) + Extension);
            if (!File.Exists(path))
            {
                try { File.Move(temp, path); }
                catch (IOException) when (File.Exists(path)) { }    // another convert was faster: same content
            }
            return path;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    /// <summary>Hash of the uncompressed content without the signature GBX.NET ends a file with (it holds the time).</summary>
    static string ContentHash(string path)
    {
        using var source = File.OpenRead(path);
        using var content = new MemoryStream();
        Gbx.Decompress(source, content);
        var bytes = content.ToArray().AsSpan();
        var skip = bytes.LastIndexOf("PIKS"u8);         // marker of the last skippable chunk = the signature, after its id
        if (skip >= 4)
            bytes = bytes[..(skip - 4)];
        return Convert.ToHexString(SHA256.HashData(bytes))[..16].ToLowerInvariant();
    }
}
