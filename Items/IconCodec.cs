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
        image.SaveAsWebp(stream, new WebpEncoder { FileFormat = WebpFileFormatType.Lossless });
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

    static byte ToByte(float value) => (byte)Math.Clamp(MathF.Round(value), 0, 255);
}
