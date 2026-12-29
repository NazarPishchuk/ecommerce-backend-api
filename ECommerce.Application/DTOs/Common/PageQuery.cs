namespace ECommerce.Application.DTOs.Common;

/// <summary>Paging query string of a list endpoint (validated by PageRequest).</summary>
public class PageQuery
{
    public int? Page { get; set; }
    public int? PageSize { get; set; }
}
