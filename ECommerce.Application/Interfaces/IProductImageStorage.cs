namespace ECommerce.Application.Interfaces;

/// <summary>Files of uploaded product images.</summary>
public interface IProductImageStorage
{
    /// <summary>Stores the image under a new random name and returns its public URL path.</summary>
    Task<string> SaveAsync(
        ReadOnlyMemory<byte> webp,
        CancellationToken cancellationToken);

    /// <summary>
    /// Deletes an uploaded image. Any other URL, such as that of a demo image,
    /// is ignored. A failure is logged and not thrown: the file is no longer
    /// referenced, so it only wastes space.
    /// </summary>
    Task DeleteAsync(string? imageUrl);
}
