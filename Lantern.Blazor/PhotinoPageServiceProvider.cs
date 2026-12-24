using Microsoft.Extensions.DependencyInjection;

namespace Photino.Blazor;

// Service provider handed to WebViewManager, which uses it only to create one service scope per attached page.
// WebViewManager disposes that scope after the page's renderer, but skips it when disposing the renderer throws,
// and does not expose it. This provider remembers the scope so PhotinoWebViewManager can dispose it in that case.
internal sealed class PhotinoPageServiceProvider : IServiceProvider, IServiceScopeFactory
{
    private readonly IServiceProvider _services;
    private IServiceScope? _pageScope;

    public PhotinoPageServiceProvider(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    public object? GetService(Type serviceType)
    {
        return serviceType == typeof(IServiceScopeFactory) ? this : _services.GetService(serviceType);
    }

    public IServiceScope CreateScope()
    {
        // A new page is only attached after the previous page was disposed, so one scope is enough.
        var scope = _services.CreateScope();
        Volatile.Write(ref _pageScope, scope);
        return scope;
    }

    // Has no effect on a scope that WebViewManager already disposed.
    public ValueTask DisposePageScopeAsync()
    {
        var scope = Volatile.Read(ref _pageScope);

        if (scope is IAsyncDisposable asyncDisposable)
            return asyncDisposable.DisposeAsync();

        scope?.Dispose();
        return default;
    }
}
