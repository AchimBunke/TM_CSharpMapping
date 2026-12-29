using System.Numerics;
using GBX.NET.Engines.Meta;
using TM_GenericMapping.Common;
using TM_GenericMapping.Items.FbxGbxConversion.Importing;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;
using static GBX.NET.Engines.Meta.NPlugDyna_SKinematicConstraint;

namespace TM_GenericMapping.Items.FbxGbxConversion;

/// <summary>
/// Lets moving groups share their mesh although their anchors lie differently to it.
/// A moving object turns around its own origin (the game ignores the constraint's Pos1/Pos2), so meshes are baked
/// relative to the anchor: the same wagon with 600 different anchors is stored 600 times. Two ways out:
/// - <b>Move the anchor</b> (always): a group that doesn't turn looks the same with any anchor, so it takes the one
///   that gives it the mesh of another group. Costs nothing.
/// - <b>Attach the mesh</b> (<see cref="MovingMeshSharingMode"/> of the item): the group becomes two moving objects, a
///   carrier at the anchor with the movement, and the mesh attached to it without a movement of its own, placed so that
///   it is the mesh of another group. An attached object has no collision in the game, so the collision stays on the
///   carrier (KeepCollision, one shape per anchor) or is given up (NoCollision). Game-tested by hand-built items
///   (Items/Claude/CarrierTest).
/// </summary>
internal static class MovingMeshSharing
{
    /// <summary>
    /// Bytes a group has to save to get one more moving object. The object itself needs about 60 in the file, the rest is
    /// the price for the game having to move twice as many: a few triangles are not worth it.
    /// </summary>
    const int AttachedObjectBytes = 300;

    class Candidate
    {
        public required NodeDefGroup Group { get; init; }
        /// <summary>visible nodes (all nodes if none is visible), in the same order for every group with these meshes</summary>
        public required List<NodeLodAssignment> Nodes { get; init; }
        public required bool Visible { get; init; }
        public required Vector3 AnchorPosition { get; set; }
        public required Quaternion AnchorRotation { get; set; }
        /// <summary>node transforms relative to the anchor: the same = the groups share their mesh</summary>
        public required List<Matrix4x4> Baked { get; set; }
        public required float Tolerance { get; init; }
    }

    enum AnchorFreedom { None, Position, Any }

    public static List<NodeDefGroup> Apply(List<NodeDefGroup> groups, MovingMeshSharingMode mode, ImportedScene scene)
    {
        var attachments = new Dictionary<NodeDefGroup, NodeDefGroup>(ReferenceEqualityComparer.Instance);
        var constraints = new Dictionary<NPlugDyna_SKinematicConstraint, NPlugDyna_SKinematicConstraint>(ReferenceEqualityComparer.Instance);
        NPlugDyna_SKinematicConstraint? still = null;

        foreach (var sameMeshes in groups.Select(CreateCandidate).OfType<Candidate>().GroupBy(MeshSignature))
        {
            var candidates = sameMeshes.ToList();
            MoveAnchors(ClusterByMesh(candidates));
            if (mode == MovingMeshSharingMode.Auto || !candidates[0].Visible)
                continue;
            foreach (var (candidate, position, rotation) in SelectAttached(ClusterByMesh(candidates), mode, scene))
                attachments[candidate.Group] = CreateAttached(candidate, position, rotation, mode, StillConstraint(candidate.Group.KinematicConstraint!));
        }
        if (attachments.Count == 0)
            return groups;

        var result = new List<NodeDefGroup>(groups.Count + attachments.Count);
        foreach (var group in groups)
        {
            result.Add(group);
            // behind its carrier: a moving group id resolves to the first group that has it
            if (attachments.TryGetValue(group, out var attached))
            {
                group.SkipVisible = true;
                group.SkipCollision = !attached.SkipCollision;
                result.Add(attached);
            }
        }
        for (int i = 0; i < result.Count; i++)
            foreach (var assignment in result[i].Nodes)
                assignment.GroupIndexOverride = i;
        Logger.Info($"Share Moving Meshes: {attachments.Count} moving groups got their mesh as an attached moving object" +
            (mode == MovingMeshSharingMode.NoCollision ? " and have no collision" : "") +
            $" ({string.Join(", ", attachments.Keys.Select(g => g.OriginalGroupId).Distinct().Take(10))}{(attachments.Count > 10 ? ", ..." : "")})");
        return result;

        NPlugDyna_SKinematicConstraint StillConstraint(NPlugDyna_SKinematicConstraint source)
        {
            if (source.ShaderTcType == EShaderTcType.None)
                return still ??= CreateStill(null);
            if (!constraints.TryGetValue(source, out var constraint))
                constraints[source] = constraint = CreateStill(MovingGroupConfig.FromKinematicConstraint(source).MovingTexture);
            return constraint;
        }
    }

    static Candidate? CreateCandidate(NodeDefGroup group)
    {
        if (group.Type != ModelType.Dynamic || group.KinematicConstraint is null || string.IsNullOrEmpty(group.OriginalGroupId))
            return null;
        var meshNodes = group.Nodes.Where(n => n.NodeDef.Node.MeshIndices.Count > 0).ToList();
        var visible = meshNodes.Where(n => !n.NodeDef.NodeConfig.MeshFlags.HasFlag(MeshFlags.Invisible)).ToList();
        var nodes = (visible.Count > 0 ? visible : meshNodes)
            .OrderBy(NodeSignature, StringComparer.Ordinal).ThenBy(n => n.NodeDef.Node.Name, StringComparer.Ordinal)
            .ToList();
        if (nodes.Count == 0)
            return null;

        var (position, rotation) = FbxMeshConverter.ComputeGroupAnchor(group);
        return new Candidate
        {
            Group = group,
            Nodes = nodes,
            Visible = visible.Count > 0,
            AnchorPosition = position,
            AnchorRotation = rotation,
            Baked = Bake(nodes, position, rotation),
            Tolerance = nodes.Max(n => MeshReuseCache.TranslationTolerance(n.NodeDef.GlobalTransform.Translation.Length())),
        };
    }

    static List<Matrix4x4> Bake(List<NodeLodAssignment> nodes, Vector3 position, Quaternion rotation) =>
        nodes.Select(n => FbxMeshConverter.ToAnchorSpace(n.NodeDef.GlobalTransform, position, rotation)).ToList();

    static string NodeSignature(NodeLodAssignment node) =>
        $"{string.Join(",", node.NodeDef.Node.MeshIndices)}:{node.LODMask}:{node.NodeDef.NodeConfig.LightmapSize}";

    static string MeshSignature(Candidate candidate) =>
        $"{candidate.Visible}|{string.Join(",", candidate.Group.LodDistances)}|{string.Join("|", candidate.Nodes.Select(NodeSignature))}";

    static bool SameMesh(Candidate a, List<Matrix4x4> baked, float tolerance) =>
        a.Baked.Zip(baked).All(p => MeshReuseCache.IsSameTransform(p.First, p.Second, MathF.Max(a.Tolerance, tolerance)));

    /// <summary>The groups by the mesh they need, most used first.</summary>
    static List<List<Candidate>> ClusterByMesh(List<Candidate> candidates)
    {
        var clusters = new List<List<Candidate>>();
        foreach (var candidate in candidates)
        {
            var cluster = clusters.FirstOrDefault(c => SameMesh(c[0], candidate.Baked, candidate.Tolerance));
            if (cluster is null)
                clusters.Add(cluster = []);
            cluster.Add(candidate);
        }
        return clusters.OrderByDescending(c => c.Count).ToList();
    }

    /// <summary>The anchor <paramref name="candidate"/> needs to have the same mesh as <paramref name="target"/>, null if its nodes lie differently.</summary>
    static (Vector3 Position, Quaternion Rotation)? AnchorForMeshOf(Candidate candidate, Candidate target)
    {
        // node = baked * anchor  ->  anchor = baked^-1 * node (a scale is in both and cancels out)
        if (!Matrix4x4.Invert(target.Baked[0], out var inverse)
            || !Matrix4x4.Decompose(inverse * candidate.Nodes[0].NodeDef.GlobalTransform, out _, out var rotation, out var position))
            return null;
        rotation = Quaternion.Normalize(rotation);
        return SameMesh(target, Bake(candidate.Nodes, position, rotation), candidate.Tolerance) ? (position, rotation) : null;
    }

    /// <summary>Which anchors give the same movement: turning needs the exact one, sliding only its axes, no movement none.</summary>
    static AnchorFreedom Freedom(NPlugDyna_SKinematicConstraint movement) =>
        movement.AngleMinDeg != 0 || movement.AngleMaxDeg != 0 ? AnchorFreedom.None
        : movement.TransMin != 0 || movement.TransMax != 0 ? AnchorFreedom.Position
        : AnchorFreedom.Any;

    static void MoveAnchors(List<List<Candidate>> clusters)
    {
        var targets = new HashSet<List<Candidate>>(ReferenceEqualityComparer.Instance);
        // the least used meshes go first, each to the most used one it can take. Only whole clusters: a mesh is saved
        // when nobody needs it any more
        for (int i = clusters.Count - 1; i > 0; i--)
        {
            var cluster = clusters[i];
            if (targets.Contains(cluster) || cluster.Any(c => Freedom(c.Group.KinematicConstraint!) == AnchorFreedom.None))
                continue;
            for (int t = 0; t < i; t++)
            {
                var anchors = cluster.Select(c => FreeAnchor(c, clusters[t][0])).ToList();
                if (anchors.Any(a => a is null))
                    continue;
                foreach (var (candidate, anchor) in cluster.Zip(anchors))
                {
                    (candidate.AnchorPosition, candidate.AnchorRotation) = anchor!.Value;
                    candidate.Baked = Bake(candidate.Nodes, candidate.AnchorPosition, candidate.AnchorRotation);
                    candidate.Group.AnchorPosition = candidate.AnchorPosition;
                    candidate.Group.AnchorRotation = candidate.AnchorRotation;
                }
                targets.Add(clusters[t]);
                break;
            }
        }
    }

    static (Vector3 Position, Quaternion Rotation)? FreeAnchor(Candidate candidate, Candidate target)
    {
        if (AnchorForMeshOf(candidate, target) is not { } anchor)
            return null;
        if (Freedom(candidate.Group.KinematicConstraint!) == AnchorFreedom.Any)
            return anchor;
        // the axes stay exactly as they are, only the position moves
        var kept = (anchor.Position, candidate.AnchorRotation);
        return SameMesh(target, Bake(candidate.Nodes, kept.Position, kept.AnchorRotation), candidate.Tolerance) ? kept : null;
    }

    /// <summary>
    /// The groups whose mesh gets attached, with the place of the attached object. The most used mesh stays with its
    /// groups, the others take it if that saves more than their additional objects need.
    /// </summary>
    static IEnumerable<(Candidate Candidate, Vector3 Position, Quaternion Rotation)> SelectAttached(
        List<List<Candidate>> clusters, MovingMeshSharingMode mode, ImportedScene scene)
    {
        var done = new HashSet<List<Candidate>>(ReferenceEqualityComparer.Instance);
        for (int t = 0; t < clusters.Count; t++)
        {
            if (!done.Add(clusters[t]))
                continue;
            for (int i = t + 1; i < clusters.Count; i++)
            {
                var cluster = clusters[i];
                if (done.Contains(cluster) || cluster.Count * AttachedObjectBytes >= MeshBytes(cluster[0], mode, scene))
                    continue;
                var anchors = cluster.Select(c => AnchorForMeshOf(c, clusters[t][0])).ToList();
                if (anchors.Any(a => a is null))
                    continue;
                done.Add(cluster);
                foreach (var (candidate, anchor) in cluster.Zip(anchors))
                    yield return (candidate, anchor!.Value.Position, anchor.Value.Rotation);
            }
        }
    }

    /// <summary>Rough file size of a group's own mesh (compressed, measured: 13 bytes per visible, 5 per collision triangle).</summary>
    static int MeshBytes(Candidate candidate, MovingMeshSharingMode mode, ImportedScene scene)
    {
        int triangles = candidate.Nodes.SelectMany(n => n.NodeDef.Node.MeshIndices).Sum(m => scene.Meshes[m].Indices.Length / 3);
        return triangles * (mode == MovingMeshSharingMode.NoCollision ? 18 : 13);
    }

    static NodeDefGroup CreateAttached(Candidate candidate, Vector3 position, Quaternion rotation, MovingMeshSharingMode mode,
        NPlugDyna_SKinematicConstraint constraint)
    {
        var group = candidate.Group;
        // a group without collision of its own may get a collision-only shared part or a placeholder: those stay on the carrier
        bool withCollision = mode == MovingMeshSharingMode.NoCollision && FbxGbxConverter.HasOwnCollision(group);
        var attached = new NodeDefGroup
        {
            GroupKey = $"{group.GroupKey}_mesh",
            OriginalGroupId = group.OriginalGroupId,
            RelativeMovingParentGroup = group,
            Type = group.Type,
            SkipCollision = !withCollision,
            LodDistances = [.. group.LodDistances],
            KinematicConstraint = constraint,
            DynaObjectModelParams = group.DynaObjectModelParams,
            // no GameplayMainDir: it is stored in the shape relative to the group's rotation, so rotated copies couldn't
            // share theirs, and an attached object has no collision that could use it
            AnchorPosition = position,
            AnchorRotation = rotation,
        };
        // the shape is shared too: collision-only meshes come along
        var nodes = withCollision ? group.Nodes : candidate.Nodes;
        attached.Nodes.AddRange(nodes.Select(n => new NodeLodAssignment
        {
            NodeDef = n.NodeDef,
            LODMask = n.LODMask,
            LodIndices = [.. n.LodIndices],
        }));
        return attached;
    }

    /// <summary>
    /// No movement: both channels hold 0 with one constant segment, as in the game-tested items (a channel without
    /// segments made attached objects not animate). A flipbook animation stays with the visible mesh.
    /// </summary>
    static NPlugDyna_SKinematicConstraint CreateStill(MovingTextureConfig? movingTexture) =>
        MovingGroupConfig.ToKinematicConstraint(new KinematicMovement
        {
            TransAxis = EAxis.X,
            RotAxis = EAxis.Y,
            TranslationAnims = [new Serialization.SubAnimFunc { Ease = AnimEase.Constant, Duration = 4000 }],
            RotationAnims = [new Serialization.SubAnimFunc { Ease = AnimEase.Constant, Duration = 4000 }],
            MovingTexture = movingTexture,
        });
}
