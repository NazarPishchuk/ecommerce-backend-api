namespace ECommerce.Application.Users;

/// <summary>Personal data of a user as shown in admin responses.</summary>
public sealed record AdminUserData(
    string Email,
    string FirstName,
    string LastName);
