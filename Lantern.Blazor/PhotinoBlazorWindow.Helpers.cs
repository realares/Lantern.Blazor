using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Photino.Blazor;

partial class PhotinoBlazorWindow
{
    // Starts an asynchronous operation without the current synchronization context, so none of its awaits capture
    // it. The context is restored before this method returns.
    private static ValueTask InvokeWithoutSynchronizationContext(Func<ValueTask> action)
    {
        var context = System.Threading.SynchronizationContext.Current;
        if (context is null)
            return action();

        System.Threading.SynchronizationContext.SetSynchronizationContext(null);

        try
        {
            return action();
        }
        finally
        {
            System.Threading.SynchronizationContext.SetSynchronizationContext(context);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowRootComponentsNotConfigured()
    {
        throw new InvalidOperationException("At least one root component must be configured before starting the Blazor content.");
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ThrowDuplicateSelector(string selector)
    {
        throw new InvalidOperationException($"More than one root component uses the selector '{selector}'.");
    }
}