using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;

namespace TM_GenericMapping.Items;

/// <summary>
/// Converts item icons between GBX.NET's pixel array (0-255 floats) and the lossless WebP the game writes
/// since 2022. Prefab items (moving, fx, veget trees, variants) only show a WebP icon in game.
/// The game stores the WebP bottom row first (like the raw pixel data), so rows are flipped both ways.
/// </summary>
public static class IconCodec
{
    public static byte[] EncodeWebP(GBX.NET.Color[,] icon)
    {
        using var image = new Image<Rgba32>(icon.GetLength(0), icon.GetLength(1));
        for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                var c = icon[x, image.Height - 1 - y];
                image[x, y] = new Rgba32(ToByte(c.R), ToByte(c.G), ToByte(c.B), ToByte(c.A));
            }
        using var stream = new MemoryStream();
        image.SaveAsWebp(stream, new WebpEncoder
        {
            FileFormat = WebpFileFormatType.Lossless,
            // the default replaces the color of invisible pixels with anything that compresses well (often white),
            // which is visible in game (see PremultiplyAlpha)
            TransparentColorMode = WebpTransparentColorMode.Preserve,
        });
        return stream.ToArray();
    }

    public static GBX.NET.Color[,]? DecodeWebP(byte[]? webP)
    {
        if (webP is null || webP.Length == 0)
            return null;
        using var image = Image.Load<Rgba32>(webP);
        var icon = new GBX.NET.Color[image.Width, image.Height];
        for (int y = 0; y < image.Height; y++)
            for (int x = 0; x < image.Width; x++)
            {
                var p = image[x, y];
                icon[x, image.Height - 1 - y] = new GBX.NET.Color(p.R, p.G, p.B, p.A);
            }
        return icon;
    }

    /// <summary>
    /// Multiplies the colors with their alpha, the way the game's own icons are stored: the game adds the stored color
    /// to the background, so any color left in transparent pixels is visible (as an outline or a filled background).
    /// </summary>
    public static void PremultiplyAlpha(GBX.NET.Color[,] icon)
    {
        for (int x = 0; x < icon.GetLength(0); x++)
            for (int y = 0; y < icon.GetLength(1); y++)
            {
                var c = icon[x, y];
                float alpha = Math.Clamp(c.A / 255f, 0, 1);
                icon[x, y] = new GBX.NET.Color(MathF.Round(c.R * alpha), MathF.Round(c.G * alpha), MathF.Round(c.B * alpha), c.A);
            }
    }

    static byte ToByte(float value) => (byte)Math.Clamp(MathF.Round(value), 0, 255);
}
