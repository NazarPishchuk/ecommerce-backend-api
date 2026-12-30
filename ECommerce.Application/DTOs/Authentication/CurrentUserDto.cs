namespace ECommerce.Application.DTOs.Authentication;

public sealed record CurrentUserDto(
    string Id,
    string Email,
    string FirstName,
    string LastName,
    IReadOnlyCollection<string> Roles);
