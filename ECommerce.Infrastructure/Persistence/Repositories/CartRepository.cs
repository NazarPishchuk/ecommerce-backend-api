using ECommerce.Application.Interfaces;
using ECommerce.Domain.Entities;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using System.Runtime.CompilerServices;

namespace ECommerce.Infrastructure.Persistence.Repositories;

public class CartRepository(
    ECommerceDbContext dbContext) : ICartRepository
{

    public async Task<bool> TryConsumeItemsAsync(
    int cartId,
    IReadOnlyCollection<CartItem> items,
    CancellationToken cancellationToken)
    {
        // The caller must keep this operation inside the checkout transaction.
        foreach (var item in items.OrderBy(item => item.Id))
        {
            var deleted = await dbContext.CartItems
                .Where(x => x.CartId == cartId &&
                            x.Id == item.Id &&
                            x.ProductId == item.ProductId &&
                            x.Quantity == item.Quantity)
                .ExecuteDeleteAsync(cancellationToken);

            if (deleted != 1)
                return false;
        }

        return items.Count > 0;
    }
    public async Task<Cart?> GetByUserIdWithItemsAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        return await dbContext.Carts
            .AsNoTracking()
            .Include(x => x.CartItems)
                .ThenInclude(x => x.Product)
            .FirstOrDefaultAsync(
                x => x.UserId == userId,
                cancellationToken);
    }

    public async Task<Cart?> GetByUserIdAsync(
        string userId,
        CancellationToken cancellationToken)
    {
        return await dbContext.Carts
            .FirstOrDefaultAsync(
                x => x.UserId == userId,
                cancellationToken);
    }

    public async Task<CartItem?> GetItemByProductIdAsync(
        int cartId,
        int productId,
        CancellationToken cancellationToken)
    {
        return await dbContext.CartItems
            .FirstOrDefaultAsync(
                x => x.CartId == cartId &&
                     x.ProductId == productId,
                cancellationToken);
    }

    public async Task<CartItem?> GetItemByIdAsync(
        int cartId,
        int itemId,
        CancellationToken cancellationToken)
    {
        return await dbContext.CartItems
            .AsNoTracking()
            .FirstOrDefaultAsync(x =>
                x.CartId == cartId &&
                x.Id == itemId,
                cancellationToken);
    }

    public async Task<bool> TryIncreaseItemQuantityAsync(
        int cartId,
        int productId,
        int quantity,
        CancellationToken cancellationToken)
    {
        // Subtracting from the stock (never negative) cannot overflow int;
        // adding the requested quantity to the cart quantity could.
        var affectedRows = await dbContext.CartItems
            .Where(x =>
                x.CartId == cartId &&
                x.ProductId == productId &&
                x.Quantity <= x.Product.Quantity - quantity)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(
                        x => x.Quantity,
                        x => x.Quantity + quantity),
                cancellationToken);

        return affectedRows == 1;
    }

    public async Task<bool> TryDecrementItemQuantityAsync(
        int cartId,
        int itemId,
        CancellationToken cancellationToken)
    {
        var affectedRows = await dbContext.CartItems
            .Where(x =>
                x.CartId == cartId &&
                x.Id == itemId &&
                x.Quantity > 1)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(
                    x => x.Quantity,
                    x => x.Quantity - 1),
                cancellationToken);

        return affectedRows == 1;

    }

    public async Task<bool> TryDeleteLastUnitAsync(
        int cartId,
        int itemId,
        CancellationToken cancellationToken)
    {
        var affectedRows = await dbContext.CartItems
            .Where(x =>
                x.CartId == cartId &&
                x.Id == itemId &&
                x.Quantity == 1)
            .ExecuteDeleteAsync(cancellationToken);

        return affectedRows == 1;
    }

    public async Task<bool> TryAddItemAsync(
       CartItem cartItem,
       CancellationToken cancellationToken)
    {
        dbContext.CartItems.Add(cartItem);

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);

            return true;
        }
        catch (DbUpdateException exception)
            when (IsUniqueConstraintViolation(exception))
        {
            dbContext.Entry(cartItem).State = EntityState.Detached;

            return false;
        }
    }

    public async Task<bool> DeleteItemAsync(
        int cartId,
        int itemId,
        CancellationToken cancellationToken)
    {
        var affectedRows = await dbContext.CartItems
            .Where(x =>
                x.Id == itemId &&
                x.CartId == cartId)
            .ExecuteDeleteAsync(cancellationToken);

        return affectedRows == 1;
    }

    public async Task DeleteAllItemsAsync(
        int cartId,
        CancellationToken cancellationToken)
    {
        await dbContext.CartItems
            .Where(x => x.CartId == cartId)
            .ExecuteDeleteAsync(cancellationToken);
    }
    public void Add(Cart cart)
    {
        dbContext.Carts.Add(cart);
    }

    private static bool IsUniqueConstraintViolation(
        DbUpdateException exception)
    {
        return exception.InnerException is SqlException sqlException &&
               (sqlException.Number == 2601 ||
                sqlException.Number == 2627);
    }
}
