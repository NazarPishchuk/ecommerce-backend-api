
namespace ECommerce.Application.Results;

public enum ErrorType
{
    Validation,
    NotFound,
    Conflict,
    Unauthorized,
    Forbidden,
    Failure,
    PayloadTooLarge,

    /// <summary>
    /// A dependency did not answer or its answer is unknown; the operation
    /// may be retried.
    /// </summary>
    Unavailable
}
