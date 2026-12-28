using GBX.NET.Engines.Plug;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using System.Text.Json;
using TM_GenericMapping.Items.FbxGbxConversion.Serialization;
using TM_GenericMapping.Items.MeshCompilation;
using TM_GenericMapping.Templating;
using static GBX.NET.Engines.GameData.CGameItemModel;

namespace TM_GenericMapping.Items;

/// <summary>
/// Draws small badges onto the (64x64) item icon, telling what's inside the item:
/// <code>
/// [waypoint]        [..][..][..][..]   top row, 12px by default, right to left by priority, "+" when full
///
/// [physics]                            left edge: up to 4 physics badges, stacked from the bottom up
/// [physics/ghost] [ 50% ] [ effect ]   bottom: badge, scale text, 24px gameplay effect(s)
/// </code>
/// Up to <see cref="MaxEffects"/> different effects share the effect square as pie slices (halves, thirds, quarters).
/// Every badge is a PNG in Templates/IconBadges (effect sprites: Templates/icons-24.png) and can be
/// redrawn there, or replaced per conversion through <see cref="IconBadgeConfig.Directory"/>.
/// Images of another size are scaled (nearest neighbour) to the slot size.
/// </summary>
public static class IconBadgeRenderer
{
    /// <summary>Size the built-in badges are drawn for.</summary>
    public const int DefaultBadgeSize = 12;
    const int MinBadgeSize = 8;
    const int MaxBadgeSize = 24;
    const int BadgeGap = 1;
    const int EffectSize = 24;   // sprite size of icons-24.png, also used by ItemEffectVariantCreator
    const string EffectSheetFile = "icons-24.png";
    const int MaxEffects = 4;
    /// <summary>Physics badges stacked up the left edge, at most (4 end 1px below the waypoint badge).</summary>
    public const int MaxPhysicsBadges = 4;

    /// <summary>
    /// Physics badges by priority, highest first: an item showing several surfaces gets the badge of its most
    /// special one. Similar surfaces share a badge (file physics_&lt;Name&gt;.png).
    /// </summary>
    public static readonly IReadOnlyList<(string Name, CPlugSurface.MaterialId[] Surfaces)> PhysicsBadges =
    [
        ("TechSuperMagnetic", [CPlugSurface.MaterialId.TechSuperMagnetic]),
        ("TechMagnetic", [CPlugSurface.MaterialId.TechMagnetic, CPlugSurface.MaterialId.TechMagneticAccel]),
        ("Ice", [CPlugSurface.MaterialId.Ice, CPlugSurface.MaterialId.RoadIce]),
        ("Water", [CPlugSurface.MaterialId.Water]),
        ("Wood", [CPlugSurface.MaterialId.Wood, CPlugSurface.MaterialId.SlidingWood]),
        ("Dirt", [CPlugSurface.MaterialId.Dirt, CPlugSurface.MaterialId.DirtRoad, CPlugSurface.MaterialId.WetDirtRoad]),
        ("Grass", [CPlugSurface.MaterialId.Green]),                                            // drivable grass: PlatformGrass, CustomGrass
        ("Plastic", [CPlugSurface.MaterialId.Plastic]),
        ("Tarmac", [CPlugSurface.MaterialId.Tarmac]),                                          // id 79, Nadeo-internal "RoadVista" (2026-12 update)
        ("Asphalt", [CPlugSurface.MaterialId.Asphalt, CPlugSurface.MaterialId.WetAsphalt, CPlugSurface.MaterialId.RoadSynthetic]),
        ("Concrete", [CPlugSurface.MaterialId.Concrete, CPlugSurface.MaterialId.Pavement, CPlugSurface.MaterialId.WetPavement,
                      CPlugSurface.MaterialId.PavementStair, CPlugSurface.MaterialId.Rock, CPlugSurface.MaterialId.Stone]),
        ("Snow", [CPlugSurface.MaterialId.Snow]),
        ("Sand", [CPlugSurface.MaterialId.Sand]),
        ("GrassPenalty", [CPlugSurface.MaterialId.Grass, CPlugSurface.MaterialId.WetGrass]),   // slow grass: Penalty, deco hills
        
       
        
    ];

    /// <summary>
    /// Top row badges by priority, highest first (right edge, kept when the row is full): reorder the lines to
    /// change the priority. Each entry: its toggle, and the badge file when the item has what it stands for (else null).
    /// </summary>
    static readonly (Func<IconBadgeConfig, bool> Enabled, Func<ItemConfig, string?> File)[] TopBadges =
    [
        (o => o.Embedded,   c => c.Assets.Any(a => a.Type != AssetType.GameTexture) ? "embedded.png" : null),
        (o => o.Variant,    c => c.Variants.Count > 0 ? "variant.png" : null),
        (o => o.Moving,     c => c.MovingGroups.Count > 0 ? "moving.png" : null),
        (o => o.ParticleFx, c => GetFxBadge(c)),
        (o => o.VegetTree,  c => c.VegetTrees.Count > 0 || c.Meshes.Any(m => m.VegetTree is not null) ? "veget_tree.png" : null),
        (o => o.Lights,     c => c.Lights.Count == 0 ? null : c.Lights.All(l => l.NightOnly) ? "lights_night.png" : "lights.png"),
        (o => o.Lods,       c => c.Meshes.Any(m => m.Lods.Count > 0) ? "lods.png" : null),
        (o => o.Placement,  c => HasComplexPlacement(c) ? "placement.png" : null),
        (o => o.Podium,     c => HasAttachmentType(c, "Podium") ? "podium.png" : null),
        (o => o.Spectator,  c => HasAttachmentType(c, "Spectator") ? "spectator.png" : null),

    ];

    /// <param name="library">Material library, for the surface of library materials without a PhysicsId override.</param>
    public static void AddBadges(GBX.NET.Color[,] icon, ItemConfig config, DMaterialLibrary? library = null)
    {
        var options = config.IconBadges;
        if (options is null || !options.Enabled)
            return;
        var dir = options.Directory;
        int width = icon.GetLength(0);
        int height = icon.GetLength(1);
        int badgeSize = Math.Clamp(options.BadgeSize, MinBadgeSize, MaxBadgeSize);
        int step = badgeSize + BadgeGap;

        // top-left: waypoint
        var waypoint = config.Waypoint?.Type ?? EWaypointType.None;
        bool hasWaypointBadge = false;
        if (options.Waypoint && waypoint != EWaypointType.None)
            hasWaypointBadge = DrawBadge(icon, $"waypoint_{waypoint}.png", 0, 0, badgeSize, dir);

        // top row, ordered by priority
        var topBadges = TopBadges
            .Where(b => b.Enabled(options))
            .Select(b => b.File(config))
            .OfType<string>()
            .ToList();

        // slots from the right edge to the left, the waypoint keeps the first one
        List<int> slotsX = [];
        for (int x = width - badgeSize; x >= 0; x -= step)
            slotsX.Add(x);
        if (hasWaypointBadge)
            slotsX.RemoveAll(x => x < step);
        if (topBadges.Count > slotsX.Count && slotsX.Count > 0)
        {
            topBadges = topBadges.Take(Math.Max(slotsX.Count - 1, 1)).ToList();
            if (slotsX.Count > 1)   // a "+" alone would say nothing
                topBadges.Add("more.png");
        }
        for (int i = 0; i < topBadges.Count && i < slotsX.Count; i++)
            DrawBadge(icon, topBadges[i], slotsX[i], 0, badgeSize, dir);
        // the left edge ends below what's in the top-left corner
        bool cornerUsed = hasWaypointBadge || slotsX.Take(topBadges.Count).Any(x => x < badgeSize);
        int leftEdgeTop = cornerUsed ? step : 0;

        // bottom: the scale text goes into whatever space the two corners leave
        int freeLeft = 0;
        int freeRight = width;

        // left edge, from the bottom up: fixed physics badges, else ghost (nothing collides), else the item's most special surfaces
        List<string> leftBadges = [];
        if (options.PhysicsIcons is not null)
            leftBadges = options.PhysicsIcons.Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => $"physics_{n.Trim()}.png").ToList();
        else if (options.Ghost && IsGhost(config))
            leftBadges = ["ghost.png"];
        else if (options.Physics)
            leftBadges = GetPhysicsBadges(config, library).Take(Math.Clamp(options.MaxPhysics, 1, MaxPhysicsBadges)).Select(n => $"physics_{n}.png").ToList();
        int stackTop = height - badgeSize;
        foreach (var badge in leftBadges.Take(MaxPhysicsBadges))
        {
            if (stackTop < leftEdgeTop)
                break;
            if (!DrawBadge(icon, badge, 0, stackTop, badgeSize, dir))
                continue;
            if (stackTop == height - badgeSize)
                freeLeft = step;   // only the bottom badge shares the row with the scale text
            stackTop -= step;
        }

        // bottom-right: gameplay effects, triggers first, then surfaces
        if (options.Effect && DrawEffects(icon, GetEffects(config), dir))
            freeRight = width - EffectSize - BadgeGap;

        // ScaleOptions is set for every item of a scale export, so its 100% item gets a label too
        if (options.Scale && (config.ScaleOptions is not null || Math.Abs(config.Scale - 1f) > 0.0005f))
        {
            var percent = (int)Math.Round(config.Scale * 100, MidpointRounding.AwayFromZero);
            DrawText(icon, $"{percent}%", freeLeft, freeRight, dir);
        }
    }

    /// <summary>
    /// Copies the effect sprite into the bottom-right corner. Copied, not blended, so it replaces an
    /// effect that is already on the icon (ItemEffectVariantCreator stamps variants of a stamped item).
    /// </summary>
    public static bool DrawEffect(GBX.NET.Color[,] icon, LegacyGameplayId effect, string? directory = null)
        => DrawEffects(icon, [(effect, false)], directory);

    /// <summary>
    /// Draws up to <see cref="MaxEffects"/> effects into the bottom-right square as pie slices around its
    /// centre, starting at 12 o'clock, clockwise, with a dark line between slices. Each slice shows its part
    /// of the full sprite. Surface effects get the effect_surface.png overlay on their slice.
    /// </summary>
    static bool DrawEffects(GBX.NET.Color[,] icon, IReadOnlyList<(LegacyGameplayId Effect, bool IsSurface)> effects, string? directory)
    {
        using var sheet = LoadImage(EffectSheetFile, directory, resourceFolder: "");
        if (sheet is null)
            return false;
        // sprites side by side, in LegacyGameplayId order; effects without a sprite are left out
        var drawn = effects.Where(e => ((int)e.Effect + 1) * EffectSize <= sheet.Width).Take(MaxEffects).ToList();
        if (drawn.Count == 0)
            return false;
        using var surfaceOverlay = drawn.Any(e => e.IsSurface) ? LoadImage("effect_surface.png", directory) : null;
        if (surfaceOverlay is not null && (surfaceOverlay.Width != EffectSize || surfaceOverlay.Height != EffectSize))
            surfaceOverlay.Mutate(m => m.Resize(EffectSize, EffectSize, KnownResamplers.NearestNeighbor));

        int left = icon.GetLength(0) - EffectSize;
        int top = icon.GetLength(1) - EffectSize;
        var divider = new Rgba32(20, 20, 20, 230);
        int count = drawn.Count;
        double sliceAngle = 2 * Math.PI / count;
        const double center = EffectSize / 2.0;
        for (int y = 0; y < EffectSize; y++)
            for (int x = 0; x < EffectSize; x++)
            {
                // angle of the pixel centre, 0 = up, growing clockwise (y points down)
                double dx = x + 0.5 - center, dy = y + 0.5 - center;
                double angle = Math.Atan2(dx, -dy);
                if (angle < 0)
                    angle += 2 * Math.PI;
                int slice = Math.Min((int)(angle / sliceAngle), count - 1);
                var (effect, isSurface) = drawn[slice];

                var p = sheet[(int)effect * EffectSize + x, y];
                icon[left + x, top + y] = new GBX.NET.Color(p.R, p.G, p.B, p.A);
                if (isSurface && surfaceOverlay is not null)
                    Blend(icon, left + x, top + y, surfaceOverlay[x, y]);
                if (count > 1 && p.A > 0 && IsNearSliceEdge(dx, dy, angle, sliceAngle))
                    Blend(icon, left + x, top + y, divider);
            }
        return true;
    }

    // within half a pixel of one of the rays that separate the slices
    static bool IsNearSliceEdge(double dx, double dy, double angle, double sliceAngle)
    {
        double toEdge = angle % sliceAngle;
        toEdge = Math.Min(toEdge, sliceAngle - toEdge);
        return toEdge < Math.PI / 2 && Math.Sqrt(dx * dx + dy * dy) * Math.Sin(toEdge) < 0.5;
    }

    /// <summary>
    /// One badge for all fx of the item: particles, sound, or both. Fx without a recognized emitter
    /// (e.g. a sub fx system referenced as .Gbx path) count as particles.
    /// </summary>
    static string? GetFxBadge(ItemConfig config)
    {
        if (config.ParticleFx.Count == 0)
            return null;
        bool particles = false, sound = false;
        foreach (var fx in config.ParticleFx)
            if (fx.Fx is { } document)
                FindFxEmitters(document.ValueKind == JsonValueKind.Object && document.TryGetProperty("vfx", out var vfx) ? vfx : document, ref particles, ref sound);
        return (particles, sound) switch
        {
            (true, true) => "fx_particles_sound.png",
            (false, true) => "fx_sound.png",
            _ => "particle_fx.png",
        };
    }

    // walks the effect nodes of a tm-fx json system ({"props": {"Root": node}}) or node ({"props": {"Type", ...}})
    static void FindFxEmitters(JsonElement node, ref bool particles, ref bool sound)
    {
        if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty("props", out var props) || props.ValueKind != JsonValueKind.Object)
            return;
        if (props.TryGetProperty("Type", out var type) && type.ValueKind == JsonValueKind.Number)
        {
            // CPlugFxSystem.EffectNode types
            const int subFxSystem = 2, particleEmitter = 4, soundEmitter = 5;
            switch (type.GetInt32())
            {
                case particleEmitter:
                    particles = true;
                    break;
                case soundEmitter:
                    sound = true;
                    break;
                case subFxSystem when props.TryGetProperty("SubSystem", out var path) && path.ValueKind == JsonValueKind.String:
                    particles = true;   // .Gbx path, content unknown here
                    break;
            }
        }
        foreach (var key in (string[])["Root", "Child", "SubSystem"])
            if (props.TryGetProperty(key, out var child))
                FindFxEmitters(child, ref particles, ref sound);
        if (props.TryGetProperty("Children", out var children) && children.ValueKind == JsonValueKind.Array)
            foreach (var child in children.EnumerateArray())
                FindFxEmitters(child, ref particles, ref sound);
    }

    // attachments carry their kind in the "Type" option (podium slots, spectator spawns)
    static bool HasAttachmentType(ItemConfig config, string type)
        => config.VariantAttachments.Any(a => a.Options.Any(o => o.TryGetValue("Type", out var value) && string.Equals(value?.Trim(), type, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// The item's <see cref="PhysicsBadges"/> entries by priority, highest first. A surface counts when the material
    /// overrides it (PhysicsId: physics picked for a linked material, custom materials, texture sets) or, without an
    /// override, when it's a library material matching
    /// <see cref="IconBadgeConfig.PhysicsMaterials"/> (its surface then comes from the library).
    /// </summary>
    public static List<string> GetPhysicsBadges(ItemConfig config, DMaterialLibrary? library)
    {
        var patterns = config.IconBadges?.PhysicsMaterials ?? [];
        var surfaces = new HashSet<CPlugSurface.MaterialId>();
        foreach (var material in config.Materials)
        {
            if (material.PhysicsId is { } overridden)
                surfaces.Add(overridden);
            else if (material.Type == MaterialConfigType.Link
                     && patterns.Any(p => MatchesPattern(material.Link, p) || MatchesPattern(WithoutStadiumPrefix(material.Link), p))
                     && library is not null && library.Materials.TryGetValue(material.Link, out var libraryMaterial)
                     && Enum.TryParse<CPlugSurface.MaterialId>(libraryMaterial.SurfaceIdValue, out var surface))
                surfaces.Add(surface);
        }
        return PhysicsBadges.Where(b => b.Surfaces.Any(surfaces.Contains)).Select(b => b.Name).ToList();
    }

    // library aliases: Stadium_RoadTech = RoadTech
    static string? WithoutStadiumPrefix(string? link)
        => link?.StartsWith("Stadium_", StringComparison.OrdinalIgnoreCase) == true ? link["Stadium_".Length..] : link;

    // case-insensitive, '*' = any text
    static bool MatchesPattern(string? name, string pattern)
        => !string.IsNullOrEmpty(name) && !string.IsNullOrWhiteSpace(pattern)
           && System.Text.RegularExpressions.Regex.IsMatch(name,
               "^" + System.Text.RegularExpressions.Regex.Escape(pattern.Trim()).Replace(@"\*", ".*") + "$",
               System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    // a placement class that attaches to other items (size group / compatible groups) or places along patches
    static bool HasComplexPlacement(ItemConfig config)
        => config.Placement?.PlacementClass is { } placementClass
           && (placementClass.PatchLayouts?.Count > 0
               || !string.IsNullOrWhiteSpace(placementClass.SizeGroup)
               || placementClass.CompatibleGroupsIds?.Any(id => !string.IsNullOrWhiteSpace(id)) == true);

    static bool IsGhost(ItemConfig config)
    {
        const MeshFlags notSolid = MeshFlags.NonCollidable | MeshFlags.TriggerEffect | MeshFlags.TriggerWaypoint | MeshFlags.Socket | MeshFlags.Skip;
        return config.Meshes.Count > 0 && config.Meshes.All(m => (m.MeshFlags & notSolid) != 0);
    }

    /// <summary>Every different effect of the item: trigger effects first, then surface effects. An effect used by both shows once, as trigger.</summary>
    static List<(LegacyGameplayId Effect, bool IsSurface)> GetEffects(ItemConfig config)
    {
        var triggers = config.Meshes
            .Where(m => m.MeshFlags.HasFlag(MeshFlags.TriggerEffect) && m.TriggerEffect is not null and not LegacyGameplayId.None)
            .Select(m => (Effect: m.TriggerEffect!.Value, IsSurface: false));
        var surfaces = config.Materials
            .Select(m => m.GameplayId is { } id && TryToLegacyGameplayId(id, out var legacy) ? legacy : LegacyGameplayId.None)
            .Where(e => e != LegacyGameplayId.None)
            .Select(e => (Effect: e, IsSurface: true));
        return triggers.Concat(surfaces).DistinctBy(e => e.Effect).ToList();
    }

    // Same names in both enums except the legacy boosts. Bouncy has no legacy id (and no sprite).
    static bool TryToLegacyGameplayId(CPlugSurface.GameplayId id, out LegacyGameplayId legacy)
    {
        legacy = id switch
        {
            CPlugSurface.GameplayId.ReactorBoost_Legacy => LegacyGameplayId.Boost1LegacyUp,
            CPlugSurface.GameplayId.ReactorBoost2_Legacy => LegacyGameplayId.Boost2LegacyUp,
            _ => Enum.TryParse<LegacyGameplayId>(id.ToString(), out var parsed) ? parsed : LegacyGameplayId.None,
        };
        return legacy != LegacyGameplayId.None;
    }

    /// <summary>Text from font_*.png glyphs on a dark pill, centred between freeLeft and freeRight, on the bottom edge.</summary>
    static void DrawText(GBX.NET.Color[,] icon, string text, int freeLeft, int freeRight, string? directory)
    {
        var glyphs = new List<Image<Rgba32>>();
        try
        {
            foreach (var c in text)
            {
                var glyph = LoadImage(c == '%' ? "font_percent.png" : $"font_{c}.png", directory);
                if (glyph is null)
                    return;
                glyphs.Add(glyph);
            }
            const int padding = 2;
            int textWidth = glyphs.Sum(g => g.Width) + glyphs.Count - 1;
            int textHeight = glyphs.Max(g => g.Height);
            int pillWidth = textWidth + 2 * padding;
            int pillHeight = textHeight + 2;
            int height = icon.GetLength(1);
            int pillLeft = Math.Max(0, freeLeft + (freeRight - freeLeft - pillWidth) / 2);
            int pillTop = height - pillHeight;

            var pill = new Rgba32(0, 0, 0, 190);
            for (int y = 0; y < pillHeight; y++)
                for (int x = 0; x < pillWidth; x++)
                    Blend(icon, pillLeft + x, pillTop + y, pill);

            int penX = pillLeft + padding;
            foreach (var glyph in glyphs)
            {
                DrawImage(icon, glyph, penX, pillTop + 1);
                penX += glyph.Width + 1;
            }
        }
        finally
        {
            foreach (var glyph in glyphs)
                glyph.Dispose();
        }
    }

    static bool DrawBadge(GBX.NET.Color[,] icon, string fileName, int left, int top, int size, string? directory)
    {
        using var image = LoadImage(fileName, directory);
        if (image is null)
            return false;
        if (image.Width != size || image.Height != size)
            image.Mutate(m => m.Resize(size, size, KnownResamplers.NearestNeighbor));
        DrawImage(icon, image, left, top);
        return true;
    }

    static void DrawImage(GBX.NET.Color[,] icon, Image<Rgba32> image, int left, int top)
    {
        for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
                Blend(icon, left + x, top + y, image[x, y]);
    }

    // Alpha "over" blend. GBX.NET.Color holds 0-255 values as floats.
    static void Blend(GBX.NET.Color[,] icon, int x, int y, Rgba32 src)
    {
        if (src.A == 0 || x < 0 || y < 0 || x >= icon.GetLength(0) || y >= icon.GetLength(1))
            return;
        var dst = icon[x, y];
        float srcA = src.A / 255f;
        float dstA = dst.A / 255f * (1 - srcA);
        float outA = srcA + dstA;
        icon[x, y] = new GBX.NET.Color(
            (src.R * srcA + dst.R * dstA) / outA,
            (src.G * srcA + dst.G * dstA) / outA,
            (src.B * srcA + dst.B * dstA) / outA,
            outA * 255);
    }

    /// <summary>
    /// Loads a PNG from the override directory if it has one with that file name, else the embedded one.
    /// Badges are embedded under Templates/IconBadges, the effect sheet directly under Templates.
    /// </summary>
    static Image<Rgba32>? LoadImage(string fileName, string? directory, string resourceFolder = "IconBadges.")
    {
        if (!string.IsNullOrEmpty(directory))
        {
            var path = Path.Combine(directory, fileName);
            if (File.Exists(path))
                return Image.Load<Rgba32>(path);
        }
        using var stream = TemplateLoader.TryGetTemplate(resourceFolder + fileName);
        return stream is null ? null : Image.Load<Rgba32>(stream);
    }
}
