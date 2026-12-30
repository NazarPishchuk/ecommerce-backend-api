namespace ECommerce.Application.DTOs.Users;

public class GetAdminUserDto
{
    public string Id { get; set; } = null!;
    public string Email { get; set; } = null!;
    public string FirstName { get; set; } = null!;
    public string LastName { get; set; } = null!;
    public IReadOnlyList<string> Roles { get; set; } = [];

    /// <summary>The ban belongs to the user and outlives a deleted store.</summary>
    public bool IsSellerBanned { get; set; }

    /// <summary>Null if the user has no store.</summary>
    public int? SellerProfileId { get; set; }
}
