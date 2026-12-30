using SkiaSharp;

namespace ECommerce.IntegrationTests.Infrastructure;

/// <summary>Image files generated in code.</summary>
public static class TestImages
{
    /// <summary>The left half is red, the right half is blue.</summary>
    public static byte[] Create(SKEncodedImageFormat format, int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(bitmap))
        using (var blue = new SKPaint { Color = SKColors.Blue })
        {
            canvas.Clear(SKColors.Red);
            canvas.DrawRect(width / 2, 0, width - width / 2, height, blue);
        }

        return Encode(bitmap, format);
    }

    /// <summary>One byte per pixel, so that very large images stay cheap.</summary>
    public static byte[] CreateGrayPng(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Gray8, SKAlphaType.Opaque);

        return Encode(bitmap, SKEncodedImageFormat.Png);
    }

    /// <summary>Adds an EXIF block with only the orientation tag to a JPEG file.</summary>
    public static byte[] WithExifOrientation(byte[] jpeg, byte orientation)
    {
        byte[] exif =
        [
            0xFF, 0xE1, 0x00, 0x22,             // APP1, 34 bytes
            .. "Exif\0\0"u8,
            .. "MM\0*"u8, 0, 0, 0, 8,           // big-endian TIFF, first directory at 8
            0, 1,                               // one entry
            0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, orientation, 0, 0,
            0, 0, 0, 0                          // no further directory
        ];

        // Right after the start-of-image marker.
        return [.. jpeg[..2], .. exif, .. jpeg[2..]];
    }

    private static byte[] Encode(SKBitmap bitmap, SKEncodedImageFormat format)
    {
        using var data = bitmap.Encode(format, 90);

        return data.ToArray();
    }
}
