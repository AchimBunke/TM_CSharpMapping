using System.Numerics;
using System.Text.Json;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;

namespace TM_GenericMapping.Items.FbxGbxConversion;

/// <summary>
/// Reverse of FbxGbxConverter's variant handling. Forward, every variant gets its own container with all meshes and
/// lights that have no Variant or that variant. Backwards, each variant is converted with its elements tagged
/// (GbxMeshConverter), then <see cref="MergeCommon"/> turns an element that is identical in every variant back into one
/// untagged element. An element in only some variants stays one tagged copy per variant (a config element can name one
/// variant only), which compiles the same.
/// </summary>
internal static class GbxVariantConverter
{
    /// <summary>The variant's config entry. The Gbx has no variant names, only tags: named Variant_1, Variant_2, ...</summary>
    public static string AddVariant(GbxFbxContext ctx, NormalizedVariant variant, int index)
    {
        var config = new VariantItemConfig
        {
            Name = ctx.UniqueName($"Variant_{index + 1}"),
            Tags = [.. variant.Tags],
            HiddenInManualCycle = variant.HiddenInManualCycle,
        };
        ctx.Config.Variants.Add(config);
        return config.Name;
    }

    /// <summary>Tags everything converted since the given indices with the variant.</summary>
    public static void TagVariant(GbxFbxContext ctx, string variant, int firstMesh, int firstLight, int firstAttachment, int firstFx,
        int firstInstance, int firstPatch)
    {
        for (int i = firstPatch; i < ctx.Config.PatchAttachments.Count; i++)
            ctx.Config.PatchAttachments[i].Variant = variant;
        for (int i = firstInstance; i < ctx.Config.Instances.Count; i++)
            ctx.Config.Instances[i].Variant = variant;
        // the socket is not tagged: FbxMeshConverter.ExtractSockets uses it for every variant
        for (int i = firstMesh; i < ctx.Config.Meshes.Count; i++)
            if (!ctx.Config.Meshes[i].MeshFlags.HasFlag(MeshFlags.Socket))
                ctx.Config.Meshes[i].Variant = variant;
        for (int i = firstLight; i < ctx.Config.Lights.Count; i++)
            ctx.Config.Lights[i].Variant = variant;
        for (int i = firstAttachment; i < ctx.Config.VariantAttachments.Count; i++)
            ctx.Config.VariantAttachments[i].Variant = variant;
        for (int i = firstFx; i < ctx.Config.ParticleFx.Count; i++)
            ctx.Config.ParticleFx[i].Variant = variant;
    }

    public static void MergeCommon(GbxFbxContext ctx)
    {
        int variantCount = ctx.Config.Variants.Count;
        if (variantCount < 2)
            return;

        var nodesByName = ctx.Scene.RootNode.Children.ToDictionary(n => n.Name);
        var fingerprints = new Dictionary<int, string>();
        var removeMeshes = MergeGroups(ctx.Config.Meshes, m => m.Variant, m => MeshSignature(ctx, m, nodesByName[m.Name], fingerprints), variantCount);
        foreach (var meshConfig in removeMeshes)
        {
            ctx.Config.Meshes.Remove(meshConfig);
            ctx.Scene.RootNode.Children.Remove(nodesByName[meshConfig.Name]);
        }

        var lightsByName = ctx.Scene.Lights.ToDictionary(l => l.NodeName);
        var removeLights = MergeGroups(ctx.Config.Lights, l => l.Variant, l => LightSignature(l, lightsByName[l.Name].GlobalTransform), variantCount);
        foreach (var light in removeLights)
        {
            ctx.Config.Lights.Remove(light);
            ctx.Scene.Lights.Remove(lightsByName[light.Name]);
        }

        foreach (var attachment in MergeGroups(ctx.Config.VariantAttachments, a => a.Variant, AttachmentSignature, variantCount))
            ctx.Config.VariantAttachments.Remove(attachment);
        foreach (var patch in MergeGroups(ctx.Config.PatchAttachments, p => p.Variant, PatchSignature, variantCount))
            ctx.Config.PatchAttachments.Remove(patch);

        foreach (var fx in MergeGroups(ctx.Config.ParticleFx, f => f.Variant, f => FxSignature(f, nodesByName[f.Name].GlobalTransform), variantCount))
        {
            ctx.Config.ParticleFx.Remove(fx);
            ctx.Scene.RootNode.Children.Remove(nodesByName[fx.Name]);
        }

        // shared part instances (GbxPartConverter): same part, moving group and placement in every variant
        foreach (var instance in MergeGroups(ctx.Config.Instances, i => i.Variant,
                     i => $"{i.Collection}|{i.MovingGroup}|{Round(nodesByName[i.Name].GlobalTransform)}", variantCount))
        {
            ctx.Config.Instances.Remove(instance);
            ctx.Scene.RootNode.Children.Remove(nodesByName[instance.Name]);
        }

        RemoveUnusedSceneMeshes(ctx);
    }

    /// <summary>
    /// Groups elements by signature. A group that has the element once in every variant keeps its first element
    /// untagged; the copies of the other variants are returned for removal.
    /// </summary>
    static List<T> MergeGroups<T>(List<T> elements, Func<T, string?> variantOf, Func<T, string> signatureOf, int variantCount) where T : class
    {
        var remove = new List<T>();
        foreach (var group in elements.Where(e => variantOf(e) is not null).GroupBy(signatureOf))
        {
            var onePerVariant = group.GroupBy(variantOf).Select(g => g.First()).ToList();
            if (onePerVariant.Count != variantCount)
                continue;
            var kept = onePerVariant[0];
            if (kept is MeshConfig meshConfig) meshConfig.Variant = null;
            if (kept is LightConfig lightConfig) lightConfig.Variant = null;
            if (kept is VariantAttachmentConfig attachment) attachment.Variant = null;
            if (kept is PatchAttachmentConfig patch) patch.Variant = null;
            if (kept is ParticleFxConfig fx) fx.Variant = null;
            if (kept is InstanceConfig instance) instance.Variant = null;
            remove.AddRange(onePerVariant.Skip(1));
        }
        return remove;
    }

    /// <summary>Everything that makes a mesh element compile the same, except its name and variant.</summary>
    static string MeshSignature(GbxFbxContext ctx, MeshConfig meshConfig, Importing.ImportedNode node, Dictionary<int, string> fingerprints)
    {
        var copy = JsonSerializer.SerializeToNode(meshConfig)!.AsObject();
        copy.Remove("Name");
        copy.Remove("Variant");
        string meshes = string.Join(",", node.MeshIndices.Select(i => Fingerprint(ctx, i, fingerprints)));
        return $"{copy.ToJsonString()} {Round(node.GlobalTransform)} {meshes}";
    }

    static string PatchSignature(PatchAttachmentConfig patch)
    {
        var copy = JsonSerializer.SerializeToNode(patch)!.AsObject();
        copy.Remove("Variant");
        return copy.ToJsonString();
    }

    static string AttachmentSignature(VariantAttachmentConfig attachment)
    {
        var copy = JsonSerializer.SerializeToNode(attachment)!.AsObject();
        copy.Remove("Variant");
        return copy.ToJsonString();
    }

    static string FxSignature(ParticleFxConfig fx, Matrix4x4 transform) => $"{fx.Fx?.GetRawText()} {Round(transform)}";

    static string LightSignature(LightConfig light, Matrix4x4 transform)
    {
        var copy = JsonSerializer.SerializeToNode(light)!.AsObject();
        copy.Remove("Name");
        copy.Remove("Variant");
        return $"{copy.ToJsonString()} {Round(transform)}";
    }

    /// <summary>
    /// A scene mesh by content: visible meshes are shared between variants, but collision and trigger meshes are
    /// created per occurrence, so the index alone would not match.
    /// </summary>
    static string Fingerprint(GbxFbxContext ctx, int meshIndex, Dictionary<int, string> fingerprints)
    {
        if (fingerprints.TryGetValue(meshIndex, out var known))
            return known;
        var mesh = ctx.Scene.Meshes[meshIndex];
        var hash = new HashCode();
        foreach (var p in mesh.Positions)
            hash.Add((MathF.Round(p.X, 3), MathF.Round(p.Y, 3), MathF.Round(p.Z, 3)));
        foreach (int i in mesh.Indices)
            hash.Add(i);
        // the material by content: FbxGbxConverter converts the materials per variant, so equal copies can come back
        string materialName = ctx.Scene.Materials[mesh.MaterialIndex].Name;
        var material = JsonSerializer.SerializeToNode(ctx.Config.Materials.First(m => m.Name == materialName))!.AsObject();
        material.Remove("Name");
        return fingerprints[meshIndex] = $"{material.ToJsonString()}:{mesh.Positions.Length}:{mesh.Indices.Length}:{hash.ToHashCode()}";
    }

    static string Round(Matrix4x4 m) => string.Join(" ", new[] { m.M11, m.M12, m.M13, m.M21, m.M22, m.M23, m.M31, m.M32, m.M33, m.M41, m.M42, m.M43 }
        .Select(v => (MathF.Round(v, 3) + 0f).ToString(System.Globalization.CultureInfo.InvariantCulture)));

    /// <summary>Drops scene meshes no node uses any more (copies of merged elements) and renumbers the rest.</summary>
    static void RemoveUnusedSceneMeshes(GbxFbxContext ctx)
    {
        var nodes = ctx.Scene.CollectNodes().ToList();
        var used = nodes.SelectMany(n => n.MeshIndices).ToHashSet();
        var newIndex = new Dictionary<int, int>();
        var kept = new List<Importing.ImportedMesh>();
        for (int i = 0; i < ctx.Scene.Meshes.Count; i++)
        {
            if (!used.Contains(i))
                continue;
            newIndex[i] = kept.Count;
            kept.Add(ctx.Scene.Meshes[i]);
        }
        ctx.Scene.Meshes.Clear();
        ctx.Scene.Meshes.AddRange(kept);
        foreach (var node in nodes)
            node.MeshIndices = node.MeshIndices.Select(i => newIndex[i]).ToList();
    }
}
