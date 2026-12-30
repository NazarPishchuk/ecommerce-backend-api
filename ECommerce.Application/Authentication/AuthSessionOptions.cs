namespace ECommerce.Application.Authentication;

public sealed class AuthSessionOptions
{
    public const string SectionName = "Auth:Session";

    /// <summary>How long a session lasts after login. Refreshing does not extend it.</summary>
    public TimeSpan Lifetime { get; set; } = TimeSpan.FromDays(14);
}
