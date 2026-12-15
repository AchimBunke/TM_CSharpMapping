using GBX.NET.Engines.GameData;
using GBX.NET.Engines.Plug;
using static GBX.NET.Engines.Plug.CPlugSurface;

namespace TM_GenericMapping.Items;

public static class ChunkSafeItemOperations
{

    public static void NullifyIcon(CGameItemModel item)
        => SetIcon(item, null, null);
    
    /// <summary>
    /// Sets the icon. A pixel icon is stored as WebP instead, like the game's own items: raw pixel icons don't
    /// show for prefab items in game. Read it back with <see cref="IconCodec.DecodeWebP"/>.
    /// </summary>
    public static void SetIcon(CGameItemModel item, GBX.NET.Color[,]? icon, byte[]? iconWebP)
    {
        if (icon is not null && iconWebP is null)
            iconWebP = IconCodec.EncodeWebP(icon);
        if (iconWebP is not null)
            icon = null;   // the file holds only one of them (the WebP), keep the node the same as what's saved
        item.Icon = icon;
        item.IconWebP = iconWebP;

        if (icon == null && iconWebP == null)
        {
            // pretty sure this is necessary to remove
            item.RemoveChunk<CGameCtnCollector.HeaderChunk2E001004>();
            // not sure if this is nessecary but it works
            item.Flags = (CGameCtnCollector.ECollectorFlags)8;
        }
        else
        {
            // this chunk saves icon data
            if (!item.TryCreateChunk<CGameCtnCollector.HeaderChunk2E001004>(out var iconChunk))
            {
                iconChunk = item.GetChunk<CGameCtnCollector.HeaderChunk2E001004>();
            }
            // not sure why but every item has this
            iconChunk!.U01 = 1;
            // idk
            iconChunk.IsHeavy = true;
            // this flag seems to be required for the game to load the icon
            item.Flags = (CGameCtnCollector.ECollectorFlags)16;
        }
    } 


    public static void SetSurfaceGameplayId(CPlugSurface surface, LegacyGameplayId gameplayId)
        => SetSurfaceGameplayId(surface, (ushort)gameplayId);
    public static void SetSurfaceGameplayId(CPlugSurface surface, ushort gameplayId)
    {
        var chunk = surface.GetChunk<Chunk0900C003>()!;
        chunk.U04 = [gameplayId];
    }
    /// <summary>
    /// Collision (not trigger) surface: one material slot per physics id, in order of first use, each triangle's
    /// SurfaceIndex pointing at the slot of its own id (U02). Chunk 0x0900C003 U04 is that slot -> physics id table,
    /// as in Nadeo's items (ObstaclePusher: U02 [4, 77, 4]). Moving parts (dyna shapes) take their physics from the
    /// slot, not from the triangle: a single slot 0 made every moving mesh Concrete.
    /// </summary>
    public static void SetSurfaceMaterialSlots(CPlugSurface surface)
    {
        var chunk = surface.GetChunk<Chunk0900C003>()!;
        if (surface.Surf is not Mesh mesh || mesh.Triangles is not { Length: > 0 } triangles)
        {
            chunk.U04 = [0];
            return;
        }
        var slots = new List<ushort>();
        for (int i = 0; i < triangles.Length; i++)
        {
            ushort id = (ushort)triangles[i].U02;
            int slot = slots.IndexOf(id);
            if (slot < 0)
            {
                slot = slots.Count;
                slots.Add(id);
            }
            triangles[i] = triangles[i] with { SurfaceIndex = (short)slot };
        }
        chunk.U04 = slots.ToArray();
    }
    public static ushort GetSurfaceGameplayId(CPlugSurface surface)
    {
        var chunk = surface.GetChunk<Chunk0900C003>();
        if (chunk?.U04?.Length > 0)
            return chunk.U04[0];
        return 0;
    }
}
