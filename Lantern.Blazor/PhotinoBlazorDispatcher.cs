using Microsoft.AspNetCore.Components;

namespace Photino.Blazor;

internal sealed class PhotinoBlazorDispatcher : Dispatcher
{
    private readonly PhotinoSynchronizationContext _context;

    // Accessed by work items only, which the synchronization context never runs concurrently.
    private bool _expectsUnhandledException;

    public PhotinoBlazorDispatcher(PhotinoSynchronizationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        _context = context;
        _context.UnhandledException += (_, e) =>
        {
            // For example an exception from an async void method.
            if (e.ExceptionObject is Exception exception)
                UnhandledExceptionHandler?.Invoke(exception);

            OnUnhandledException(e);
        };
    }

    // Receives exceptions that neither a component nor a caller handles.
    internal Action<Exception>? UnhandledExceptionHandler { get; set; }

    // Blazor reports an unhandled exception with two work items: the first one notifies the page, the second one
    // rethrows the exception. The first one calls this method, so the exception thrown next is the unhandled one.
    internal void ExpectUnhandledException()
    {
        _expectsUnhandledException = true;
    }

    public override bool CheckAccess() => SynchronizationContext.Current == _context;

    public override Task InvokeAsync(Action workItem)
    {
        if (CheckAccess())
        {
            RunWorkItem(workItem);
            return Task.CompletedTask;
        }

        return _context.InvokeAsync(() => RunWorkItem(workItem));
    }

    private void RunWorkItem(Action workItem)
    {
        try
        {
            workItem();
        }
        catch (Exception exception) when (ReportExpectedException(exception))
        {
            throw;
        }
    }

    // Used as an exception filter that never matches, so the exception reaches the caller unchanged.
    private bool ReportExpectedException(Exception exception)
    {
        if (_expectsUnhandledException)
        {
            _expectsUnhandledException = false;
            UnhandledExceptionHandler?.Invoke(exception);
        }

        return false;
    }

    public override Task InvokeAsync(Func<Task> workItem)
    {
        if (CheckAccess())
        {
            return workItem();
        }

        return _context.InvokeAsync(workItem);
    }

    public override Task<TResult> InvokeAsync<TResult>(Func<TResult> workItem)
    {
        if (CheckAccess())
        {
            return Task.FromResult(workItem());
        }

        return _context.InvokeAsync(workItem);
    }

    public override Task<TResult> InvokeAsync<TResult>(Func<Task<TResult>> workItem)
    {
        if (CheckAccess())
        {
            return workItem();
        }

        return _context.InvokeAsync(workItem);
    }
}