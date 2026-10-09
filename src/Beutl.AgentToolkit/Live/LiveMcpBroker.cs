using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tools;
using Beutl.Configuration;
using Beutl.Editor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Beutl.AgentToolkit.Live;

// Live routing for the stdio MCP server. A call that names an instanceId is forwarded to that main
// window of a running Beutl after proving its identity with the profile's live MCP token; a call without
// one runs the server's own headless tools on project files. The agent chooses per call, and a
// call to a window that has closed fails instead of reaching a replacement or the headless editor.
public sealed class LiveMcpBroker : ILoadedProjectLocator
{
    public const string ListInstancesToolName = "list_instances";
    private const string InstanceIdArgument = "instanceId";
    private const string SessionArgument = "session";

    private static readonly TimeSpan s_defaultWatchInterval = TimeSpan.FromSeconds(2);

    private readonly AgentHostInstanceRegistry _registry;
    private readonly Func<string> _tokenProvider;
    private readonly ILogger _logger;
    private readonly Guid? _agentThreadId;
    private readonly string _brokerId = Guid.NewGuid().ToString("N");
    private readonly object _lock = new();
    private AgentHostPeerClient? _peers;
    private McpServer? _server;
    private string[]? _advertisedKeys;

    public LiveMcpBroker(AgentHostInstanceRegistry registry, Func<string> tokenProvider, ILogger? logger = null,
        Guid? agentThreadId = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(tokenProvider);
        _registry = registry;
        _tokenProvider = tokenProvider;
        _logger = logger ?? NullLogger.Instance;
        _agentThreadId = agentThreadId;
    }

    // Reads the same discovery directory and token store the editors of that profile use. The
    // token is resolved lazily so a missing or invalid store surfaces as a tool error, not a crash.
    public static LiveMcpBroker CreateForProfile(string profileDirectory, ILogger? logger = null, Guid? agentThreadId = null)
        => new(
            new AgentHostInstanceRegistry(AgentHostInstanceRegistry.GetDefaultDirectory(profileDirectory)),
            () => LiveMcpTokenStore.GetOrCreate(profileDirectory),
            logger, agentThreadId);

    public void ConfigureServer(McpServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.ServerInstructions =
            "Beutl video editor. Call list_instances first; each main window of a running Beutl is an instance, and its "
            + "projects list names every project it has loaded, the one it shows and those it keeps in the background. If "
            + "the project the user is working on is loaded in one, pass its instanceId on every call so edits happen live "
            + "there, whether or not the window shows that project; scene operations there also take sceneId from list_scenes. "
            + "Without instanceId, calls work headlessly on project files through file sessions returned by "
            + "open_project/create_project. A running Beutl keeps its own copy of each project it has loaded, so after "
            + "writing such a project's scene or element files by any means, call reload_from_disk there with instanceId "
            + "and the sceneId of each changed scene. It does not read the project's list of scenes again, so add or remove "
            + "scenes of such a project with add_scene and remove_scene on that instance. "
            + "File paths passed to tools must be absolute. "
            + "Everything placed on the timeline is part of the Beutl project, whatever made it: HTML clips (pages written in "
            + "HTML, CSS and JavaScript that Beutl draws), Beutl's own elements and the tools of installed extensions mix "
            + "freely, and get_started says what each is good at. "
            + "A call naming the instanceId of a window that has closed returns instance_unavailable rather than editing "
            + "another project.";
        options.Capabilities ??= new ServerCapabilities();
        options.Capabilities.Tools ??= new ToolsCapability();
        options.Capabilities.Tools.ListChanged = true;
    }

    // Wraps the server's own tool pipeline: tools/list gains live targeting, tools/call is routed.
    public static void AddFilters(IMcpRequestFilterBuilder filters)
    {
        filters.AddListToolsFilter(next => async (context, cancellationToken) =>
        {
            ListToolsResult result = await next(context, cancellationToken).ConfigureAwait(false);
            var broker = context.Services!.GetRequiredService<LiveMcpBroker>();
            return await broker.DescribeToolsAsync(context.Server, result, cancellationToken).ConfigureAwait(false);
        });

        filters.AddCallToolFilter(next => (context, cancellationToken) =>
        {
            var broker = context.Services!.GetRequiredService<LiveMcpBroker>();
            return broker.RouteAsync(context, next, cancellationToken);
        });
    }

    // Sends tools/list_changed while editors start and exit, so an agent that connected before
    // Beutl was open (or whose editor was replaced) refreshes the live-only tools.
    public Task WatchAsync(CancellationToken cancellationToken)
        => WatchAsync(s_defaultWatchInterval, cancellationToken);

    public async Task WatchAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                string[] current = ReadAdvertisedKeys();
                McpServer? server;
                bool changed;
                lock (_lock)
                {
                    // Compare against the set the last tools/list answer was based on; before any
                    // tools/list there is nothing a client could have cached.
                    changed = _advertisedKeys is not null && !current.SequenceEqual(_advertisedKeys);
                    if (changed)
                        _advertisedKeys = current;
                    server = _server;
                }

                if (changed && server is not null)
                {
                    try
                    {
                        await server.SendMessageAsync(
                            new JsonRpcNotification { Method = NotificationMethods.ToolListChangedNotification },
                            cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogDebug(ex, "Could not notify the client that the MCP tools changed.");
                    }
                }

                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public async Task<ToolResult<ListAgentHostInstancesResponse>> ListInstancesAsync(CancellationToken cancellationToken)
    {
        if (!TryGetPeers(out AgentHostPeerClient? peers, out ToolError? unavailable))
            return new ToolResult<ListAgentHostInstancesResponse>(null, unavailable);

        AgentHostInstanceRegistration[] registrations = _registry.Read().ToArray();
        AgentHostInstanceInfo?[] infos = await Task.WhenAll(
            registrations.Select(entry => peers.ReadInfoAsync(entry, cancellationToken))).ConfigureAwait(false);
        // No connected instance: this server never picks one on the agent's behalf.
        return ToolResult<ListAgentHostInstancesResponse>.Success(
            new ListAgentHostInstancesResponse(null, LiveToolRouting.OrderByProcess(infos)));
    }

    // Asks every running window, oldest first. One that does not answer, or credentials that cannot be read, count as
    // not having the project, as nothing then proves that it is loaded.
    public async ValueTask<string?> FindInstanceAsync(string fullPath, CancellationToken cancellationToken)
    {
        AgentHostInstanceRegistration[] registrations = [.. OldestFirst(_registry.Read())];
        if (registrations.Length == 0 || !TryGetPeers(out AgentHostPeerClient? peers, out _))
            return null;

        AgentHostInstanceInfo?[] infos = await Task.WhenAll(
            registrations.Select(entry => peers.ReadInfoAsync(entry, cancellationToken))).ConfigureAwait(false);
        return infos.FirstOrDefault(info => info?.HasLoaded(fullPath) == true)?.InstanceId;
    }

    internal async ValueTask<ListToolsResult> DescribeToolsAsync(
        McpServer server, ListToolsResult local, CancellationToken cancellationToken)
    {
        Attach(server);
        var tools = new List<Tool>();
        var localNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (Tool tool in local.Tools)
        {
            localNames.Add(tool.Name);
            tools.Add(tool.Name == ListInstancesToolName ? tool : WithLiveTarget(tool));
        }

        IReadOnlyList<AgentHostInstanceRegistration> registrations = _registry.Read();

        // Tools that exist only inside an editor (scene discovery, extension tools)
        // always need an instanceId. Every running instance is asked, oldest first, so a package
        // loaded in only one editor is still listed and one unresponsive editor hides nothing.
        if (registrations.Count > 0 && TryGetPeers(out AgentHostPeerClient? peers, out _))
        {
            AgentHostInstanceRegistration[] ordered = OldestFirst(registrations).ToArray();
            IList<Tool>?[] remote = await Task.WhenAll(ordered
                .Select(registration => peers.ListToolsAsync(registration, cancellationToken))).ConfigureAwait(false);
            for (int i = 0; i < ordered.Length; i++)
            {
                if (remote[i] is not { } listed)
                    continue;

                foreach (Tool tool in listed)
                {
                    if (localNames.Add(tool.Name))
                        tools.Add(RequireInstance(tool));
                }
            }
        }

        // An editor that did not answer is listed again only once the registry changes or the client lists
        // again on its own.
        lock (_lock)
        {
            _advertisedKeys = registrations.Select(AdvertisedKey).Order(StringComparer.Ordinal).ToArray();
        }

        local.Tools = tools;
        return local;
