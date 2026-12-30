using System.Reflection;
using ECommerce.Application.Interfaces;

namespace ECommerce.IntegrationTests.Infrastructure;

/// <summary>
/// The real repository; runs an action once, after the first call of the
/// named method has completed and before its caller continues.
/// </summary>
public class CartRepositoryHook : DispatchProxy
{
    private static readonly MethodInfo RunAfterMethod = typeof(CartRepositoryHook)
        .GetMethod(nameof(RunAfterAsync), BindingFlags.NonPublic | BindingFlags.Static)!;

    private ICartRepository _inner = null!;
    private string _methodName = null!;
    private Func<Task>? _action;

    public static ICartRepository Wrap(
        ICartRepository inner,
        string methodName,
        Func<Task> action)
    {
        var proxy = Create<ICartRepository, CartRepositoryHook>();
        var hook = (CartRepositoryHook)(object)proxy;
        hook._inner = inner;
        hook._methodName = methodName;
        hook._action = action;
        return proxy;
    }

    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        var result = method!.Invoke(_inner, args);

        return method.Name == _methodName &&
               Interlocked.Exchange(ref _action, null) is { } action
            ? RunAfterMethod
                .MakeGenericMethod(method.ReturnType.GenericTypeArguments[0])
                .Invoke(null, [result, action])
            : result;
    }

    private static async Task<T> RunAfterAsync<T>(Task<T> call, Func<Task> action)
    {
        var value = await call;
        await action();
        return value;
    }
}
