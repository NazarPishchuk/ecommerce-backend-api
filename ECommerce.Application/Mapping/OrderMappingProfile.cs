using AutoMapper;
using ECommerce.Application.DTOs.Orders.Admin;
using ECommerce.Application.DTOs.Orders.Customer;
using ECommerce.Application.DTOs.Orders.Seller;
using ECommerce.Domain.Entities;

namespace ECommerce.Application.Mapping;

public class OrderMappingProfile : Profile
{
    public OrderMappingProfile()
    {
        CreateMap<Order, GetOrderListDto>();

        CreateMap<Order, GetOrderDto>();

        CreateMap<SellerOrder, GetSellerOrderDto>();

        // The image is the product's current one; queries must load the product.
        CreateMap<OrderItem, GetOrderItemDto>()
            .ForMember(
                dest => dest.ImageUrl,
                opt => opt.MapFrom(src => src.Product.ImageUrl));

        CreateMap<SellerOrder, GetSellerOrderListDto>()
            .ForMember(
                dest => dest.TotalAmount,
                opt => opt.MapFrom(src =>
                    src.OrderItems.Sum(x => x.UnitPrice * x.Quantity)))
            .ForMember(
                dest => dest.CreatedAt,
                opt => opt.MapFrom(src => src.Order.CreatedAt));

        CreateMap<SellerOrder, GetSellerOrderDetailsDto>()
            .ForMember(
                dest => dest.TotalAmount,
                opt => opt.MapFrom(src =>
                    src.OrderItems.Sum(x => x.UnitPrice * x.Quantity)))
            .ForMember(
                dest => dest.CreatedAt,
                opt => opt.MapFrom(src => src.Order.CreatedAt));

        // The order service adds the customer (see IAdminUserDataReader).
        CreateMap<Order, GetAdminOrderListDto>()
            .ForMember(dest => dest.CustomerEmail, opt => opt.Ignore())
            .ForMember(dest => dest.CustomerFirstName, opt => opt.Ignore())
            .ForMember(dest => dest.CustomerLastName, opt => opt.Ignore());

        CreateMap<Order, GetAdminOrderDto>()
            .ForMember(dest => dest.CustomerEmail, opt => opt.Ignore())
            .ForMember(dest => dest.CustomerFirstName, opt => opt.Ignore())
            .ForMember(dest => dest.CustomerLastName, opt => opt.Ignore());
    }
}