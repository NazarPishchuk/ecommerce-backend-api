namespace ECommerce.Infrastructure.Identity;

public sealed class DemoDataOptions
{
    public const string SectionName = "DemoData";

    /// <summary>
    /// Demo mode: creates the demo data, lets anybody sign in to the demo
    /// accounts and masks the personal data of all other users for admins.
    /// </summary>
    public bool Enabled { get; init; }

    /// <summary>
    /// Password of the demo customer and sellers; set it outside source
    /// control. The demo admin gets a random password instead.
    /// </summary>
    public string Password { get; init; } = "";
}
