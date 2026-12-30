namespace ECommerce.Application.Interfaces;

/// <summary>
/// Demo mode (DemoData:Enabled): visitors sign in to the shared demo accounts
/// without a password, the demo admin included.
/// </summary>
public interface IDemoMode
{
    bool IsEnabled { get; }

    /// <summary>
    /// The user id of a demo account by its public name, such as "techSeller".
    /// Null for any other name, and for every name outside demo mode.
    /// </summary>
    string? FindUserId(string? accountName);

    /// <summary>
    /// False for the demo admin outside demo mode. Its sessions can be older
    /// than the switch, and personal data is no longer masked for them.
    /// </summary>
    bool AllowsSessionOf(string userId);
}
