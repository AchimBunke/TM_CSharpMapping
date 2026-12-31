using GBX.NET;
using GBX.NET.Engines.GameData;
using GBX.NET.Engines.Meta;
using GBX.NET.Engines.MwFoundations;
using GBX.NET.Engines.Plug;
using GBX.NET.Serialization.Chunking;
using System.Buffers.Binary;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace TM_GenericMapping.Items;

/// <summary>What <see cref="ItemMark.Read"/> found in an item.</summary>
/// <param name="Text">Text of the mark chunk, else of a mesh. Null when only write times are left.</param>
/// <param name="ConverterVersion">Version of this library that built the item, null if unknown (built before marks existed).</param>
/// <param name="Generator">Tool that used the library, e.g. "Blendermania 4.6.0". Null if unknown.</param>
/// <param name="FoundIn">Where marks were found: "chunk", "mesh", "write time".</param>
public sealed record ItemMarkInfo(string? Text, string? ConverterVersion, string? Generator, IReadOnlyList<string> FoundIn);

/// <summary>
/// Open mark in every built item: which version of this library built it, and for which tool. Nothing about the user.
/// Three places, because the game rebuilds items when it saves them into a map (compared 2026-12-31):
/// <list type="bullet">
/// <item>a skippable chunk on the item: every item, lost in maps saved by the game</item>
/// <item>the text of the meshes (CPlugSolid2Model): lost in maps saved by the game</item>
/// <item>the write times of prefabs and meshes: kept in maps saved by the game. The fraction of the second is a release
/// number plus a check value calculated from the seconds, the time itself stays right to the second.</item>
/// </list>
/// </summary>
public static class ItemMark
{
    /// <summary>Same start as the mesh text of older versions ("CSharpMapping ItemCompiler Solid2Model: name").</summary>
    public const string Prefix = "CSharpMapping ItemCompiler";
    const string OldMeshText = Prefix + " Solid2Model";
    const string LocalBuild = "local build";
    const int MaxGeneratorLength = 80;

    /// <summary>Unused class id: the game skips skippable chunks it doesn't know (GBX.NET's signature works the same way).</summary>
    public const uint ChunkId = 0xB1E2D000;

    /// <summary>Releases of this library, oldest first (all "v*" git tags, written by the release workflow). The release number
    /// is the position in this list, 1 = first. Empty in local builds, their number is 0.</summary>
    static readonly string[] releases = LoadReleases();

    public static string Version { get; } = releases.Length == 0
        ? LocalBuild
        : (typeof(ItemMark).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?").Split('+')[0];

    static readonly int releaseNumber = Array.IndexOf(releases, Version) + 1;

    static string[] LoadReleases()
    {
        using var stream = typeof(ItemMark).Assembly.GetManifestResourceStream("TM_GenericMapping.releases.txt");
        if (stream is null)
            return [];
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(tag => tag.TrimStart('v')).ToArray();
    }

    // ---- text

    /// <summary>"CSharpMapping ItemCompiler 0.4.1-alpha.45 | Blendermania 4.6.0", without generator only the first part.</summary>
    public static string CreateText(string? generator)
    {
        var name = new string((generator ?? "").Where(c => !char.IsControl(c) && c != '|').ToArray()).Trim();
        if (name.Length > MaxGeneratorLength)
            name = name[..MaxGeneratorLength].TrimEnd();
        return name.Length == 0 ? $"{Prefix} {Version}" : $"{Prefix} {Version} | {name}";
    }

    public static void AddChunk(CGameItemModel item, string text)
    {
        foreach (var old in item.Chunks.Where(c => c.Id == ChunkId).ToList())
            item.Chunks.Remove(old);
        item.Chunks.Add(new SkippableChunk(ChunkId) { Data = Encoding.UTF8.GetBytes(text) });
    }

    // ---- write time

    const int ReleaseNumbers = 1024;
    const int CheckValues = (int)(TimeSpan.TicksPerSecond / ReleaseNumbers);

    /// <summary>The current time, marked with this version.</summary>
    public static DateTime WriteTime() => MarkTime(DateTime.Now, releaseNumber);

    public static DateTime MarkTime(DateTime time, int number)
    {
        // more releases than numbers: 0 (unknown version) instead of a wrong one
        if (number is < 0 or >= ReleaseNumbers)
            number = 0;
        long seconds = time.ToFileTime() / TimeSpan.TicksPerSecond;
        return DateTime.FromFileTime(seconds * TimeSpan.TicksPerSecond + CheckValue(seconds, number) * (long)ReleaseNumbers + number);
    }

    /// <summary>Release number in a marked time, -1 = not marked.</summary>
    public static int ReadTime(DateTime time)
    {
        long ticks = time.ToFileTime();
        if (ticks <= 0)
            return -1;
        long seconds = ticks / TimeSpan.TicksPerSecond;
        long fraction = ticks % TimeSpan.TicksPerSecond;
        int number = (int)(fraction % ReleaseNumbers);
        return fraction / ReleaseNumbers == CheckValue(seconds, number) ? number : -1;
    }

    static int CheckValue(long seconds, int number)
    {
        Span<byte> data = stackalloc byte[12];
        BinaryPrimitives.WriteInt64LittleEndian(data, seconds);
        BinaryPrimitives.WriteInt32LittleEndian(data[8..], number);
        return (int)(BinaryPrimitives.ReadUInt32LittleEndian(SHA256.HashData(data)) % CheckValues);
    }

    static string? VersionOf(int number)
        => number == 0 ? LocalBuild
            : number <= releases.Length ? releases[number - 1]
            : releases.Length == 0 ? $"release {number}"
            : $"release {number} (newer than this version)";

    // ---- reading

    static void Collect(CMwNod? node, List<CPlugSolid2Model> meshes, List<DateTime> times, int depth)
    {
        if (depth > 32)
            return;
        switch (node)
        {
            case CPlugPrefab prefab:
                if (prefab.FileWriteTime is { } prefabTime)
                    times.Add(prefabTime);
                foreach (var ent in prefab.Ents)
                    Collect(ent.Model, meshes, times, depth + 1);
                break;
            case NPlugItem_SVariantList list:
                foreach (var variant in list.Variants ?? [])
                    Collect(variant.EntityModel, meshes, times, depth + 1);
                break;
            case CGameCommonItemEntityModel common:
                Collect(common.StaticObject, meshes, times, depth + 1);
                break;
            case CPlugStaticObjectModel staticObject:
                Collect(staticObject.Mesh, meshes, times, depth + 1);
                break;
            case CPlugDynaObjectModel dynaObject:
                Collect(dynaObject.Mesh, meshes, times, depth + 1);
                break;
            case CPlugSolid2Model mesh:
                meshes.Add(mesh);
                if (mesh.FileWriteTime is { } meshTime)
                    times.Add(meshTime);
                break;
        }
    }

    /// <summary>The mark of an item, null when it has none. A single write time matches by chance about once in
    /// 10 million / number of releases.</summary>
    public static ItemMarkInfo? Read(CGameItemModel item)
    {
        var foundIn = new List<string>();
        string? text = null;

        if (item.Chunks.OfType<SkippableChunk>().FirstOrDefault(c => c.Id == ChunkId)?.Data is { } data)
        {
            text = Encoding.UTF8.GetString(data);
            foundIn.Add("chunk");
        }

        var meshes = new List<CPlugSolid2Model>();
        var times = new List<DateTime>();
        Collect(item.EntityModel, meshes, times, 0);

        var meshText = meshes.Select(m => m.GetChunk<CPlugSolid2Model.Chunk090BB000>()?.U06)
            .FirstOrDefault(t => t?.StartsWith(Prefix, StringComparison.Ordinal) == true);
        if (meshText is not null)
        {
            text ??= meshText;
            foundIn.Add("mesh");
        }

        // a release this version doesn't know (built with a newer one): believed when two different times agree,
        // a single one would match by chance too often with all numbers allowed
        var numbers = times.Distinct().Select(ReadTime).Where(n => n >= 0).ToList();
        numbers.RemoveAll(n => n > releases.Length && releases.Length > 0 && numbers.Count(m => m == n) < 2);
        if (numbers.Count > 0)
            foundIn.Add("write time");

        if (foundIn.Count == 0)
            return null;

        string? version = null, generator = null;
        if (text is not null && text.StartsWith(Prefix, StringComparison.Ordinal) && !text.StartsWith(OldMeshText, StringComparison.Ordinal))
        {
            var parts = text[Prefix.Length..].Split('|', 2, StringSplitOptions.TrimEntries);
            version = parts[0];
            generator = parts.Length > 1 ? parts[1] : null;
        }
        version ??= numbers.Count > 0 ? VersionOf(numbers.GroupBy(n => n).MaxBy(g => g.Count())!.Key) : null;
        return new ItemMarkInfo(text, version, generator, foundIn);
    }
}
