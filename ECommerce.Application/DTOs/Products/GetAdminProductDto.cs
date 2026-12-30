namespace ECommerce.Application.DTOs.Products;

public class GetAdminProductDto : GetAdminProductListDto
{
    public string Description { get; set; } = null!;
}
