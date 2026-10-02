using System.Collections.Immutable;
using Beutl.Logging;
using Microsoft.Extensions.Logging;

namespace Beutl.RuntimeComponents;

/// <summary>
/// The software that this process installs while it runs, whether Beutl needs it or an extension does. The settings list it, and the
/// title bar shows what is being installed.
/// </summary>
/// <remarks>The events are raised on threads of the pool.</remarks>
public sealed class RuntimeComponentManager : IDisposable
{
    private static readonly ILogger s_logger = Log.CreateLogger<RuntimeComponentManager>();

    // How long after the start what earlier versions left is removed, so that it does not hold up what the user does first.
    private static readonly TimeSpan s_cleanUpDelay = TimeSpan.FromMinutes(1);

    private readonly string _homeDirectory;
    private readonly Func<HttpMessageHandler> _createHandler;
    private readonly CancellationTokenSource _shutdown = new();
    private ImmutableArray<RuntimeComponentInstaller> _installers = [];
    private volatile bool _isStarted;

    public RuntimeComponentManager()
        : this(BeutlEnvironment.GetHomeDirectoryPath(), static () => new SocketsHttpHandler())
    {
    }

    internal RuntimeComponentManager(string homeDirectory, Func<HttpMessageHandler> createHandler)
    {
        _homeDirectory = homeDirectory;
        _createHandler = createHandler;
        Records = new RuntimeComponentRecords(Path.Combine(homeDirectory, "runtime-components.json"));
    }

    /// <summary>One installer for each component that is registered.</summary>
    public IReadOnlyList<RuntimeComponentInstaller> Installers => _installers;

    /// <summary>Raised when a component was registered or is no longer.</summary>
    public event Action? InstallersChanged;

    /// <summary>Raised when the status of one of the installers changed.</summary>
    public event Action<RuntimeComponentInstaller>? StatusChanged;

    /// <summary>Raised when one of the components is there after someone was told that it was not.</summary>
    public event Action<RuntimeComponentInstaller>? Installed;

    internal RuntimeComponentRecords Records { get; }

    internal CancellationToken Shutdown => _shutdown.Token;

    // How long a server may send nothing.
    internal TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(30);

    // Whether Start installs anything. Not in a test that starts the host.
    internal bool AllowsStartupInstallations { get; init; } = true;

    /// <summary>Registers software that Beutl itself needs.</summary>
    /// <exception cref="InvalidOperationException">Another component has the same <see cref="RuntimeComponent.Id"/>.</exception>
    public RuntimeComponentInstaller Register(RuntimeComponent component) => Register(component, owner: null);

