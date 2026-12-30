using ECommerce.Application.Results;

namespace ECommerce.Application.Products;

/// <summary>Limits of an uploaded product image and the errors for breaking them.</summary>
public static class ProductImageRules
{
    public const int MaxFileBytes = 5 * 1024 * 1024;

    public const long MaxPixels = 40_000_000;

    /// <summary>Longest side of the stored image in pixels.</summary>
    public const int MaxStoredSide = 1200;

    public static readonly Error InvalidImage = new(
        "Product.InvalidImage",
        ErrorType.Validation,
        "Send a valid JPEG, PNG or WebP image as multipart/form-data in the field \"file\".");

    public static readonly Error TooManyPixels = new(
        "Product.TooManyPixels",
        ErrorType.Validation,
        "The image must not have more than 40 megapixels.");

    public static readonly Error TooLarge = new(
        "Product.ImageTooLarge",
        ErrorType.PayloadTooLarge,
        "The image file must not be larger than 5 MB.");
}
