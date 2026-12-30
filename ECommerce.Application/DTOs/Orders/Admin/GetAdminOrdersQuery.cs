using ECommerce.Application.DTOs.Common;

namespace ECommerce.Application.DTOs.Orders.Admin;

/// <summary>
/// Query string of the admin order list; the statuses are names, bound as
/// text so that numbers are refused.
/// </summary>
public class GetAdminOrdersQuery : PageQuery
{
    public string? Status { get; set; }
    public string? PaymentStatus { get; set; }

    /// <summary>The exact order id or part of the customer's email address.</summary>
    public string? Search { get; set; }
}
