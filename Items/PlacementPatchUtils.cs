using GBX.NET;
using GBX.NET.Engines.Plug;
using System.Numerics;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;

namespace TM_GenericMapping.Items;

/// <summary>
/// PatchAttachmentConfig &lt;-&gt; CPlugPlacementPatch (chunk 09128000 v12). Constants as in every vanilla patch
/// (RoadTech blocks, SpecialStraight): U01/U02 0 (SpecialStraight 1, tested irrelevant), U08 65280, U10 255, U16 2,
/// the rest empty. U14 = group, U04/U05 = edge A/B (equal point counts), U19 = rotation around up (Yaw).
/// U15 = profile curves on the surface between the edges (bump 10, dirt 15, ice 14-16; flat patches none), same point
/// count as the edges. Tested in game (Items/Claude/PatchCurves1): used on item patches too, stored order irrelevant.
/// Tested in game (Items/Claude/PlacementStrip*): strips inside items take PlacementClass items.
/// </summary>
public static class PlacementPatchUtils
{
    public static CPlugPlacementPatch CreatePlacementPatch(PatchAttachmentConfig config)
    {
        var (a, b) = EqualCounts(config.EdgeA, config.EdgeB);
        var patch = new CPlugPlacementPatch();
        var c = patch.CreateChunk<CPlugRoadChunk.Chunk09128000>();
        c.Version = 12;
        c.U01 = 0;
        c.U02 = 0;
        c.U03 = [];
        c.U04 = a;
        c.U05 = b;
        c.U06 = 0;
        c.U07 = [];
        c.U08 = 65280;
        c.U09 = 0;
        c.U10 = 255;
        c.U11 = 0;
        c.U12 = 0;
        c.U13 = 0;
        c.U14 = string.IsNullOrWhiteSpace(config.Group) ? "Border" : config.Group.Trim();
        c.U15 = config.ProfileCurves.Where(p => p.Length >= 2).Select(p => Resample(p, a.Length)).ToArray();
        c.U16 = 2;
        c.U17 = "";
        c.U18 = default;
        float half = config.Yaw * MathF.PI / 360f;
        c.U19 = new Quat(0, MathF.Sin(half), 0, MathF.Cos(half));
        return patch;
    }

    /// <summary>The config of a patch entity; world = the entity's transform in the item (game space).</summary>
    public static PatchAttachmentConfig ReadPlacementPatch(CPlugPlacementPatch patch, Matrix4x4 world)
    {
        var c = patch.Chunks.OfType<CPlugRoadChunk.Chunk09128000>().FirstOrDefault();
        if (c is null)
            return new PatchAttachmentConfig();
        Vec3 Tf(Vec3 v) => (Vec3)Vector3.Transform((Vector3)v, world);
        var q = c.U19;
        return new PatchAttachmentConfig
        {
            Group = c.U14 ?? "",
            EdgeA = (c.U04 ?? []).Select(Tf).ToArray(),
            EdgeB = (c.U05 ?? []).Select(Tf).ToArray(),
            ProfileCurves = (c.U15 ?? []).Where(p => p.Length >= 2).Select(p => p.Select(Tf).ToArray()).ToArray(),
            Yaw = MathF.Round(2f * MathF.Atan2(q.Y, q.W) * 180f / MathF.PI, 3),
        };
    }

    /// <summary>Both edges with the same point count: the shorter list is resampled by arc length fraction.</summary>
    static (Vec3[] A, Vec3[] B) EqualCounts(Vec3[] a, Vec3[] b)
    {
        if (a.Length == b.Length || a.Length < 2 || b.Length < 2)
            return (a, b);
        int n = Math.Max(a.Length, b.Length);
        return (Resample(a, n), Resample(b, n));
    }

    static Vec3[] Resample(Vec3[] pts, int n)
    {
        if (pts.Length == n)
            return pts;
        var cum = new float[pts.Length];
        for (int i = 1; i < pts.Length; i++)
            cum[i] = cum[i - 1] + Vector3.Distance((Vector3)pts[i - 1], (Vector3)pts[i]);
        float total = cum[^1];
        var result = new Vec3[n];
        int seg = 0;
        for (int k = 0; k < n; k++)
        {
            float s = total * k / (n - 1);
            while (seg < pts.Length - 2 && cum[seg + 1] < s)
                seg++;
            float len = cum[seg + 1] - cum[seg];
            float f = len > 0 ? (s - cum[seg]) / len : 0f;
            result[k] = (Vec3)Vector3.Lerp((Vector3)pts[seg], (Vector3)pts[seg + 1], f);
        }
        return result;
    }
}
