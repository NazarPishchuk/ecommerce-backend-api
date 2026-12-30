using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using ECommerce.Application.Authorization;
using ECommerce.Application.DTOs.Products;
using ECommerce.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using SkiaSharp;

namespace ECommerce.IntegrationTests.Products;

/// <summary>
/// PUT and DELETE /api/products/{id}/image through the real Api pipeline,
/// with an uploads folder of its own for every test.
/// </summary>
public sealed class ProductImageUploadTests(SqlServerFixture sqlServer)
    : ApiIntegrationTest(sqlServer), IDisposable
{
    private const int MaxFileBytes = 5 * 1024 * 1024;

    private readonly DirectoryInfo _uploads = Directory.CreateTempSubdirectory("product-uploads-");
    private ApiFactory? _api;

    private ApiFactory Api => _api ??= new ApiFactory(Host.ConnectionString, _uploads.FullName);

    public void Dispose()
    {
        _api?.Dispose();
        _uploads.Delete(recursive: true);
    }

    [Fact]
    public async Task Upload_Replace_AndDelete()
    {
        var shop = await Host.SeedShopAsync();
        var seller = SellerClient(shop);
        var visitor = Api.CreateClient();

        // A photo taken with the camera turned: red is on top once upright.
        var photo = TestImages.WithExifOrientation(
            TestImages.Create(SKEncodedImageFormat.Jpeg, 2400, 1200),
            orientation: 6);
        var firstUrl = await UploadAsync(seller, shop.ProductId, photo);

        Assert.Matches(@"\A/images/uploads/[0-9a-f]{32}\.webp\z", firstUrl);
        Assert.Equal(firstUrl, await ImageUrlAsync(shop.ProductId));

        var response = await visitor.GetAsync(firstUrl);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/webp", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(
            "public, max-age=31536000, immutable",
            Assert.Single(response.Headers.NonValidated["Cache-Control"]));

        var stored = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(-1, stored.AsSpan().IndexOf("Exif"u8));
        Assert.Equal(-1, stored.AsSpan().IndexOf("EXIF"u8));
        using (var image = SKBitmap.Decode(stored))
        {
            Assert.Equal((600, 1200), (image.Width, image.Height));
            Assert.True(image.GetPixel(300, 100) is { Red: > 200, Blue: < 50 });
            Assert.True(image.GetPixel(300, 1100) is { Red: < 50, Blue: > 200 });
        }

        // Replace, with an image that is too small to be resized.
        var secondUrl = await UploadAsync(
            seller,
            shop.ProductId,
            TestImages.Create(SKEncodedImageFormat.Png, 100, 50));

        Assert.NotEqual(firstUrl, secondUrl);
        Assert.Equal(secondUrl, await ImageUrlAsync(shop.ProductId));
        Assert.Equal([Path.GetFileName(secondUrl)], StoredFiles());
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync(firstUrl)).StatusCode);
        using (var image = SKBitmap.Decode(await visitor.GetByteArrayAsync(secondUrl)))
            Assert.Equal((100, 50), (image.Width, image.Height));

        // Delete, and once more without an image.
        for (var request = 1; request <= 2; request++)
        {
            var deleted = await seller.DeleteAsync(ImagePath(shop.ProductId));

            Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
            Assert.Null(await ImageUrlAsync(shop.ProductId));
            Assert.Empty(StoredFiles());
        }
    }

    [Fact]
    public async Task NotAnImage_IsRejected()
    {
        var shop = await Host.SeedShopAsync();
        var seller = SellerClient(shop);
        var png = TestImages.Create(SKEncodedImageFormat.Png, 200, 200);

        HttpContent[] requests =
        [
            // Name and content type claim an image.
            Form(Encoding.UTF8.GetBytes("<script>alert(1)</script>")),
            Form([]),
            Form(png[..(png.Length / 2)]),
            Form(png, field: "image"),
            ApiClientExtensions.Json("{}")
        ];

        foreach (var request in requests)
        {
            await ApiClientExtensions.AssertProblemAsync(
                await seller.PutAsync(ImagePath(shop.ProductId), request),
                HttpStatusCode.BadRequest,
                "Product.InvalidImage");
        }

        Assert.Null(await ImageUrlAsync(shop.ProductId));
        Assert.Empty(StoredFiles());
    }

    [Fact]
    public async Task TooLargeFile_IsRejected()
    {
        var shop = await Host.SeedShopAsync();

        await ApiClientExtensions.AssertProblemAsync(
            await SellerClient(shop).PutAsync(ImagePath(shop.ProductId), Form(new byte[MaxFileBytes + 1])),
            HttpStatusCode.RequestEntityTooLarge,
            "Product.ImageTooLarge");
        Assert.Empty(StoredFiles());
    }

    /// <summary>Only a real server enforces the request size limit, the test server does not.</summary>
    [Fact]
    public async Task RequestOverTheSizeLimit_IsRejectedWithACode()
    {
        var shop = await Host.SeedShopAsync();
        Api.UseKestrel(0);
        var seller = SellerClient(shop);

        // The server answers before the body is sent, so that closing the
        // connection cannot interrupt the upload before the response is read.
        seller.DefaultRequestHeaders.ExpectContinue = true;

        await ApiClientExtensions.AssertProblemAsync(
            await seller.PutAsync(ImagePath(shop.ProductId), Form(new byte[2 * MaxFileBytes])),
            HttpStatusCode.RequestEntityTooLarge,
            "Product.ImageTooLarge");
        Assert.Empty(StoredFiles());
    }

    [Fact]
    public async Task TooManyPixels_AreRejected()
    {
        var shop = await Host.SeedShopAsync();

        // 40,005,000 pixels in a small file.
        await ApiClientExtensions.AssertProblemAsync(
            await SellerClient(shop).PutAsync(
                ImagePath(shop.ProductId),
                Form(TestImages.CreateGrayPng(8001, 5000))),
            HttpStatusCode.BadRequest,
            "Product.TooManyPixels");
        Assert.Empty(StoredFiles());
    }

    [Fact]
    public async Task ProductOfAnotherSeller_Is404_AndStaysUnchanged()
    {
        var shop = await Host.SeedShopAsync();
        var imageUrl = await UploadAsync(
            SellerClient(shop),
            shop.ProductId,
            TestImages.Create(SKEncodedImageFormat.Webp, 100, 50));
        var other = SellerClient(await Host.SeedShopAsync());

        // Not even decoded: an invalid file gets the same answer.
        await AssertNotFoundAsync(await other.PutAsync(ImagePath(shop.ProductId), Form([1, 2, 3])));
        await AssertNotFoundAsync(await other.PutAsync(
            ImagePath(shop.ProductId),
            Form(TestImages.Create(SKEncodedImageFormat.Png, 10, 10))));
        await AssertNotFoundAsync(await other.DeleteAsync(ImagePath(shop.ProductId)));

        Assert.Equal(imageUrl, await ImageUrlAsync(shop.ProductId));
        Assert.Equal([Path.GetFileName(imageUrl)], StoredFiles());

        static Task AssertNotFoundAsync(HttpResponseMessage response) =>
            ApiClientExtensions.AssertProblemAsync(response, HttpStatusCode.NotFound, "Product.NotFound");
    }

    private HttpClient SellerClient(ShopFixture shop) =>
        Api.CreateClientFor(shop.SellerId, AppRoles.Customer, AppRoles.Seller);

    private static string ImagePath(int productId) => $"/api/products/{productId}/image";

    private static MultipartFormDataContent Form(byte[] file, string field = "file")
    {
        var content = new ByteArrayContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");

        return new MultipartFormDataContent { { content, field, "../photo.jpg" } };
    }

    private static async Task<string> UploadAsync(HttpClient seller, int productId, byte[] file)
    {
        var response = await seller.PutAsync(ImagePath(productId), Form(file));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return (await response.Content.ReadFromJsonAsync<ProductImageDto>())!.ImageUrl;
    }

    private Task<string?> ImageUrlAsync(int productId) =>
        Host.QueryAsync(db => db.Products
            .Where(product => product.Id == productId)
            .Select(product => product.ImageUrl)
            .SingleAsync());

    private string[] StoredFiles() => [.. _uploads.GetFiles().Select(file => file.Name)];
}
