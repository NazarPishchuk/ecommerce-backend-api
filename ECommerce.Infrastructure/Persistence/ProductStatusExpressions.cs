using System.Linq.Expressions;
using ECommerce.Application.Products;
using ECommerce.Domain.Entities;

namespace ECommerce.Infrastructure.Persistence;

/// <summary>
/// The rule of <see cref="AdminProductStatus"/>, shared by the admin product
/// filter and the dashboard. Every product has exactly one status.
/// </summary>
public static class ProductStatusExpressions
{
    public static Expression<Func<Product, bool>> Has(AdminProductStatus status) => status switch
    {
        AdminProductStatus.Active => product => product.IsActive && !product.IsBlocked,
        AdminProductStatus.Inactive => product => !product.IsActive && !product.IsBlocked,
        AdminProductStatus.Blocked => product => product.IsBlocked,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown product status.")
    };
}
