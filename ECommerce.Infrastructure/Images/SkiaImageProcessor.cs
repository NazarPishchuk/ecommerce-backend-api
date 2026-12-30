using ECommerce.Application.Interfaces;
using ECommerce.Application.Products;
using ECommerce.Application.Results;
using SkiaSharp;

namespace ECommerce.Infrastructure.Images;

/// <remarks>Register as a singleton: the instance limits parallel decoding.</remarks>
public sealed class SkiaImageProcessor : IImageProcessor
{
    private const int WebpQuality = 82;

    // An image of the maximum size needs about 160 MB while it is decoded.
    private readonly SemaphoreSlim _slots = new(2);

    public async Task<Result<byte[]>> ConvertToWebpAsync(
        Stream file,
        CancellationToken cancellationToken)
    {
        await _slots.WaitAsync(cancellationToken);

        try
        {
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, cancellationToken);

            return Convert(buffer.ToArray());
        }
        finally
        {
            _slots.Release();
        }
    }

    private static Result<byte[]> Convert(byte[] file)
    {
        using var data = SKData.CreateCopy(file);

        // Reads the header only. The format comes from the content.
        using var codec = SKCodec.Create(data);

        if (codec?.EncodedFormat is not
            (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or SKEncodedImageFormat.Webp))
        {
            return Result<byte[]>.Failure(ProductImageRules.InvalidImage);
        }

        var (width, height) = (codec.Info.Width, codec.Info.Height);

        if ((long)width * height > ProductImageRules.MaxPixels)
            return Result<byte[]>.Failure(ProductImageRules.TooManyPixels);

        // Converted to sRGB, because the color profile is not kept either.
        using var srgb = SKColorSpace.CreateSrgb();
        using var pixels = new SKBitmap(
            new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul, srgb));

        // Anything but Success is a damaged file, for example a truncated one.
        if (codec.GetPixels(pixels.Info, pixels.GetPixels()) != SKCodecResult.Success)
            return Result<byte[]>.Failure(ProductImageRules.InvalidImage);

        // Lets the image below share the pixels instead of copying them.
        pixels.SetImmutable();

        return Result<byte[]>.Success(Encode(pixels, codec.EncodedOrigin, srgb));
    }

    private static byte[] Encode(SKBitmap pixels, SKEncodedOrigin origin, SKColorSpace colorSpace)
    {
        var scale = Math.Min(
            1f,
            (float)ProductImageRules.MaxStoredSide / Math.Max(pixels.Width, pixels.Height));
        var width = Math.Max(1, (int)Math.Round(pixels.Width * scale));
        var height = Math.Max(1, (int)Math.Round(pixels.Height * scale));

        // The last four orientations turn the image by 90 degrees.
        var (uprightWidth, uprightHeight) = origin >= SKEncodedOrigin.LeftTop
            ? (height, width)
            : (width, height);

        using var surface = SKSurface.Create(new SKImageInfo(
            uprightWidth, uprightHeight, SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace))
            ?? throw new InvalidOperationException("The image surface could not be created.");
        using var image = SKImage.FromBitmap(pixels);

        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.SetMatrix(ToUpright(origin, width, height));
        surface.Canvas.DrawImage(
            image,
            new SKRect(0, 0, width, height),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));

        using var upright = surface.Snapshot();
        using var webp = upright.Encode(SKEncodedImageFormat.Webp, WebpQuality)
            ?? throw new InvalidOperationException("The image could not be encoded as WebP.");

        return webp.ToArray();
    }

    /// <summary>Maps the stored image of the given size to its upright position.</summary>
    private static SKMatrix ToUpright(SKEncodedOrigin origin, float width, float height) =>
        origin switch
        {
            // Arguments: x' = a*x + b*y + c, then y' = d*x + e*y + f.
            SKEncodedOrigin.TopRight => Matrix(-1, 0, width, 0, 1, 0),
            SKEncodedOrigin.BottomRight => Matrix(-1, 0, width, 0, -1, height),
            SKEncodedOrigin.BottomLeft => Matrix(1, 0, 0, 0, -1, height),
            SKEncodedOrigin.LeftTop => Matrix(0, 1, 0, 1, 0, 0),
            SKEncodedOrigin.RightTop => Matrix(0, -1, height, 1, 0, 0),
            SKEncodedOrigin.RightBottom => Matrix(0, -1, height, -1, 0, width),
            SKEncodedOrigin.LeftBottom => Matrix(0, 1, 0, -1, 0, width),
            _ => SKMatrix.Identity
        };

    private static SKMatrix Matrix(float a, float b, float c, float d, float e, float f) =>
        new(a, b, c, d, e, f, 0, 0, 1);
}
