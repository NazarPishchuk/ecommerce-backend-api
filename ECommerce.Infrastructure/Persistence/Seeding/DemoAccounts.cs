namespace ECommerce.Infrastructure.Persistence.Seeding;

/// <summary>
/// A demo user. Accounts with a store are sellers. The admin account is an
/// administrator only: it is not a customer and has no usable password, so
/// demo mode is the only way to sign in to it.
/// </summary>
public sealed record DemoAccount(
    string UserId,
    string Email,
    string FirstName,
    string LastName,
    DemoStore? Store = null,
    bool IsAdmin = false);

public sealed record DemoStore(string Name, string Description);

/// <summary>
/// The demo accounts. The fixed user ids mark the users created by
/// <see cref="DemoDataSeeder"/>: registered users always get a random id.
/// The store of a demo seller is the SellerProfile with that UserId.
/// Do not change the ids, existing databases contain them.
/// </summary>
public static class DemoAccounts
{
    public static readonly DemoAccount Customer = new(
        "4b13f17c-9039-466a-83c9-4026a7632a2f",
        "customer@demo.example",
        "Emma",
        "Carter");

    public static readonly DemoAccount TechSeller = new(
        "2c0a371b-f9d4-4773-97d1-6a65b6c40b80",
        "tech@demo.example",
        "Daniel",
        "Brooks",
        new DemoStore(
            "Voltix",
            "Everyday electronics, from headphones and smart home devices to desk accessories."));

    public static readonly DemoAccount FashionSeller = new(
        "7eb24a20-aa10-48a3-bd8a-3982f2c4e5bb",
        "fashion@demo.example",
        "Sofia",
        "Reyes",
        new DemoStore(
            "Urban Thread",
            "Modern clothing and accessories for the city, made to be worn every day."));

    public static readonly DemoAccount HomeSeller = new(
        "c2a0dacc-bac4-4b13-ace7-8481fc4c0fb7",
        "home@demo.example",
        "Oliver",
        "Bennett",
        new DemoStore(
            "Haven Living",
            "Home and lifestyle pieces that make every room warm, practical and inviting."));

    public static readonly DemoAccount Admin = new(
        "9d5e1c7a-3f64-4c0b-a2e8-61b7f0d4935c",
        "admin@demo.example",
        "Alex",
        "Morgan",
        IsAdmin: true);

    public static IReadOnlyList<DemoAccount> All { get; } =
        [Customer, TechSeller, FashionSeller, HomeSeller, Admin];
}
