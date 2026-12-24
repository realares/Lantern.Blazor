using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;
using Photino.NET;

namespace Photino.Blazor;

internal sealed partial class PhotinoWebViewManager : WebViewManager
{
    private readonly PhotinoWindow _window;
    private readonly PhotinoPageServiceProvider _pageServices;
    private readonly PhotinoBlazorDispatcher _dispatcher;
    private readonly ILogger _logger;
    private readonly Channel<string> _outgoingMessages;
    private readonly Task _outgoingMessagesTask;
    private readonly CancellationTokenSource _cts = new();
    private readonly CancellationToken _cancellationToken;
    private int _messagePumpsStopped;
    private Exception? _lastUnhandledException;

    private static readonly TimeSpan s_rendererDisposeTimeout = TimeSpan.FromSeconds(5);

    internal const string BlazorAppScheme = "app";

    internal static readonly Uri AppBaseUri = new ($"{BlazorAppScheme}://localhost/");

    internal PhotinoWebViewManager(
        PhotinoWindow window,
        IServiceProvider provider,
        PhotinoBlazorDispatcher dispatcher,
        IFileProvider fileProvider,
        JSComponentConfigurationStore jsComponents,
        IOptions<PhotinoBlazorOptions> options,
        ILogger logger)
        : this(window, new PhotinoPageServiceProvider(provider), dispatcher, fileProvider, jsComponents, options, logger)
    {
    }

    private PhotinoWebViewManager(
        PhotinoWindow window,
        PhotinoPageServiceProvider pageServices,
        PhotinoBlazorDispatcher dispatcher,
        IFileProvider fileProvider,
        JSComponentConfigurationStore jsComponents,
        IOptions<PhotinoBlazorOptions> options,
        ILogger logger)
        : base(pageServices, dispatcher, options.Value.AppBaseUri, fileProvider, jsComponents, options.Value.HostPage)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(logger);

        _window = window;
        _pageServices = pageServices;
        _logger = logger;
        _dispatcher = dispatcher;
        _dispatcher.UnhandledExceptionHandler = LogUnhandledException;
        AppOriginUri = options.Value.AppBaseUri;

        _outgoingMessages = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

        _window.WebMessageReceived += WebMessageReceived;
        _window.Closed += WindowClosed;

        _cancellationToken = _cts.Token;

        _outgoingMessagesTask = Task.Run(() => ProcessOutgoingMessagesAsync(_cancellationToken), _cancellationToken);
    }

    internal Uri AppOriginUri { get; }

    private bool AreMessagePumpsStopped => Volatile.Read(ref _messagePumpsStopped) != 0;

    // isResourceRequest: the request comes from code (e.g. HttpClient); it is never answered with the
    // host page, and missing files return null instead of the not-found body served to the WebView.
    internal Stream? HandleWebRequestCore(string url, bool isResourceRequest, out string? contentType)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            contentType = null;
            return null;
        }

        // WebView requests do not tell whether they are navigations, so guess: paths without a
        // file extension are treated as client-side routes and fall back to the host page.
        var localPath = uri.LocalPath;
        var allowFallbackOnHostPage = !isResourceRequest && localPath.LastIndexOf('.') <= localPath.LastIndexOf('/');

        // Remove query and fragment before attempting to retrieve the file.
        // For example:
        //   app://localhost/_content/Blazorise/button.js?v=1.0.7.0
        //   app://localhost/index.html#/settings
        url = uri.GetLeftPart(UriPartial.Path);

        if (url.StartsWith(AppOriginUri.ToString(), StringComparison.Ordinal)
            && TryGetResponseContent(url, allowFallbackOnHostPage, out var statusCode, out _,
                out var content, out var headers))
        {
            if (isResourceRequest && statusCode != 200)
            {
                content.Dispose();
                contentType = null;
                return null;
            }

            headers.TryGetValue("Content-Type", out contentType);
            return content;
        }

        contentType = null;
        return null;
    }

    protected override void NavigateCore(Uri absoluteUri)
    {
        _window.Load(absoluteUri);
    }

    protected override void SendMessage(string message)
    {
        // Blazor sends this message to show an unhandled exception in the page and rethrows the exception right
        // afterwards. Only the rethrown exception carries the type and inner exceptions needed for the log.
        var isUnhandledException = IsBlazorUnhandledExceptionNotification(message);
        if (isUnhandledException)
            _dispatcher.ExpectUnhandledException();

        if (!AreMessagePumpsStopped && !_window.IsClosed && _outgoingMessages.Writer.TryWrite(message))
            return;

        // Throwing here would replace the original exception, for example one from a component's DisposeAsync,
        // with a JSDisconnectedException that is ignored during shutdown.
        if (isUnhandledException)
            return;

        ThrowWebViewMessagePumpStopped();
    }

    private void WebMessageReceived(object? sender, WebMessageReceivedEventArgs e)
    {
        if (AreMessagePumpsStopped)
            return;

        // Hand the message to Blazor right here instead of through a queue and a thread-pool thread.
        // MessageReceived dispatches through the Blazor dispatcher: on the dispatcher thread an idle
        // synchronization context runs the work inline, and a busy one queues it in arrival order.
        // A queue in between cost two thread switches per message and blocked a pool thread while
        // it marshalled the work back to the dispatcher thread.
        try
        {
            // The native layer provides the top-level WebView URI for the message.
            // This is used as the message source for Blazor WebView dispatching.
            MessageReceived(e.Uri, e.Message);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error processing a message from the WebView.");
        }
    }

    private void WindowClosed(object? sender, EventArgs e)
    {
        StopAcceptingMessages();
    }

    private async Task ProcessOutgoingMessagesAsync(CancellationToken cancellationToken)
    {
        var reader = _outgoingMessages.Reader;

        try
        {
            while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (reader.TryRead(out var message))
                {
                    if (AreMessagePumpsStopped)
                        return;

                    try
                    {
                        await _window.SendWebMessageAsync(message, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (InvalidOperationException) when (AreMessagePumpsStopped || _window.IsClosed)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error sending a message to the WebView.");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void StopAcceptingMessages()
    {
        if (Interlocked.Exchange(ref _messagePumpsStopped, 1) != 0)
            return;

        _window.WebMessageReceived -= WebMessageReceived;
        _window.Closed -= WindowClosed;

        // Stop accepting new messages and wake the message pump.
        _outgoingMessages.Writer.TryComplete();

        // Cancel after completion to keep pump shutdown orderly.
        try
        {
            _cts.Cancel();
        }
        catch
        {
            // ignored
        }
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        ExceptionDispatchInfo? disposeException = null;

        StopAcceptingMessages();

        try
        {
            await DisposeBaseAsyncWithTimeout().ConfigureAwait(false);
        }
        catch (Exception ex) when (IsExpectedWebViewShutdownException(ex))
        {
            // Expected during shutdown after the WebView transport has been closed.
        }
        catch (Exception ex)
        {
            disposeException = ExceptionDispatchInfo.Capture(ex);
        }

        try
        {
            await _outgoingMessagesTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stopping the message pump.");
        }
        finally
        {
            _cts.Dispose();
        }

        disposeException?.Throw();
    }

    private async Task DisposeBaseAsyncWithTimeout()
    {
        var disposeTask = DisposePageAsync();

        using var timeoutCts = new CancellationTokenSource();
        var timeoutTask = Task.Delay(s_rendererDisposeTimeout, timeoutCts.Token);

        if (await Task.WhenAny(disposeTask, timeoutTask).ConfigureAwait(false) == disposeTask)
        {
            await timeoutCts.CancelAsync().ConfigureAwait(false);
            await disposeTask.ConfigureAwait(false);
            return;
        }

        _logger.LogWarning("Timed out while disposing the Blazor renderer after {Timeout}.", s_rendererDisposeTimeout);

        _ = disposeTask.ContinueWith(
            task =>
            {
                if (task.Exception?.InnerException is { } ex && !IsLogged(ex) && !IsExpectedWebViewShutdownException(ex))
                    _logger.LogError(ex, "Error disposing the Blazor renderer after the timeout.");
            },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
    }

    // Disposes the renderer with its components and then the services of the attached page.
    private async Task DisposePageAsync()
    {
        try
        {
            await base.DisposeAsyncCore().ConfigureAwait(false);
        }
        catch
        {
            // An exception from a component leaves the base class before it disposes the page's service scope.
            try
            {
                await _pageServices.DisposePageScopeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error disposing the services of the page.");
            }

            throw;
        }
    }

    // Blazor itself only reports an unhandled exception to the page, which then stops responding, and rethrows it
    // into a task that nobody observes.
    private void LogUnhandledException(Exception exception)
    {
        if ((AreMessagePumpsStopped || _window.IsClosed) && IsExpectedWebViewShutdownException(exception))
            return;

        // Blazor reports an exception a second time when it also escapes the handler of the WebView message.
        if (ReferenceEquals(Interlocked.Exchange(ref _lastUnhandledException, exception), exception))
            return;

        _logger.LogError(exception, "Unhandled exception in a Blazor component.");
    }

    // Whether the exception was already logged as an unhandled exception.
    internal bool IsLogged(Exception exception)
    {
        return ReferenceEquals(Volatile.Read(ref _lastUnhandledException), exception);
    }

    private static bool IsBlazorUnhandledExceptionNotification(string message)
    {
        //Microsoft.AspNetCore.Components.WebView.IpcCommon.Serialize(string messageType, object[] args)
        return message.StartsWith("__bwv:[\"NotifyUnhandledException\",", StringComparison.Ordinal);
    }

    private bool IsExpectedWebViewShutdownException(Exception exception)
    {
        // Raised by SendMessage once the transport is closed.
        if (exception is JSDisconnectedException)
            return true;

        if (exception is OperationCanceledException canceledException)
            return canceledException.CancellationToken == _cancellationToken;

        if (exception is AggregateException aggregateException)
        {
            if (aggregateException.InnerExceptions.Count == 0)
                return false;

            foreach (var innerException in aggregateException.InnerExceptions)
            {
                if (!IsExpectedWebViewShutdownException(innerException))
                    return false;
            }

            return true;
        }

        return false;
    }
}