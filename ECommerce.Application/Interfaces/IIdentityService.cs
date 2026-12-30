using ECommerce.Application.DTOs.Authentication;
using ECommerce.Application.Results;

namespace ECommerce.Application.Interfaces;

public interface IIdentityService
{
    Task<bool> EmailExistsAsync(
       string email);
    Task<Result<string>> CreateUserAsync(
       string firstName,
       string lastName,
       string email,
       string password,
       string role);        
    Task<Result<string>> ValidateCredentialsAsync(
        string email,
        string password);
    Task<Result<IReadOnlyCollection<string>>> GetRolesAsync(
        string userId);
    Task<Result<string>> GenerateEmailConfirmationTokenAsync(
        string userId);
    Task<Result> ConfirmEmailAsync(
        string userId, 
        string token);

    Task<Result<string>>GetUnconfirmedUserIdByEmailAsync(
        string email);

    Task<Result> AddToRoleAsync(
        string userId,
        string role);

    Task<Result> RemoveFromRoleAsync(
        string userId,
        string role);

    Task<Result<string>> GetEmailAsync(
        string userId);

    Task<Result<CurrentUserDto>> GetCurrentUserAsync(
        string userId);

    Task<Result<int>> GetTokenVersionAsync(
        string userId);

    Task<Result> IncrementTokenVersionAsync(
        string userId);

    Task<Result<bool>> IsSellerBannedAsync(
        string userId);

    Task<Result> BanSellerAsync(
        string userId);

    Task<Result> UnbanSellerAsync(
        string userId);
}