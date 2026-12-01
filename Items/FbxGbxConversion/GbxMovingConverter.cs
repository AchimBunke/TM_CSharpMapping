using System.Numerics;
using System.Text.Json;
using TM_GenericMapping.Items.FbxGbxConversion.Importing;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;

namespace TM_GenericMapping.Items.FbxGbxConversion;

/// <summary>
/// Reverse of the moving group part of <see cref="NodeGrouper"/>: a Dynamic entity (kinematic constraint + instance
/// params) -> MovingGroupConfig. Its meshes get MeshFlags.Moving and the group id (GbxMeshConverter).
///
/// The forward converter anchors a moving group at its RotationAnchorNode, or without one at the first node's position
/// with no rotation, and the constraint axes follow that anchor. Mesh nodes are written at their entity's transform,
/// so an unrotated entity needs nothing more; a rotated one gets an empty anchor node with the entity transform.
/// </summary>
internal static class GbxMovingConverter
{
    /// <summary>
    /// The moving group of a Dynamic entity. Entities with the same constraint, params, parent and transform are one
    /// group: NodeGrouper splits a group over several models when its LODs need more than one distance table.
    /// </summary>
    public static string GetOrAddMovingGroup(GbxFbxContext ctx, EntityRef entity, Matrix4x4 world)
    {
        var movement = entity.KinematicConstraint is { } constraint ? MovingGroupConfig.FromKinematicConstraint(constraint) : new KinematicMovement();
        var model = entity.DynaObjectModelParams is { } instanceParams ? MovingGroupConfig.FromInstanceParams(instanceParams) : new KinematicModelConfig();
        if (entity.KinematicConstraint is null)
            ctx.Warn("a moving part has no kinematic constraint, written with a default movement");

        string signature = JsonSerializer.Serialize(new { movement, model, entity.RelativeMovingParentKey, world = world.ToString() });
        if (ctx.MovingGroupIdBySignature.TryGetValue(signature, out var existingId))
        {
            ctx.MovingGroupIdByModelKey.TryAdd(entity.ModelKey, existingId);
            return existingId;
        }

        var group = new MovingGroupConfig
        {
            MovingGroupId = ctx.UniqueName("MovingGroup"),
            KinematicMovement = movement,
            KinematicModel = model,
        };
        if (!IsUnrotated(world))
            group.RotationAnchorNode = AddAnchorNode(ctx, group.MovingGroupId, world);
        if (entity.RelativeMovingParentKey is { } parentKey)
            ctx.PendingMovingParents.Add((group, parentKey));

        ctx.Config.MovingGroups.Add(group);
        ctx.MovingGroupIdByModelKey.TryAdd(entity.ModelKey, group.MovingGroupId);
        ctx.MovingGroupIdBySignature[signature] = group.MovingGroupId;
        return group.MovingGroupId;
    }

    /// <summary>RelativeMovingParentKey is a model key; known only after all models are walked.</summary>
    public static void ResolveParents(GbxFbxContext ctx)
    {
        foreach (var (group, parentKey) in ctx.PendingMovingParents)
        {
            if (ctx.MovingGroupIdByModelKey.TryGetValue(parentKey, out var parentId))
                group.ParentMovingGroupId = parentId;
            else
                ctx.Warn($"moving group '{group.MovingGroupId}': its parent moving part was not converted, written without parent");
        }
    }

    /// <summary>An empty node at the entity transform: the forward converter takes the group anchor from it.</summary>
    static string AddAnchorNode(GbxFbxContext ctx, string groupId, Matrix4x4 world)
    {
        string name = ctx.UniqueName($"{groupId}_Anchor");
        ctx.Scene.RootNode.Children.Add(new ImportedNode
        {
            Name = name,
            LocalTransform = world,
            GlobalTransform = world,
            Parent = ctx.Scene.RootNode,
        });
        return name;
    }

    static bool IsUnrotated(Matrix4x4 world)
        => Vector3.Distance(Vector3.TransformNormal(Vector3.UnitX, world), Vector3.UnitX) < 1e-4f
        && Vector3.Distance(Vector3.TransformNormal(Vector3.UnitY, world), Vector3.UnitY) < 1e-4f;
}
