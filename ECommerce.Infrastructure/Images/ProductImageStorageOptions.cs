namespace ECommerce.Infrastructure.Images;

public sealed class ProductImageStorageOptions
{
    public const string SectionName = "ImageStorage";

    /// <summary>
    /// Folder of the uploaded images. A relative path starts at the content
    /// root. Must not be inside wwwroot, which holds the demo images.
    /// </summary>
    public string RootPath { get; set; } = "";
}
