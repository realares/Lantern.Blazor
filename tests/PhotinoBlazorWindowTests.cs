using System.Net;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebView;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Photino.Blazor;

namespace Lantern.Blazor.Tests;

[TestClass]
[DoNotParallelize]
public sealed class PhotinoBlazorWindowTests
{
    private const string HostPageContent = "<html><body><app></app></body></html>";
    private const string DataContent = "{\"value\":42}";

    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(5);

    // PhotinoApp allows only one application per process, so this class builds the only one and shares it.
    private static PhotinoBlazorAppBuilder s_builder = null!;
    private static PhotinoBlazorApp s_app = null!;
    private static string s_webRoot = null!;
    private static readonly CapturingLoggerProvider s_log = new();

    [ClassInitialize]
    public static void ClassInitialize(TestContext context)
    {
        s_webRoot = Directory.CreateTempSubdirectory("lantern-blazor-tests-").FullName;
        File.WriteAllText(Path.Combine(s_webRoot, "index.html"), HostPageContent);
        File.WriteAllText(Path.Combine(s_webRoot, "data.json"), DataContent);

        s_builder = PhotinoBlazorApp.CreateBuilder(useDefaults: false);
        s_builder.UseFileProvider(_ => new PhysicalFileProvider(s_webRoot));
        _ = context;
        s_builder.Services.AddScoped<PageService>();
        s_builder.Logging.AddProvider(s_log);
        s_builder.RootComponents.Add<TestComponent>("app");
        s_builder.RootComponents.RegisterForJavaScript<TestComponent>("test-component");
        s_builder.ConfigureBeforeDispose(app =>
        {
            Interlocked.Increment(ref s_beforeDisposeCount);
            using var content = app.MainBlazorWindow.HandleWebRequest("app://localhost/data.json", out _);
            s_beforeDisposeSawLiveWindow = content is not null;
        });

        s_app = s_builder.Build();
    }

    private static int s_beforeDisposeCount;
    private static bool s_beforeDisposeSawLiveWindow;

    [ClassCleanup]
    public static async Task ClassCleanup()
    {
        var mainWindow = s_app.MainBlazorWindow;

        await s_app.DisposeAsync().AsTask().WaitAsync(s_timeout);
        Directory.Delete(s_webRoot, recursive: true);

        // DisposeAsync runs the callbacks once, while windows are still alive, and then disposes the windows.
        Assert.AreEqual(1, s_beforeDisposeCount);
        Assert.IsTrue(s_beforeDisposeSawLiveWindow);
        Assert.IsNull(mainWindow.HandleWebRequest("app://localhost/data.json", out _));
    }

    [TestMethod]
    public async Task DisposeAsyncCore_ReturnsSameTaskToConcurrentCallers()
    {
        var window = s_app.CreateWindow<TestComponent>("app");

        var first = window.DisposeAsyncCore();
        var second = window.DisposeAsyncCore();

        Assert.AreSame(first, second);
        await first.WaitAsync(s_timeout);
        Assert.IsNull(window.HandleWebRequest("app://localhost/data.json", out _));
    }

    [TestMethod]
    public void Start_DoesNotInitializeNativeWindow()
    {
        s_app.MainBlazorWindow.Start();

        // PhotinoApplication.Run must be able to create the native window itself (on an STA thread on Windows).
        Assert.IsFalse(s_app.MainWindow.IsInitialized);
    }

    [TestMethod]
    public void Build_MainWindowUsesBuilderJSComponents()
    {
        Assert.AreSame(s_builder.RootComponents.JSComponents, s_app.MainBlazorWindow.RootComponents.JSComponents);
    }

    [TestMethod]
    public void CreateWindow_UsesOwnJSComponents()
    {
        var window = s_app.CreateWindow<TestComponent>("app");

        Assert.AreNotSame(s_app.MainBlazorWindow.RootComponents.JSComponents, window.RootComponents.JSComponents);
    }

    [TestMethod]
    public void NavigationStarting_OnlySkipsUrlLoadingForStartUri()
    {
        var window = s_app.CreateWindow<TestComponent>("app");
        var raised = new List<Uri>();
        window.UrlLoading += (_, e) =>
        {
            raised.Add(e.Url);
            e.UrlLoadingStrategy = UrlLoadingStrategy.CancelLoad;
        };

        window.Start();

        // An unrelated navigation before the start navigation must still go through the policy.
        Assert.IsTrue(RaiseNavigationStarting(window, "https://example.com/"));
        Assert.IsFalse(RaiseNavigationStarting(window, "app://localhost/"));
        Assert.IsTrue(RaiseNavigationStarting(window, "app://localhost/"));

        CollectionAssert.AreEqual(
            new[] { new Uri("https://example.com/"), new Uri("app://localhost/") },
            raised);
    }

    // PhotinoWindow raises NavigationStarting from an internal method that the native layer calls.
    // Returns whether the navigation was canceled.
    private static bool RaiseNavigationStarting(PhotinoBlazorWindow window, string uri)
    {
        var method = typeof(Photino.NET.PhotinoWindow).GetMethod(
            "OnNavigationStarting",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            [typeof(string)]);

        Assert.IsNotNull(method, "PhotinoWindow.OnNavigationStarting(string) was not found.");
        return Convert.ToInt32(method.Invoke(window.Window, [uri])) != 0;
    }

    [TestMethod]
    public async Task SendMessage_AfterWindowDisposed_ThrowsJSDisconnectedException()
    {
        var window = s_app.CreateWindow<TestComponent>("app");
        await window.DisposeAsyncCore().WaitAsync(s_timeout);

        // SendMessage is the protected transport hook that Blazor's JS interop and renderer call.
        var sendMessage = typeof(PhotinoWebViewManager).GetMethod(
            "SendMessage",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            [typeof(string)]);
        Assert.IsNotNull(sendMessage);

        var exception = Assert.ThrowsExactly<System.Reflection.TargetInvocationException>(
            () => sendMessage.Invoke(window.WebViewManager, ["__bwv:[]"]));

        Assert.IsInstanceOfType<Microsoft.JSInterop.JSDisconnectedException>(exception.InnerException);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisposeAsyncCore_ComponentDisposeThrows_ReportsExceptionAndDisposesPageServices(bool throwAfterYield)
    {
        var failure = new IOException("component failure");
        var (window, pageService) = StartWithAttachedPage(_ => throwAfterYield ? ThrowAfterYieldAsync(failure) : throw failure);

        var exception = await Assert.ThrowsExactlyAsync<IOException>(
            () => window.DisposeAsyncCore().WaitAsync(s_timeout));

        Assert.AreSame(failure, exception);
        Assert.AreEqual(1, pageService.DisposeCount);
        Assert.AreEqual(1, s_log.CountErrors(failure));
    }

    [TestMethod]
    public async Task DisposeAsyncCore_ComponentAndPageServiceThrow_ReportsComponentException()
    {
        var failure = new IOException("component failure");
        var (window, pageService) = StartWithAttachedPage(_ => ThrowAfterYieldAsync(failure));
        pageService.DisposeException = new InvalidOperationException("service failure");

        var exception = await Assert.ThrowsExactlyAsync<IOException>(
            () => window.DisposeAsyncCore().WaitAsync(s_timeout));

        Assert.AreSame(failure, exception);
        Assert.AreEqual(1, pageService.DisposeCount);
        Assert.AreEqual(1, s_log.CountErrors(failure));
        Assert.AreEqual(1, s_log.CountErrors(pageService.DisposeException));
    }

    [TestMethod]
    public async Task DisposeAsyncCore_PageServiceThrows_LogsExceptionOnce()
    {
        var (window, pageService) = StartWithAttachedPage(_ => ValueTask.CompletedTask);
        var failure = pageService.DisposeException = new InvalidOperationException("service failure");

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => window.DisposeAsyncCore().WaitAsync(s_timeout));

        Assert.AreEqual(1, s_log.CountErrors(failure));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnhandledComponentException_IsLoggedOnce(bool asyncVoid)
    {
        var failure = new IOException("component failure", new InvalidOperationException("inner failure"));
        var (window, _) = StartWithAttachedPage(
            _ => ValueTask.CompletedTask,
            onInitialized: () => asyncVoid ? ThrowAsyncVoid(failure) : ThrowAfterYieldAsync(failure).AsTask());

        await s_log.WaitForErrorAsync(failure).WaitAsync(s_timeout);
        await window.DisposeAsyncCore().WaitAsync(s_timeout);

        Assert.AreEqual(1, s_log.CountErrors(failure));

        static Task ThrowAsyncVoid(Exception exception)
        {
            Throw(exception);
            return Task.CompletedTask;
        }

        static async void Throw(Exception exception)
        {
            await Task.Yield();
            throw exception;
        }
    }

    [TestMethod]
    public async Task DispatcherInvokeAsync_ExceptionHandledByCaller_IsNotLogged()
    {
        var failure = new IOException("handled failure");
        var (window, _) = StartWithAttachedPage(_ => ValueTask.CompletedTask);

        var exception = await Assert.ThrowsExactlyAsync<IOException>(
            () => window.WebViewManager.Dispatcher.InvokeAsync(() => throw failure).WaitAsync(s_timeout));

        Assert.AreSame(failure, exception);
        Assert.AreEqual(0, s_log.CountErrors(failure));
        await window.DisposeAsyncCore().WaitAsync(s_timeout);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task DisposeAsyncCore_ComponentCallsJavaScript_GetsJSDisconnectedException(bool componentCatchesException)
    {
        Exception? interopException = null;
        var (window, pageService) = StartWithAttachedPage(async jsRuntime =>
        {
            await Task.Yield();

            try
            {
                await jsRuntime.InvokeVoidAsync("test");
            }
            catch (Exception ex)
            {
                interopException = ex;

                if (!componentCatchesException)
                    throw;
            }
        });

        // A closed WebView is expected during shutdown, so an uncaught JSDisconnectedException is not a failure.
        await window.DisposeAsyncCore().WaitAsync(s_timeout);

        Assert.IsInstanceOfType<JSDisconnectedException>(interopException);
        Assert.AreEqual(0, s_log.CountErrors(interopException));
        Assert.AreEqual(1, pageService.DisposeCount);
    }

    [TestMethod]
    public async Task DisposeAsyncCore_WithRunContext_DoesNotPostToRunContext()
    {
        var (window, pageService) = StartWithAttachedPage(async _ => await Task.Yield());

        // Stands in for the context PhotinoApplication.Run installs, which rejects posts once the message loop exited.
        var runContext = new CountingSynchronizationContext();
        var previous = SynchronizationContext.Current;
        Task disposeTask;
        SynchronizationContext.SetSynchronizationContext(runContext);

        try
        {
            disposeTask = window.DisposeAsyncCore();
            Assert.AreSame(runContext, SynchronizationContext.Current);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        await disposeTask.WaitAsync(s_timeout);

        Assert.AreEqual(0, runContext.PostCount);
        Assert.AreEqual(1, pageService.DisposeCount);
    }

    [TestMethod]
    public async Task Dispose_WhileRunning_ThrowsAndKeepsApplicationUsable()
    {
        // Running the message loop needs a real window, so only the flag set by Run is simulated.
        var isRunning = typeof(PhotinoBlazorApp).GetField(
            "_isRunning",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.IsNotNull(isRunning);
        isRunning.SetValue(s_app, 1);

        try
        {
            Assert.ThrowsExactly<InvalidOperationException>(s_app.Dispose);
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => s_app.DisposeAsync().AsTask());
        }
        finally
        {
            isRunning.SetValue(s_app, 0);
        }

        // Throws ObjectDisposedException if the rejected calls had started the disposal.
        Assert.IsNotNull(s_app.CreateWindow<TestComponent>("app"));
    }

    private static async ValueTask ThrowAfterYieldAsync(Exception exception)
    {
        await Task.Yield();
        throw exception;
    }

    // Starts a window and attaches a page like blazor.webview.js does once the host page has loaded, so the
    // component is rendered with services from the page's scope. onDispose runs as the component's DisposeAsync.
    private static (PhotinoBlazorWindow Window, PageService PageService) StartWithAttachedPage(
        Func<IJSRuntime, ValueTask> onDispose,
        Func<Task>? onInitialized = null)
    {
        PageService? pageService = null;
        var window = s_app.CreateWindow<DisposeCallbackComponent>("app", new Dictionary<string, object?>
        {
            [nameof(DisposeCallbackComponent.OnDispose)] = onDispose,
            [nameof(DisposeCallbackComponent.OnInitializing)] = onInitialized,
            [nameof(DisposeCallbackComponent.OnCreated)] = (Action<PageService>)(service => pageService = service)
        });
        window.Start();

        // MessageReceived is the protected transport hook for messages from the page.
        var messageReceived = typeof(WebViewManager).GetMethod(
            "MessageReceived",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            [typeof(Uri), typeof(string)]);
        Assert.IsNotNull(messageReceived);

        messageReceived.Invoke(window.WebViewManager,
        [
            new Uri("app://localhost/"),
            "__bwv:[\"AttachPage\",\"app://localhost/\",\"app://localhost/\"]"
        ]);

        Assert.IsNotNull(pageService, "The page was not attached.");
        return (window, pageService);
    }

    [TestMethod]
    public void Start_InvalidComponentDoesNotPreventRetry()
    {
        var window = s_app.CreateWindow<TestComponent>("app");
        var invalid = new RootComponent { Selector = "#invalid" };
        window.RootComponents.Add(invalid);

        Assert.ThrowsExactly<InvalidOperationException>(window.Start);

        window.RootComponents.Remove(invalid);
        window.Start();

        Assert.IsTrue(IsAttached(window, "app"));
    }

    [TestMethod]
    public void Start_ThrowsForDuplicateSelectors()
    {
        var window = s_app.CreateWindow<TestComponent>("app");
        window.RootComponents.Add<TestComponent>("app");

        var exception = Assert.ThrowsExactly<InvalidOperationException>(window.Start);

        StringAssert.Contains(exception.Message, "'app'");
    }

    [TestMethod]
    public void RootComponents_ChangesAfterStartAreAppliedToWindow()
    {
        var window = s_app.CreateWindow<TestComponent>("app");
        window.Start();

        window.RootComponents.Add<TestComponent>("#footer");
        Assert.IsTrue(IsAttached(window, "#footer"));

        window.RootComponents.RemoveAt(window.RootComponents.Count - 1);
        Assert.IsFalse(IsAttached(window, "#footer"));

        window.RootComponents.Clear();
        Assert.IsFalse(IsAttached(window, "app"));
    }

    [TestMethod]
    public void RootComponents_InvalidComponentAddedAfterStartThrows()
    {
        var window = s_app.CreateWindow<TestComponent>("app");
        window.Start();

        Assert.ThrowsExactly<InvalidOperationException>(() => window.RootComponents.Add(new RootComponent { Selector = "#x" }));
    }

    // WebViewManager rejects a second root component with the same selector, which reveals whether
    // the selector is currently attached. The probe component is removed again.
    private static bool IsAttached(PhotinoBlazorWindow window, string selector)
    {
        var manager = window.WebViewManager;

        try
        {
            manager.Dispatcher.InvokeAsync(() =>
                    manager.AddRootComponentAsync(typeof(TestComponent), selector, ParameterView.Empty))
                .GetAwaiter().GetResult();
        }
        catch (InvalidOperationException)
        {
            return true;
        }

        manager.Dispatcher.InvokeAsync(() => manager.RemoveRootComponentAsync(selector)).GetAwaiter().GetResult();
        return false;
    }

    [TestMethod]
    public void HandleWebRequest_ExtensionlessPathFallsBackToHostPage()
    {
        using var content = s_app.MainBlazorWindow.HandleWebRequest("app://localhost/settings", out var contentType);

        Assert.IsNotNull(content);
        Assert.AreEqual(HostPageContent, new StreamReader(content).ReadToEnd());
        StringAssert.StartsWith(contentType, "text/html");
    }

    [TestMethod]
    public async Task HttpClient_ReturnsStaticResource()
    {
        using var http = CreateHttpClient();

        using var response = await http.GetAsync("data.json").WaitAsync(s_timeout);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(DataContent, await response.Content.ReadAsStringAsync());
    }

    [TestMethod]
    [DataRow("api/items")]
    [DataRow("missing.json")]
    public async Task HttpClient_ReturnsNotFoundForMissingResource(string path)
    {
        using var http = CreateHttpClient();

        using var response = await http.GetAsync(path).WaitAsync(s_timeout);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task HttpClient_RejectsNonGetMethodsForApplicationResources()
    {
        using var http = CreateHttpClient();

        using var response = await http.PostAsync("data.json", new StringContent("{}")).WaitAsync(s_timeout);

        Assert.AreEqual(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    private static HttpClient CreateHttpClient()
    {
        return new HttpClient(new PhotinoHttpHandler(s_app.MainBlazorWindow))
        {
            BaseAddress = new Uri("app://localhost/")
        };
    }

    private sealed class TestComponent : ComponentBase;

    private sealed class DisposeCallbackComponent : ComponentBase, IAsyncDisposable
    {
        [Inject] public PageService PageService { get; set; } = null!;

        [Inject] public IJSRuntime JSRuntime { get; set; } = null!;

        [Parameter] public Func<IJSRuntime, ValueTask> OnDispose { get; set; } = null!;

        [Parameter] public Action<PageService> OnCreated { get; set; } = null!;

        [Parameter] public Func<Task>? OnInitializing { get; set; }

        protected override void OnInitialized() => OnCreated(PageService);

        protected override Task OnInitializedAsync() => OnInitializing?.Invoke() ?? Task.CompletedTask;

        public ValueTask DisposeAsync() => OnDispose(JSRuntime);
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider, ILogger
    {
        private readonly List<Exception> _errors = [];

        // Blazor wraps exceptions from asynchronous disposal in an AggregateException.
        public int CountErrors(Exception? exception)
        {
            lock (_errors)
                return _errors.Count(error => ReferenceEquals(error, exception) || ReferenceEquals(error.InnerException, exception));
        }

        public async Task WaitForErrorAsync(Exception exception)
        {
            while (CountErrors(exception) == 0)
                await Task.Delay(10);
        }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Error || exception is null)
                return;

            lock (_errors)
                _errors.Add(exception);
        }

        public ILogger CreateLogger(string categoryName) => this;

        public bool IsEnabled(LogLevel logLevel) => true;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Dispose()
        {
        }
    }

    private sealed class CountingSynchronizationContext : SynchronizationContext
    {
        private int _postCount;

        public int PostCount => Volatile.Read(ref _postCount);

        public override void Post(SendOrPostCallback d, object? state)
        {
            Interlocked.Increment(ref _postCount);
            base.Post(d, state);
        }
    }

    private sealed class PageService : IDisposable
    {
        public int DisposeCount { get; private set; }

        public Exception? DisposeException { get; set; }

        public void Dispose()
        {
            DisposeCount++;

            if (DisposeException is not null)
                throw DisposeException;
        }
    }
}
