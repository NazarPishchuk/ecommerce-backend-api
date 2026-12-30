namespace ECommerce.Api.RateLimiting;

/// <summary>Policies applied in addition to the global limit.</summary>
public static class RateLimitPolicies
{
    public const string Login = "auth-login";
    public const string Register = "auth-register";
    public const string ResendConfirmation = "auth-resend-confirmation";
    public const string Checkout = "orders-checkout";
    public const string Payment = "orders-payment";
    public const string ImageUpload = "products-image-upload";
}
