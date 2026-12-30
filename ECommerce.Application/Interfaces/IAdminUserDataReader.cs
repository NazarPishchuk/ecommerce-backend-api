using ECommerce.Application.Users;

namespace ECommerce.Application.Interfaces;

/// <summary>
/// The only source of users' email addresses and names in admin responses.
/// Admin queries return user ids; services add the personal data from here.
/// </summary>
public interface IAdminUserDataReader
{
    /// <summary>
    /// Personal data by user id, read with one query. Has an entry for every
    /// given id: a neutral placeholder if the user no longer exists. In demo
    /// mode the data of all users except the demo accounts is masked.
    /// </summary>
    Task<IReadOnlyDictionary<string, AdminUserData>> GetByUserIdsAsync(
        IEnumerable<string> userIds,
        CancellationToken cancellationToken);
}
