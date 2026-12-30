using ECommerce.Application.Results;

namespace ECommerce.Application.Interfaces;

public interface IImageProcessor
{
    /// <summary>
    /// Decodes an untrusted JPEG, PNG or WebP file and returns it as a new
    /// WebP file: upright, reduced to the stored size and without the
    /// metadata of the original.
    /// </summary>
    Task<Result<byte[]>> ConvertToWebpAsync(
        Stream file,
        CancellationToken cancellationToken);
}
