using GBX.NET;
using GBX.NET.Engines.MwFoundations;
using GBX.NET.Engines.Plug;

namespace TM_GenericMapping.Items.SharedParts;

/// <summary>
/// Registry of node classes a shared part can be written to as its own file, and the file extension Nadeo uses for
/// them (pak: Lamp.Mesh.Gbx, Lamp.HitShape.Gbx, ...). The part conversion saves every registered node it finds; items
/// reference those files. Supporting another node type = one entry here (+ the slot it fills in the item compiler).
/// </summary>
public static class ExternalizableNodes
{
    public static IReadOnlyDictionary<Type, string> Extensions { get; } = new Dictionary<Type, string>
    {
        // use-independent level: the same files serve a static object and a dyna object
        [typeof(CPlugSolid2Model)] = "Mesh",
        [typeof(CPlugSurface)] = "Shape",
    };

    public static bool IsExternalizable(CMwNod node) => Extensions.ContainsKey(node.GetType());

    /// <summary>File name of a part node: "&lt;part&gt;.&lt;extension&gt;.Gbx".</summary>
    public static string FileName(string partName, CMwNod node) => $"{partName}.{Extensions[node.GetType()]}.Gbx";

    /// <summary>Node class of a Gbx file, from its header only. Null if the file can't be read as Gbx.</summary>
    public static Type? ClassOfFile(string path)
    {
        try
        {
            return Gbx.ParseHeaderNode(path)?.GetType();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
