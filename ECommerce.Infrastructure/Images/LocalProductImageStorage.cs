using System.Security.Cryptography;
using System.Text.RegularExpressions;
using ECommerce.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace ECommerce.Infrastructure.Images;

/// <summary>
/// Uploaded product images in a folder of the local disk, which the Api serves
/// under <see cref="PublicPath"/>.
/// </summary>
/// <param name="rootPath">Absolute path of the existing uploads folder.</param>
public sealed partial class LocalProductImageStorage(
    string rootPath,
    ILogger<LocalProductImageStorage> logger) : IProductImageStorage
{
    public const string PublicPath = "/images/uploads";

    public async Task<string> SaveAsync(
        ReadOnlyMemory<byte> webp,
        CancellationToken cancellationToken)
    {
        var name = $"{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}.webp";
        var url = $"{PublicPath}/{name}";

        try
        {
            await using var file = new FileStream(
                Path.Combine(rootPath, name),
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None);
            await file.WriteAsync(webp, cancellationToken);
        }
        catch
        {
            // Nothing refers to an incomplete file.
            await DeleteAsync(url);
            throw;
        }

        return url;
    }

    public Task DeleteAsync(string? imageUrl)
    {
        // Only names created by SaveAsync, so no other file can be reached.
        if (imageUrl is null || !UploadUrl().IsMatch(imageUrl))
            return Task.CompletedTask;

        try
        {
            File.Delete(Path.Combine(rootPath, imageUrl[(PublicPath.Length + 1)..]));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(
                exception,
                "The unused product image {ImageUrl} could not be deleted.",
                imageUrl);
        }

        return Task.CompletedTask;
    }

    [GeneratedRegex(@"\A/images/uploads/[0-9a-f]{32}\.webp\z")]
    private static partial Regex UploadUrl();
}
