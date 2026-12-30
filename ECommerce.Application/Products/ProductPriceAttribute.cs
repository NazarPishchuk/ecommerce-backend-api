using System.ComponentModel.DataAnnotations;
using System.Globalization;

namespace ECommerce.Application.Products;

/// <summary>
/// A price the Price column (decimal(18,2)) stores exactly: from 0.01 to
/// <see cref="ProductCatalogFilter.MaxStoredPrice"/>, without a third
/// significant decimal. Compared as decimal, never as double.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ProductPriceAttribute : RangeAttribute
{
    public ProductPriceAttribute()
        : base(
            typeof(decimal),
            "0.01",
            ProductCatalogFilter.MaxStoredPrice.ToString(CultureInfo.InvariantCulture))
    {
        ParseLimitsInInvariantCulture = true;
        ErrorMessage = "The field {0} must be between {1} and {2} with at most two decimal places.";
    }

    public override bool IsValid(object? value) =>
        base.IsValid(value) &&
        (value is not decimal price || decimal.Round(price, 2) == price);
}
