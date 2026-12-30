using AutoMapper;
using ECommerce.Application.DTOs.Products;
using ECommerce.Domain.Entities;
using ECommerce.Domain.Enums;

namespace ECommerce.Application.Mapping;

public class ProductMappingProfile : Profile
{
    public ProductMappingProfile()
    {
        CreateMap<Product, GetProductDto>()
            .ForMember(
                dest => dest.CategoryName,
                opt => opt.MapFrom(src => src.Category.Name))
            .ForMember(
                dest => dest.StoreName,
                opt => opt.MapFrom(src => src.SellerProfile!.StoreName))
            .ForMember(
                dest => dest.StockStatus,
                opt => opt.MapFrom(src =>
                    src.Quantity == 0
                        ? StockStatus.OutOfStock
                        : src.Quantity <= 5
                            ? StockStatus.LowStock
                            : StockStatus.InStock));

        CreateMap<Product, GetProductListDto>() 
            .ForMember(
                dest => dest.CategoryName,
                opt => opt.MapFrom(src => src.Category.Name))
            .ForMember(
                dest => dest.StoreName,
                opt => opt.MapFrom(src => src.SellerProfile!.StoreName))
            .ForMember(
                dest => dest.StockStatus,
                opt => opt.MapFrom(src =>
                    src.Quantity == 0
                        ? StockStatus.OutOfStock
                        : src.Quantity <= 5
                            ? StockStatus.LowStock
                            : StockStatus.InStock));

        CreateMap<Product, GetSellerProductDto>()
            .ForMember(
                dest => dest.CategoryName,
                opt => opt.MapFrom(src => src.Category.Name))
            .ForMember(
                dest => dest.StockStatus,
                opt => opt.MapFrom(src =>
                    src.Quantity == 0
                        ? StockStatus.OutOfStock
                        : src.Quantity <= 5
                            ? StockStatus.LowStock
                            : StockStatus.InStock));

        // Set by the query (see ProductRepository): the ban is stored on the
        // user, which the product does not reference.
        IQueryable<string> bannedUserIds = null!;

        CreateMap<Product, GetAdminProductListDto>()
            .ForMember(
                dest => dest.CategoryName,
                opt => opt.MapFrom(src => src.Category.Name))
            .ForMember(
                dest => dest.StoreName,
                opt => opt.MapFrom(src => src.SellerProfile!.StoreName))
            .ForMember(
                dest => dest.IsSellerBanned,
                opt => opt.MapFrom(src =>
                    src.SellerProfile != null &&
                    bannedUserIds.Contains(src.SellerProfile.UserId)))
            .ForMember(
                dest => dest.StockStatus,
                opt => opt.MapFrom(src =>
                    src.Quantity == 0
                        ? StockStatus.OutOfStock
                        : src.Quantity <= 5
                            ? StockStatus.LowStock
                            : StockStatus.InStock));

        CreateMap<Product, GetAdminProductDto>()
            .IncludeBase<Product, GetAdminProductListDto>();

        // The image has its own endpoints; an update keeps the stored path.
        CreateMap<CreateProductDto, Product>()
            .ForMember(dest => dest.ImageUrl, opt => opt.Ignore())
            .ForMember(dest => dest.SeedKey, opt => opt.Ignore());

        // Stock changes only through atomic updates, never through an edit.
        CreateMap<UpdateProductDto, Product>()
            .ForMember(dest => dest.ImageUrl, opt => opt.Ignore())
            .ForMember(dest => dest.SeedKey, opt => opt.Ignore())
            .ForMember(dest => dest.Quantity, opt => opt.Ignore());
    }
}