namespace ECommerce.Application.DTOs.Authentication;

public sealed class DemoLoginRequest
{
    /// <summary>customer, techSeller, fashionSeller, homeSeller or admin.</summary>
    public string? Account { get; init; }
}
