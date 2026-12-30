using System.Reflection;

namespace ECommerce.IntegrationTests.Infrastructure;

/// <summary>Answers the named methods with fixed results; any other call fails.</summary>
public class ServiceStub : DispatchProxy
{
    private Dictionary<string, object> _results = [];

    public static T Create<T>(params (string Method, object Result)[] results) where T : class
    {
        var service = Create<T, ServiceStub>();
        ((ServiceStub)(object)service)._results = results.ToDictionary(item => item.Method, item => item.Result);
        return service;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args) => _results[method!.Name];
}
