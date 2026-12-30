using System.Net;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;

namespace ECommerce.IntegrationTests.Products;

/// <summary>
/// Product image files through the real Api pipeline, from a temporary web
/// root. No request here reaches a database.
/// </summary>
public sealed class ProductImageFileTests : IDisposable
{
    private const string Origin = "https://shop.example.test";

    private readonly DirectoryInfo _webRoot = Directory.CreateTempSubdirectory("product-images-");
    private readonly ApiFactory _api = new("Server=unused.test");

    public void Dispose()
    {
        _api.Dispose();
        _webRoot.Delete(recursive: true);
    }

    [Fact]
    public async Task Image_IsPublic_ReadableCrossOrigin_AndUsesNoRateLimitPermits()
    {
        byte[] content = [1, 2, 3];
        var images = _webRoot.CreateSubdirectory("images/products");
        await File.WriteAllBytesAsync(Path.Combine(images.FullName, "headphones.webp"), content);

        var client = _api.WithWebHostBuilder(builder =>
        {
            builder.UseWebRoot(_webRoot.FullName);
            builder.UseSetting("Cors:AllowedOrigins:0", Origin);
            builder.UseSetting("RateLimiting:GlobalPerMinute", "1");
        }).CreateClient();
        client.DefaultRequestHeaders.Add("Origin", Origin);

        for (var request = 1; request <= 3; request++)
        {
            var image = await client.GetAsync("/images/products/headphones.webp");

            Assert.Equal(HttpStatusCode.OK, image.StatusCode);
            Assert.Equal("image/webp", image.Content.Headers.ContentType?.MediaType);
            Assert.Equal(content, await image.Content.ReadAsByteArrayAsync());
            Assert.Equal(Origin, Assert.Single(image.Headers.GetValues("Access-Control-Allow-Origin")));
        }

        // The only permit is still available for the first API request.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/orders")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.GetAsync("/api/orders")).StatusCode);
    }
}
