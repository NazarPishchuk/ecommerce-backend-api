using ECommerce.Application.Results;

namespace ECommerce.Application.Common;

/// <summary>
/// A validated page of a list. Only <see cref="Create"/> makes one, so
/// <see cref="Skip"/> always fits in an <see cref="int"/>.
/// </summary>
public sealed record PageRequest
{
    public const int DefaultPage = 1;
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    private PageRequest(int page, int pageSize)
    {
        Page = page;
        PageSize = pageSize;
    }

    public int Page { get; }

    public int PageSize { get; }

    public int Skip => (Page - 1) * PageSize;

    /// <summary>
    /// Page and size as requested, defaults where missing. Fails with a
    /// validation error if the page is below 1, the size is outside
    /// 1..<see cref="MaxPageSize"/>, or the offset does not fit in an
    /// <see cref="int"/>.
    /// </summary>
    public static Result<PageRequest> Create(int? page, int? pageSize)
    {
        var requestedPage = page ?? DefaultPage;
        var requestedPageSize = pageSize ?? DefaultPageSize;

        if (requestedPage < 1)
        {
            return Result<PageRequest>.Failure(new Error(
                "Pagination.InvalidPage",
                ErrorType.Validation,
                "Page must be 1 or greater."));
        }

        if (requestedPageSize is < 1 or > MaxPageSize)
        {
            return Result<PageRequest>.Failure(new Error(
                "Pagination.InvalidPageSize",
                ErrorType.Validation,
                $"Page size must be between 1 and {MaxPageSize}."));
        }

        if ((long)(requestedPage - 1) * requestedPageSize > int.MaxValue)
        {
            return Result<PageRequest>.Failure(new Error(
                "Pagination.OffsetTooLarge",
                ErrorType.Validation,
                "Page is too large for this page size."));
        }

        return Result<PageRequest>.Success(
            new PageRequest(requestedPage, requestedPageSize));
    }
}
