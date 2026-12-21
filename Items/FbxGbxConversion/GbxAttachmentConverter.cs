using System.Numerics;
using System.Text.Json;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;

namespace TM_GenericMapping.Items.FbxGbxConversion;

/// <summary>
/// Reverse of ItemConfig.CreateAttachmentLocations: attachment locations -> VariantAttachmentConfig, one per distinct
/// definition (options + layout) with all its positions and rotations. Values in target space; ConfigAxes.ToBlender
/// converts them with the rest of the config.
/// </summary>
internal static class GbxAttachmentConverter
{
    public static void AddLocations(GbxFbxContext ctx, IEnumerable<ItemAttachmentLocation> locations, Matrix4x4 world)
    {
        Matrix4x4.Decompose(world, out _, out var worldRotation, out _);
        foreach (var location in locations)
        {
            // FbxGbxConverter places the attachment group at the container's origin; any other entity transform is
            // applied so the location stays where it is
            var position = Vector3.Transform(location.Position, world);
            var rotation = Quaternion.Concatenate(location.Rotation, worldRotation);

            var attachment = GetOrAddAttachment(ctx, location.Definition);
            attachment.Positions = [.. attachment.Positions, position];
            attachment.Rotations = [.. attachment.Rotations, ItemConfig.AttachmentYawPitchRoll(rotation)];
        }
    }

    /// <summary>
    /// The attachment entry of a definition. Only untagged entries are reused: entries of variants converted before
    /// are tagged already (GbxVariantConverter.TagVariant), the current variant's ones are not yet.
    /// </summary>
    static VariantAttachmentConfig GetOrAddAttachment(GbxFbxContext ctx, ItemAttachmentDefinition definition)
    {
        string options = JsonSerializer.Serialize(definition.Options);
        var existing = ctx.Config.VariantAttachments.FirstOrDefault(a =>
            a.Variant is null && a.Layout == definition.ILayout && JsonSerializer.Serialize(a.Options) == options);
        if (existing is not null)
            return existing;

        var attachment = new VariantAttachmentConfig
        {
            Layout = definition.ILayout,
            Options = definition.Options.Select(o => new Dictionary<string, string>(o)).ToArray(),
        };
        ctx.Config.VariantAttachments.Add(attachment);
        return attachment;
    }
}
