namespace ECommerce.Infrastructure.Identity;

public sealed class DemoDataOptions
{
    public const string SectionName = "DemoData";

    public bool Enabled { get; init; }

    /// <summary>Password of every demo account; set it outside source control.</summary>
    public string Password { get; init; } = "";
}
