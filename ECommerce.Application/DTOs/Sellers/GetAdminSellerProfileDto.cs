namespace ECommerce.Application.DTOs.Sellers;

public class GetAdminSellerProfileDto
{
    public int Id { get; set; }

    public string UserId { get; set; } = null!;

    public string StoreName { get; set; } = null!;

    public string Description { get; set; } = null!;

    public DateTime CreatedAt { get; set; }

    public bool IsBanned { get; set; }

    public string OwnerEmail { get; set; } = null!;

    public string OwnerFirstName { get; set; } = null!;

    public string OwnerLastName { get; set; } = null!;

    /// <summary>All products of the store, also inactive and blocked ones.</summary>
    public int ProductCount { get; set; }
}
