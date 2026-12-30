using AutoMapper;
using ECommerce.Application.Authorization;
using ECommerce.Application.DTOs.Authentication;
using ECommerce.Application.DTOs.Sellers;
using ECommerce.Application.Interfaces;
using ECommerce.Application.Results;
using ECommerce.Domain.Entities;

namespace ECommerce.Application.Services;

public class SellerProfileService(ISellerProfileRepository sellerProfileRepository,
                                  IMapper mapper,
                                  IIdentityService identityService,
                                  IUnitOfWork unitOfWork,
                                  IProductRepository productRepository,
                                  IAuthService authService,
                                  IAdminUserDataReader userDataReader) : ISellerProfileService
{
    public async Task<Result<CreateSellerProfileResponse>> CreateSellerProfileAsync(
        string userId, 
        CreateSellerProfileDto dto, 
        CancellationToken cancellationToken)
    {
        var sellerBanResult = await identityService.IsSellerBannedAsync(userId);

        if (sellerBanResult.IsFailure)
        {
            return Result<CreateSellerProfileResponse>.Failure(
                sellerBanResult.Error!);
        }

        if (sellerBanResult.Value == true)
        {
            return Result<CreateSellerProfileResponse>.Failure(new Error(
                "SellerProfile.UserBanned",
                ErrorType.Forbidden,
                "User is banned from creating a seller profile."));
        }

        var existingSellerProfile = await sellerProfileRepository.GetByUserIdAsNoTrackingAsync(
            userId,
            cancellationToken);

        if (existingSellerProfile is not null)
        {
            return Result<CreateSellerProfileResponse>.Failure(new Error(
                "SellerProfile.AlreadyExists",
                ErrorType.Conflict,
                "Seller profile already exists."));
        }

        var sellerProfile = mapper.Map<SellerProfile>(dto);

        sellerProfile.UserId = userId;
        sellerProfile.CreatedAt = DateTime.UtcNow;

        await using var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

        var roleResult = await identityService.AddToRoleAsync(
            userId,
            AppRoles.Seller);

        if (roleResult.IsFailure)
        {
            return Result<CreateSellerProfileResponse>.Failure(
                roleResult.Error!);
        }

        sellerProfileRepository.Add(sellerProfile);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        var tokenVersionResult = await identityService.IncrementTokenVersionAsync(userId);

        if (tokenVersionResult.IsFailure)
        {
            return Result<CreateSellerProfileResponse>.Failure(
                tokenVersionResult.Error!);
        }

        var tokenResult = await authService.GenerateAccessTokenAsync(userId);

        if (tokenResult.IsFailure)
        {
            return Result<CreateSellerProfileResponse>.Failure(tokenResult.Error!);
        }

        await transaction.CommitAsync(cancellationToken);

        var sellerProfileDto = mapper.Map<GetSellerProfileDto>(sellerProfile);

        var response = new CreateSellerProfileResponse
        {
            SellerProfile = sellerProfileDto,
            Auth = tokenResult.Value!
        };

        return Result<CreateSellerProfileResponse>.Success(response);
    }

    public async Task<Result<LoginResponse>> DeleteMineSellerProfileAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        var sellerProfile = await sellerProfileRepository.GetByUserIdAsync(
            userId,
            cancellationToken);

        if (sellerProfile is null)
        {
            return Result<LoginResponse>.Failure(new Error(
                "SellerProfile.NotFound",
                ErrorType.NotFound,
                "Seller profile was not found."));
        }

        await using var transaction =
            await unitOfWork.BeginTransactionAsync(cancellationToken);

        var deleteResult = await DeleteSellerProfileDataAsync(
            sellerProfile,
            removeSellerRole: true,
            cancellationToken);

        if (deleteResult.IsFailure)
        {
            return Result<LoginResponse>.Failure(
                deleteResult.Error!);
        }

        var tokenVersionResult = await identityService.IncrementTokenVersionAsync(userId);

        if (tokenVersionResult.IsFailure)
        {
            return Result<LoginResponse>.Failure(
                tokenVersionResult.Error!);
        }

        var tokenResult = await authService.GenerateAccessTokenAsync(
            userId);

        if (tokenResult.IsFailure)
        {
            return Result<LoginResponse>.Failure(
                tokenResult.Error!);
        }

        await transaction.CommitAsync(cancellationToken);

        return Result<LoginResponse>.Success(
            tokenResult.Value!);
    }

    public async Task<Result> DeleteSellerProfileByIdAsync(
        int id,
        CancellationToken cancellationToken)
    {
        var sellerProfile = await sellerProfileRepository.GetByIdAsync(
            id,
            cancellationToken);

        if (sellerProfile is null)
        {
            return Result.Failure(new Error(
                "SellerProfile.NotFound",
                ErrorType.NotFound,
                "Seller profile was not found."));
        }

        await using var transaction =
            await unitOfWork.BeginTransactionAsync(cancellationToken);

        // First, because it locks the user row until this transaction ends:
        // unban locks the same row first, so the ban state read next is final.
        var tokenVersionResult = await identityService.IncrementTokenVersionAsync(
            sellerProfile.UserId);

        if (tokenVersionResult.IsFailure)
        {
            return tokenVersionResult;
        }

        var sellerBanResult = await identityService.IsSellerBannedAsync(
            sellerProfile.UserId);

        if (sellerBanResult.IsFailure)
        {
            return Result.Failure(sellerBanResult.Error!);
        }

        // The ban already removed the Seller role.
        var deleteResult = await DeleteSellerProfileDataAsync(
            sellerProfile,
            removeSellerRole: !sellerBanResult.Value,
            cancellationToken);

        if (deleteResult.IsFailure)
        {
            return deleteResult;
        }

        await transaction.CommitAsync(cancellationToken);

        return Result.Success();
    }

    private async Task<Result> DeleteSellerProfileDataAsync(
        SellerProfile sellerProfile,
        bool removeSellerRole,
        CancellationToken cancellationToken)
    {
        // Checkout must update stock on an active seller product before creating a SellerOrder.
        // Deactivating products first holds their write locks until this transaction ends.
        await productRepository.DeactivateBySellerProfileIdAsync(
            sellerProfile.Id,
            cancellationToken);

        if (await sellerProfileRepository.HasPendingSellerOrdersAsync(
                sellerProfile.Id,
                cancellationToken))
        {
            return Result.Failure(new Error(
                "SellerProfile.HasPendingOrders",
                ErrorType.Conflict,
                "Seller profile cannot be deleted while it has pending orders."));
        }

        await productRepository.DetachFromSellerProfileAsync(
            sellerProfile.Id,
            cancellationToken);

        if (removeSellerRole)
        {
            var roleResult = await identityService.RemoveFromRoleAsync(
                sellerProfile.UserId,
                AppRoles.Seller);

            if (roleResult.IsFailure)
            {
                return roleResult;
            }
        }

        sellerProfileRepository.Remove(sellerProfile);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }

    public async Task<Result<GetSellerProfileDto>> GetMineSellerProfileAsync(
        string userId, 
        CancellationToken cancellationToken)
    {
        var sellerProfile = await sellerProfileRepository.GetByUserIdAsNoTrackingAsync(
            userId,
            cancellationToken);

        if (sellerProfile is null)
        {
            return Result<GetSellerProfileDto>.Failure(new Error(
                "SellerProfile.NotFound",
                ErrorType.NotFound,
                "Seller profile was not found."));
        }

        var sellerProfileDto =
            mapper.Map<GetSellerProfileDto>(sellerProfile);

        return Result<GetSellerProfileDto>.Success(sellerProfileDto);
    }

    public async Task<Result<GetSellerProfileDto>> GetSellerProfileByIdAsync(
        int id, 
        CancellationToken cancellationToken)
    {
        var sellerProfile = await sellerProfileRepository.GetPublicByIdAsync(
            id,
            cancellationToken);

        if(sellerProfile is null)
        {
            return Result<GetSellerProfileDto>.Failure(new Error(
                "SellerProfile.NotFound",
                ErrorType.NotFound,
                "Seller profile was not found."));

        }

        var sellerProfileDto = mapper.Map<GetSellerProfileDto>(sellerProfile);

        return Result<GetSellerProfileDto>.Success(sellerProfileDto);
    }

    public async Task<Result<IReadOnlyList<GetSellerProfileListDto>>> GetSellerProfileListAsync(
        CancellationToken cancellationToken)
    {
        var sellerProfiles = await sellerProfileRepository.GetAllPublicAsync(
            cancellationToken);

        var sellerProfileDtos = mapper.Map<IReadOnlyList<GetSellerProfileListDto>>(sellerProfiles);

        return Result<IReadOnlyList<GetSellerProfileListDto>>.Success(
            sellerProfileDtos);
    }

    public async Task<Result> UpdateSellerProfileAsync(
        string userId, 
        UpdateSellerProfileDto dto, 
        CancellationToken cancellationToken)
    {
        var sellerProfile = await sellerProfileRepository.GetByUserIdAsync(
            userId, 
            cancellationToken);

        if (sellerProfile is null)
        {
            return Result.Failure(new Error(
                "SellerProfile.NotFound",
                ErrorType.NotFound,
                "Seller profile was not found."));
        }

        mapper.Map(dto, sellerProfile);

        await unitOfWork.SaveChangesAsync(cancellationToken);

        return Result.Success();
    }

    public async Task<Result> BanSellerAsync(
        int id,
        CancellationToken cancellationToken)
    {
        var sellerProfile = await sellerProfileRepository.GetByIdAsync(
            id,
            cancellationToken);

        if (sellerProfile is null)
        {
            return Result.Failure(new Error(
                "SellerProfile.NotFound",
                ErrorType.NotFound,
                "Seller profile was not found."));
        }

        await using var transaction =
            await unitOfWork.BeginTransactionAsync(cancellationToken);

        var banResult = await identityService.BanSellerAsync(
            sellerProfile.UserId);

        if (banResult.IsFailure)
        {
            return banResult;
        }

        var roleResult = await identityService.RemoveFromRoleAsync(
            sellerProfile.UserId,
            AppRoles.Seller);

        if (roleResult.IsFailure)
        {
            return roleResult;
        }

        var tokenVersionResult =
            await identityService.IncrementTokenVersionAsync(
                sellerProfile.UserId);

        if (tokenVersionResult.IsFailure)
        {
            return tokenVersionResult;
        }

        await transaction.CommitAsync(cancellationToken);

        return Result.Success();
    }

    public async Task<Result> UnbanSellerAsync(
        int id,
        CancellationToken cancellationToken)
    {
        var sellerProfile = await sellerProfileRepository.GetByIdAsync(
            id,
            cancellationToken);

        if (sellerProfile is null)
        {
            return Result.Failure(new Error(
                "SellerProfile.NotFound",
                ErrorType.NotFound,
                "Seller profile was not found."));
        }

        return await UnbanSellerByUserIdAsync(
            sellerProfile.UserId,
            cancellationToken);
    }

    public async Task<Result> UnbanSellerByUserIdAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        await using var transaction =
            await unitOfWork.BeginTransactionAsync(cancellationToken);

        var sellerBanResult = await identityService.IsSellerBannedAsync(userId);

        if (sellerBanResult.IsFailure)
        {
            return Result.Failure(sellerBanResult.Error!);
        }

        // Nothing to lift: repeating an unban changes nothing.
        if (!sellerBanResult.Value)
        {
            return Result.Success();
        }

        // The first write, because it locks the user row until this transaction ends:
        // admin deletion locks the same row first, so the profile read next
        // cannot be deleted by it before this commit.
        var unbanResult = await identityService.UnbanSellerAsync(userId);

        if (unbanResult.IsFailure)
        {
            return unbanResult;
        }

        var sellerProfile = await sellerProfileRepository.GetByUserIdAsNoTrackingAsync(
            userId,
            cancellationToken);

        // Without a store the user only becomes able to create a new one.
        if (sellerProfile is not null)
        {
            var roleResult = await identityService.AddToRoleAsync(
                userId,
                AppRoles.Seller);

            if (roleResult.IsFailure)
            {
                return roleResult;
            }
        }

        var tokenVersionResult =
            await identityService.IncrementTokenVersionAsync(userId);

        if (tokenVersionResult.IsFailure)
        {
            return tokenVersionResult;
        }

        await transaction.CommitAsync(cancellationToken);

        return Result.Success();
    }

    public async Task<Result<IReadOnlyList<GetAdminSellerProfileDto>>> GetAdminSellerProfileListAsync(
        CancellationToken cancellationToken)
    {
        var sellerProfiles =
            await sellerProfileRepository.GetAllForAdminAsync(
                cancellationToken);

        var owners = await userDataReader.GetByUserIdsAsync(
            sellerProfiles.Select(sellerProfile => sellerProfile.UserId),
            cancellationToken);

        foreach (var sellerProfile in sellerProfiles)
        {
            var owner = owners[sellerProfile.UserId];

            sellerProfile.OwnerEmail = owner.Email;
            sellerProfile.OwnerFirstName = owner.FirstName;
            sellerProfile.OwnerLastName = owner.LastName;
        }

        return Result<IReadOnlyList<GetAdminSellerProfileDto>>.Success(
            sellerProfiles);
    }
}
