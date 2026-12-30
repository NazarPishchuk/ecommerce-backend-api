using System.ComponentModel.DataAnnotations;

namespace ECommerce.Application.DTOs.Products;

public class AdjustProductStockDto
{
    /// <summary>Units to add to (positive) or remove from (negative) the available stock.</summary>
    [Range(-int.MaxValue, int.MaxValue)]
    [DeniedValues(0, ErrorMessage = "The field {0} is required and must not be 0.")]
    public int Adjustment { get; set; }
}
