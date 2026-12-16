namespace ECommerce.PaymentService.Providers;

/// <summary>
/// The provider answered, but the answer cannot be trusted: it does not
/// match the request, is incomplete, or reveals a configuration problem
/// (rejected API key, refund id held with other parameters). Unlike a
/// transport failure this needs attention; the outcome stays unknown.
/// </summary>
public sealed class PaymentProviderProtocolException(string message)
    : Exception(message);
