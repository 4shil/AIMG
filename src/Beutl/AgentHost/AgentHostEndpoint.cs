using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Beutl.AgentToolkit;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Feedback;
using Beutl.AgentToolkit.Live;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tools;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.Services;
using Beutl.ViewModels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Reactive.Bindings;

namespace Beutl.AgentHost;

public sealed class AgentHostEndpoint : IAsyncDisposable
{
    internal const int DefaultPort = 59737;

    private static readonly TimeSpan s_shutdownTimeout = TimeSpan.FromSeconds(2);
    private static readonly ILogger s_logger = Log.CreateLogger<AgentHostEndpoint>();
    private readonly ProjectService _projectService;
    private readonly EditorService _editorService;
    private readonly AiAgentConfig _config;
    private readonly string? _feedbackTraceId;
    private readonly int _preferredPort;
    private readonly Func<CancellationToken, Task>? _beforeStart;
    private readonly Func<EndPoint, Socket>? _createBoundListenSocket;
    private readonly Func<string>? _tokenFactory;
    private readonly string _instanceId = Guid.NewGuid().ToString("N");
    private readonly AgentHostInstanceRegistry _instanceRegistry;
    private AgentHostInstanceRouter? _instanceRouter;
    private readonly ExtensionToolCatalog _extensionTools;
    private readonly AgentEditFollower _editFollower;
    private readonly object _lifecycleLock = new();
    private readonly CancellationTokenSource _startupCancellation = new();
    private bool _stopRequested;
    private WebApplication? _application;
    private Uri? _endpointUri;
    private Task? _startupTask;
    private Task? _stopTask;
    private AgentHostInstanceLease? _instanceRegistration;
    private long _toolsVersion;

    internal AgentHostEndpoint(ProjectService projectService, EditorService editorService,
        string? feedbackTraceId = null)
        : this(projectService, editorService,
            editorService.AppServices.GetRequiredService<GlobalConfiguration>().AiAgentConfig,
            feedbackTraceId: feedbackTraceId)
    {
    }

    internal AgentHostEndpoint(ProjectService projectService, EditorService editorService,
        AiAgentConfig config, string? tokenStoreDirectory = null, string? feedbackTraceId = null)
        : this(projectService, editorService, DefaultPort, "", config,
            tokenFactory: () => ResolveToken(config, tokenStoreDirectory), feedbackTraceId: feedbackTraceId)
    {
    }

    internal static string ResolveToken(AiAgentConfig config, string? tokenStoreDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        return LiveMcpTokenStore.GetOrCreate(
            tokenStoreDirectory ?? BeutlEnvironment.GetHomeDirectoryPath(), config.LiveMcpToken.Value);
    }

    internal AgentHostEndpoint(
        ProjectService projectService,
        EditorService editorService,
        int preferredPort,
        string token,
        Func<CancellationToken, Task>? beforeStart = null,
        string? registryDirectory = null,
        Func<EndPoint, Socket>? createBoundListenSocket = null,
        string? feedbackTraceId = null)
        : this(
            projectService,
            editorService,
            preferredPort,
            token,
            editorService.AppServices.GetRequiredService<GlobalConfiguration>().AiAgentConfig,
            beforeStart,
            registryDirectory,
            createBoundListenSocket: createBoundListenSocket,
            feedbackTraceId: feedbackTraceId)
    {
    }

    private AgentHostEndpoint(
        ProjectService projectService,
        EditorService editorService,
        int preferredPort,
        string token,
        AiAgentConfig config,
        Func<CancellationToken, Task>? beforeStart = null,
        string? registryDirectory = null,
        Func<string>? tokenFactory = null,
        Func<EndPoint, Socket>? createBoundListenSocket = null,
        string? feedbackTraceId = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (preferredPort is < 1 or > IPEndPoint.MaxPort)
        {
            throw new ArgumentOutOfRangeException(nameof(preferredPort));
        }

        if (string.IsNullOrWhiteSpace(token) && tokenFactory is null)
        {
            throw new ArgumentException("Token must not be empty.", nameof(token));
        }

        _projectService = projectService;
        _editorService = editorService;
        _config = config;
        _feedbackTraceId = feedbackTraceId;
        _preferredPort = preferredPort;
        _beforeStart = beforeStart;
        _createBoundListenSocket = createBoundListenSocket;
        _tokenFactory = tokenFactory;
        Token = token;
        // The same directory the live MCP broker reads, so an agent launched outside this process
        // discovers every editor of the profile.
        _instanceRegistry = new AgentHostInstanceRegistry(registryDirectory
            ?? AgentHostInstanceRegistry.GetDefaultDirectory(BeutlEnvironment.GetHomeDirectoryPath()));
        if (tokenFactory is null)
            _instanceRouter = CreateInstanceRouter(token);
        _extensionTools = new ExtensionToolCatalog(
            editorService.ExtensionProvider,
            new EditorExtensionToolRunner(
                editorService, new EditorContextServices(editorService, editorService.ExtensionProvider)),
            Log.CreateLogger<ExtensionToolCatalog>());
        _extensionTools.ToolsChanged += OnExtensionToolsChanged;
        _editFollower = new AgentEditFollower(editorService, config);
    }

    public string Token { get; private set; }

    public string InstanceId => _instanceId;

    // Correlates agent feedback with the launch's telemetry logs, both for the
    // in-app client and for the stdio server's environment.
    internal string? FeedbackTraceId => _feedbackTraceId;

    internal AgentTurnHistoryTracker TurnHistory { get; } = new();

    // Test seam: exports with these encoders instead of the registered ones.
    internal EncoderRegistration? Encoders { get; init; }

    internal IReadOnlyReactiveProperty<ImmutableArray<IRunningOutput>> RunningOutputs => _editorService.RunningOutputs;

    // The open editor that owns the history: a tab of the active project, a background one, or one of another loaded project.
    internal EditViewModel? FindEditor(HistoryManager history)
        => _editorService.TabItems.Concat(_editorService.InactiveTabItems).Select(tab => tab.Context.Value)
            .OfType<EditViewModel>().FirstOrDefault(editor => ReferenceEquals(editor.HistoryManager, history));

    private AgentHostInstanceRouter InstanceRouter => _instanceRouter
        ?? throw new InvalidOperationException("The live MCP credentials have not been initialized.");

    private AgentHostInstanceRouter CreateInstanceRouter(string token)
        => new(_instanceRegistry, _projectService, _editorService, token, _instanceId);

    public Uri? EndpointUri
    {
        get
        {
            lock (_lifecycleLock)
                return _endpointUri;
        }
    }

    public bool IsRunning
    {
        get
        {
            lock (_lifecycleLock)
                return _application is not null;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled(cancellationToken);

        Task startup;
        TaskCompletionSource? completion = null;
        CancellationToken startupToken = default;
        lock (_lifecycleLock)
        {
            // This endpoint is a one-shot application-lifetime resource. Sharing the startup task
            // makes concurrent callers observe the same result and gives StopAsync something
            // concrete to join before project services are torn down.
            if (_stopRequested)
                return Task.CompletedTask;

            if (_startupTask is null)
            {
                completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _startupTask = completion.Task;
                startupToken = _startupCancellation.Token;
            }
            startup = _startupTask;
        }

        if (completion is not null)
            _ = Task.Run(() => CompleteStartupAsync(startupToken, completion));
        return cancellationToken.CanBeCanceled
            ? startup.WaitAsync(cancellationToken)
            : startup;
    }

    private async Task CompleteStartupAsync(CancellationToken token, TaskCompletionSource completion)
    {
        try
        {
            await StartCoreAsync(token).ConfigureAwait(false);
            completion.TrySetResult();
        }
        catch (OperationCanceledException ex) when (token.IsCancellationRequested)
        {
            completion.TrySetCanceled(ex.CancellationToken);
        }
        catch (Exception ex)
        {
            completion.TrySetException(ex);
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        if (_beforeStart is { } beforeStart)
            await beforeStart(cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        if (_tokenFactory is { } tokenFactory)
        {
            // This path runs on the shared startup task, away from editor construction.
            // Store failures are observed by StartInBackground without stopping the editor.
            string token = tokenFactory();
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.IsNullOrWhiteSpace(_config.LiveMcpToken.Value))
            {
                // Only remove the legacy copy after durable publication. Configuration events
                // and their auto-save must stay on the UI thread with other settings changes.
                await Dispatcher.UIThread.InvokeAsync(() => _config.LiveMcpToken.Value = "",
                    DispatcherPriority.Normal, cancellationToken);
            }
            Token = token;
            _instanceRouter = CreateInstanceRouter(token);
        }

        int port = _preferredPort;
        while (true)
        {
            WebApplication app = CreateApplication(port);

            try
            {
                await app.StartAsync(cancellationToken).ConfigureAwait(false);

                IServerAddressesFeature addresses = app.Services
                    .GetRequiredService<IServer>()
                    .Features
                    .Get<IServerAddressesFeature>()!;
                string address = addresses.Addresses.Single();

                var endpointUri = new Uri(new Uri(address), "/mcp");

                bool stopRequested;
                lock (_lifecycleLock)
                {
                    stopRequested = _stopRequested;
                    if (!stopRequested)
                    {
                        try { _instanceRegistration = _instanceRegistry.Register(InstanceId, endpointUri, _toolsVersion); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            s_logger.LogWarning(ex,
                                "Could not register the agent host for discovery. Direct live MCP access remains available.");
                        }
                        _application = app;
                        // Publish EndpointUri only after the stop check: TakeApplication already
                        // cleared it (while still null), so setting it before this check would leave
                        // a dead URL visible to the settings page after a stop-during-startup race.
                        _endpointUri = endpointUri;
                    }
                }

                // StopAsync ran while app.StartAsync was in flight (so it couldn't see/take
                // _application): stop the just-started host here instead of leaving it running.
                if (stopRequested)
                    await StopAndDisposeWithTimeoutAsync(app).ConfigureAwait(false);

                return;
            }
            catch (Exception ex) when (IsPortUnavailable(ex))
            {
                await app.DisposeAsync().ConfigureAwait(false);
                if (port >= IPEndPoint.MaxPort)
                {
                    throw;
                }

                port++;
            }
            catch
            {
                await app.DisposeAsync().ConfigureAwait(false);
