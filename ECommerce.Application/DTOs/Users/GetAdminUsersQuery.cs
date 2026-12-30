using ECommerce.Application.DTOs.Common;

namespace ECommerce.Application.DTOs.Users;

/// <summary>Query string of the admin user list.</summary>
public class GetAdminUsersQuery : PageQuery
{
    /// <summary>Part of the email address, first name, last name or full name.</summary>
    public string? Search { get; set; }

    public bool? SellerBanned { get; set; }
}
