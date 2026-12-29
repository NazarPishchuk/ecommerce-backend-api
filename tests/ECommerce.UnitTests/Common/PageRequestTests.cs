using ECommerce.Application.Common;
using ECommerce.Application.Results;

namespace ECommerce.UnitTests.Common;

public sealed class PageRequestTests
{
    [Theory]
    [InlineData(null, null, 1, 20, 0)]
    [InlineData(1, 1, 1, 1, 0)]
    [InlineData(3, 100, 3, 100, 200)]
    [InlineData(int.MaxValue, 1, int.MaxValue, 1, int.MaxValue - 1)]
    [InlineData(21_474_837, 100, 21_474_837, 100, 2_147_483_600)]
    public void ValidPage_IsAccepted_WithDefaultsForMissingValues(
        int? page,
        int? pageSize,
        int expectedPage,
        int expectedPageSize,
        int expectedSkip)
    {
        var result = PageRequest.Create(page, pageSize);

        Assert.True(result.IsSuccess);
        Assert.Equal(expectedPage, result.Value!.Page);
        Assert.Equal(expectedPageSize, result.Value.PageSize);
        Assert.Equal(expectedSkip, result.Value.Skip);
    }

    [Theory]
    [InlineData(0, null, "Pagination.InvalidPage")]
    [InlineData(-1, null, "Pagination.InvalidPage")]
    [InlineData(int.MinValue, 100, "Pagination.InvalidPage")]
    [InlineData(null, 0, "Pagination.InvalidPageSize")]
    [InlineData(null, -1, "Pagination.InvalidPageSize")]
    [InlineData(null, 101, "Pagination.InvalidPageSize")]
    public void PageOrSizeOutOfRange_IsAValidationError(int? page, int? pageSize, string code)
    {
        AssertValidationError(PageRequest.Create(page, pageSize), code);
    }

    [Theory]
    [InlineData(21_474_838, 100)]
    [InlineData(int.MaxValue, 100)]
    [InlineData(int.MaxValue, 2)]
    public void OffsetBeyondIntRange_IsAValidationError(int page, int pageSize)
    {
        AssertValidationError(PageRequest.Create(page, pageSize), "Pagination.OffsetTooLarge");
    }

    [Theory]
    [InlineData(0, 20, 0)]
    [InlineData(1, 20, 1)]
    [InlineData(40, 20, 2)]
    [InlineData(41, 20, 3)]
    [InlineData(int.MaxValue, 100, 21_474_837)]
    [InlineData(int.MaxValue, 1, int.MaxValue)]
    public void TotalPages_RoundsUp(int totalCount, int pageSize, int expected)
    {
        Assert.Equal(expected, new PagedResult<int>([], 1, pageSize, totalCount).TotalPages);
    }

    private static void AssertValidationError(Result<PageRequest> result, string code)
    {
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorType.Validation, result.Error!.Type);
        Assert.Equal(code, result.Error.Code);
    }
}
