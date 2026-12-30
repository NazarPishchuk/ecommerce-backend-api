using ECommerce.Application.Common;
using ECommerce.Application.DTOs.Users;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.Application.Users;

namespace ECommerce.Application.Services;

public class AdminUserService(
    IAdminUserRepository userRepository,
    IAdminUserDataReader userDataReader) : IAdminUserService
{
    public async Task<Result<PagedResult<GetAdminUserDto>>> GetAllAsync(
        GetAdminUsersQuery query,
        CancellationToken cancellationToken)
    {
        var page = PageRequest.Create(query.Page, query.PageSize);

        if (page.IsFailure)
        {
            return Result<PagedResult<GetAdminUserDto>>.Failure(page.Error!);
        }

        var search = string.IsNullOrWhiteSpace(query.Search)
            ? null
            : query.Search.Trim();

        if (search?.Length > AdminUserFilter.MaxSearchLength)
        {
            return Result<PagedResult<GetAdminUserDto>>.Failure(new Error(
                "Users.InvalidSearch",
                ErrorType.Validation,
                $"Search must be at most {AdminUserFilter.MaxSearchLength} characters."));
        }

        var users = await userRepository.GetPageAsync(
            new AdminUserFilter(search, query.SellerBanned),
            page.Value!,
            cancellationToken);

        var userData = await userDataReader.GetByUserIdsAsync(
            users.Items.Select(user => user.Id),
            cancellationToken);

        foreach (var user in users.Items)
        {
            var data = userData[user.Id];

            user.Email = data.Email;
            user.FirstName = data.FirstName;
            user.LastName = data.LastName;
        }

        return Result<PagedResult<GetAdminUserDto>>.Success(users);
    }
}
