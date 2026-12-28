using GBX.NET;
using GBX.NET.Engines.Meta;
using System.Numerics;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;

namespace TM_GenericMapping.Items.FbxGbxConversion.Importing;

/// <summary>
/// ItemConfig positions, rotations and axes are written in Blender space (Z up, the space Blendermania exports). The
/// converter works in target space (TM editor, Y up). <see cref="ToTarget"/> is what the forward converter applies after
/// loading a config, <see cref="ToBlender"/> its exact inverse for configs created from a Gbx. Every field is converted
/// by one helper that does both directions, so a new field only has to be added once.
/// Mesh geometry is not touched here: the scene importer converts it (glTF space already is target space).
/// </summary>
public static class ConfigAxes
{
    public static void ToTarget(ItemConfig config) => Convert(config, toTarget: true);
    public static void ToBlender(ItemConfig config) => Convert(config, toTarget: false);

    static void Convert(ItemConfig config, bool toTarget)
    {
        if (config.Waypoint?.DefaultGravitySpawn is { } gravity)
            config.Waypoint.DefaultGravitySpawn = Position(gravity, toTarget);

        if (config.Placement is { } placement)
        {
            if (placement.CubeCenter is { } cubeCenter)
                placement.CubeCenter = Position(cubeCenter, toTarget);
            if (placement.PivotPositions is not null)
                for (int i = 0; i < placement.PivotPositions.Count; i++)
                    placement.PivotPositions[i] = Position(placement.PivotPositions[i], toTarget);
            if (placement.PivotRotations is not null)
                for (int i = 0; i < placement.PivotRotations.Count; i++)
                    placement.PivotRotations[i] = Rotation(placement.PivotRotations[i], toTarget);
            for (int i = 0; i < placement.MagnetPositions.Count; i++)
                placement.MagnetPositions[i] = Position(placement.MagnetPositions[i], toTarget);
            for (int i = 0; i < placement.MagnetRotations.Count; i++)
                placement.MagnetRotations[i] = MagnetEuler(placement.MagnetRotations[i], toTarget);
            if (placement.PlacementClass?.WorldDir is { } worldDir)
                placement.PlacementClass.WorldDir = Position(worldDir, toTarget);
        }

        foreach (var meshConfig in config.Meshes)
            if (meshConfig.GameplayMainDir is { } mainDir)
                meshConfig.GameplayMainDir = Position(mainDir, toTarget);

        foreach (var movingGroup in config.MovingGroups)
        {
            var km = movingGroup.KinematicMovement;
            var (transAxis, transSign) = Axis(km.TransAxis, toTarget);
            km.TransAxis = transAxis;
            if (transSign < 0f)
            {
                // the forward direction negates without swapping min/max; negating again is its inverse
                km.TransMin = -km.TransMin;
                km.TransMax = -km.TransMax;
            }
            // only the axis is remapped (as the forward converter always did), angles keep their sign
            km.RotAxis = Axis(km.RotAxis, toTarget).Axis;
        }

        foreach (var patch in config.PatchAttachments)
        {
            patch.EdgeA = patch.EdgeA.Select(v => (Vec3)Position(v, toTarget)).ToArray();
            patch.EdgeB = patch.EdgeB.Select(v => (Vec3)Position(v, toTarget)).ToArray();
            patch.ProfileCurves = patch.ProfileCurves.Select(c => c.Select(v => (Vec3)Position(v, toTarget)).ToArray()).ToArray();
        }

        foreach (var attachment in config.VariantAttachments)
        {
            for (int i = 0; i < attachment.Positions.Length; i++)
                attachment.Positions[i] = Position(attachment.Positions[i], toTarget);
            for (int i = 0; i < attachment.Rotations.Length; i++)
                attachment.Rotations[i] = AttachmentEuler(attachment.Rotations[i], toTarget);
        }
    }

    static Vector3 Position(Vector3 v, bool toTarget)
        => Vector3.Transform(v, toTarget ? SilkAssimpSceneImporter.BlenderToTarget : SilkAssimpSceneImporter.TargetToBlender);

    /// <summary>Change of basis q' = C^-1 * q * C (C = BlenderToTarget as quaternion); inverse q = C * q' * C^-1.</summary>
    static Quaternion Rotation(Quaternion q, bool toTarget)
    {
        var c = Quaternion.CreateFromRotationMatrix(SilkAssimpSceneImporter.BlenderToTarget);
        var cInv = Quaternion.Conjugate(c);
        return Quaternion.Normalize(toTarget ? cInv * q * c : c * q * cInv);
    }

    /// <summary>
    /// Magnet yaw/pitch/roll in degrees. Hardcoded for the current Y->-Z / Z->Y mapping, it does NOT follow
    /// BlenderToTarget: forward (x, y, z) -> (x - 90, z, -y).
    /// </summary>
    static Vec3 MagnetEuler(Vec3 e, bool toTarget)
        => toTarget ? new Vec3(e.X - 90, e.Z, -e.Y) : new Vec3(e.X + 90, -e.Z, e.Y);

    /// <summary>Attachment Euler angles, also hardcoded: forward (x, y, z) -> (z, x, -y).</summary>
    static Vec3 AttachmentEuler(Vec3 e, bool toTarget)
        => toTarget ? new Vec3(e.Z, e.X, -e.Y) : new Vec3(e.Y, -e.Z, e.X);

    /// <summary>The axis a source axis lands on, plus the sign. Backwards: the Blender axis that lands on it.</summary>
    static (NPlugDyna_SKinematicConstraint.EAxis Axis, float Sign) Axis(NPlugDyna_SKinematicConstraint.EAxis source, bool toTarget)
    {
        if (toTarget)
            return MapBlenderAxis(source);
        foreach (var blenderAxis in new[] { NPlugDyna_SKinematicConstraint.EAxis.X, NPlugDyna_SKinematicConstraint.EAxis.Y, NPlugDyna_SKinematicConstraint.EAxis.Z })
        {
            var (target, sign) = MapBlenderAxis(blenderAxis);
            if (target == source)
                return (blenderAxis, sign);
        }
        throw new NotSupportedException($"Unsupported axis: {source}");
    }

    static (NPlugDyna_SKinematicConstraint.EAxis Axis, float Sign) MapBlenderAxis(NPlugDyna_SKinematicConstraint.EAxis source)
    {
        Vector3 image = source switch
        {
            NPlugDyna_SKinematicConstraint.EAxis.X => SilkAssimpSceneImporter.BlenderXInTarget,
            NPlugDyna_SKinematicConstraint.EAxis.Y => SilkAssimpSceneImporter.BlenderYInTarget,
            NPlugDyna_SKinematicConstraint.EAxis.Z => SilkAssimpSceneImporter.BlenderZInTarget,
            _ => throw new NotSupportedException($"Unsupported axis: {source}")
        };

        if (MathF.Abs(image.X) > 0.5f) return (NPlugDyna_SKinematicConstraint.EAxis.X, MathF.Sign(image.X));
        if (MathF.Abs(image.Y) > 0.5f) return (NPlugDyna_SKinematicConstraint.EAxis.Y, MathF.Sign(image.Y));
        return (NPlugDyna_SKinematicConstraint.EAxis.Z, MathF.Sign(image.Z));
    }
}
