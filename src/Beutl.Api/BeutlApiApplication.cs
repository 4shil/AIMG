using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Beutl.Api.Clients;
using Beutl.Api.Objects;
using Beutl.Api.Services;
using Beutl.Api.Services.KeyProtection;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nito.AsyncEx;
using Reactive.Bindings;
using Refit;
using IPackagesClient = Beutl.Api.Clients.IPackagesClient;
using IReleasesClient = Beutl.Api.Clients.IReleasesClient;
using IUsersClient = Beutl.Api.Clients.IUsersClient;

namespace Beutl.Api;

public partial class BeutlApiApplication : IAsyncDisposable
{
    private sealed class EmptyServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private const string DefaultBaseUrl = "https://beutl.beditor.net";

    // BEUTL_API_BASE_URL points the client at another server, such as a local one at http://localhost:3001.
    // Each other server keeps its sign-in in a file named from a hash of its origin, so its tokens are never
    // sent to a different server; a host such as [::1] could not go in a Windows file name as it is.
    public static readonly string BaseUrl = ResolveBaseUrl(Environment.GetEnvironmentVariable("BEUTL_API_BASE_URL"));
    public static readonly string UserFileName = BaseUrl == DefaultBaseUrl
        ? "user.json"
        : $"user.{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(BaseUrl)))[..16]}.json";
    // The folder settings sync keeps its state in, under the home's "sync" folder, kept apart per server like the sign-in.
    internal static readonly string SettingsSyncServerKey = BaseUrl == DefaultBaseUrl
        ? "default"
        : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(BaseUrl)))[..16];
    private readonly HttpClient _httpClient;
    private readonly UpdateConfig _updateConfig;
    private readonly ExtensionProvider _extensionProvider;
    private readonly IServiceProvider _extensionServices;
    private readonly Func<HttpClient> _packageInstallerHttpClientFactory;
    private readonly Action<AuthenticatedUser> _persistAuthenticatedUser;
    private readonly DeviceKeyProtector _deviceKeys;
    private readonly ReactivePropertySlim<AuthenticatedUser?> _authenticatedUser = new();
    private readonly SynchronizedReadOnlyReactiveProperty<AuthenticatedUser?> _readOnlyAuthenticatedUser;
    private readonly Dictionary<Type, Lazy<object>> _services = [];
    private readonly object _disposeGate = new();
    private readonly object _authenticationGate = new();
    private readonly SemaphoreSlim _authenticationRefreshGate = new(1, 1);
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly IDisposable _authenticationSubscription;
    private static readonly ILogger s_logger = Log.CreateLogger<BeutlApiApplication>();
    private volatile bool _disposed;
    private Task? _disposeTask;
    private CancellationTokenSource? _authenticationSessionCts;
    private long _authenticationGeneration;
    private long _authenticationAttemptVersion;
    private static readonly AsyncLazy<AssetMetadataJson?> s_metadata = new(async () =>
    {
        s_logger.LogInformation("Loading asset metadata");
        string path = Path.Combine(AppContext.BaseDirectory, "asset_metadata.json");
        if (!File.Exists(path))
        {
            s_logger.LogWarning("Asset metadata not found");
            return null;
        }
        string json = await File.ReadAllTextAsync(path);
        var metadata = JsonSerializer.Deserialize<AssetMetadataJson>(json);
        s_logger.LogInformation("Loaded asset metadata: {Metadata}", json);

        return metadata;
    });

    public BeutlApiApplication(HttpClient httpClient, ExtensionProvider extensionProvider,
        ViewConfig viewConfig, UpdateConfig updateConfig, IServiceProvider? services = null)
        : this(httpClient, extensionProvider, viewConfig, updateConfig, CreatePackageInstallerHttpClient, services: services)
    {
    }

    // Redirects are followed by PackageInstaller.Download so that every hop can be validated.
    private static HttpClient CreatePackageInstallerHttpClient()
        => new(new HttpClientHandler { AllowAutoRedirect = false });

    // Refit 17 no longer reads numbers from strings or converts enums and object values by default. Keep the JSON
    // Refit 16 used. The explicit resolver lets an ApiException created outside a client,
    // as NativeOAuthClient does, read its body before any client has registered Refit's reflection support.
    internal static RefitSettings RefitSettings { get; } = CreateRefitSettings();

    private static RefitSettings CreateRefitSettings() => new(new SystemTextJsonContentSerializer(CreateJsonOptions()));

    // The JSON options of RefitSettings, made anew on each call: the settings sync client starts from them and adds its
    // own, so that it reads and writes JSON as every other client does.
    internal static JsonSerializerOptions CreateJsonOptions()
    {
        JsonSerializerOptions options = SystemTextJsonContentSerializer.GetDefaultJsonSerializerOptions();
        options.NumberHandling = JsonNumberHandling.AllowReadingFromString;
        options.TypeInfoResolver = new DefaultJsonTypeInfoResolver();
        options.AddReflectionConverters();
        return options;
    }

    internal BeutlApiApplication(
        HttpClient httpClient,
        ExtensionProvider extensionProvider,
        ViewConfig viewConfig,
        UpdateConfig updateConfig,
        Func<HttpClient> packageInstallerHttpClientFactory,
        Action<AuthenticatedUser>? persistAuthenticatedUser = null,
        IServiceProvider? services = null,
        DeviceKeyProtector? deviceKeys = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(extensionProvider);
        ArgumentNullException.ThrowIfNull(packageInstallerHttpClientFactory);

        httpClient.BaseAddress = new Uri(BaseUrl);
        _httpClient = new HttpClient(new NativeProofHandler(httpClient,
            () => _authenticatedUser.Value?.GetAuthenticationState().Response, new Uri(BaseUrl)))
        {
            Timeout = httpClient.Timeout,
        };
        foreach (var header in httpClient.DefaultRequestHeaders)
            _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(header.Key, header.Value);
        _extensionProvider = extensionProvider;
        _updateConfig = updateConfig;
        _extensionServices = services ?? new EmptyServiceProvider();
        _packageInstallerHttpClientFactory = packageInstallerHttpClientFactory;
        _persistAuthenticatedUser = persistAuthenticatedUser ?? PersistAuthenticatedUser;
        _deviceKeys = deviceKeys ?? DeviceKeyProtector.Default;
        _authenticationSubscription = _authenticatedUser.Subscribe(HandleAuthenticatedUserChanged);
        _readOnlyAuthenticatedUser = new SynchronizedReadOnlyReactiveProperty<AuthenticatedUser?>(_authenticatedUser);
        _httpClient.BaseAddress = new Uri(BaseUrl);
        App = RestService.For<IAppClient>(_httpClient, RefitSettings);
        Packages = RestService.For<IPackagesClient>(_httpClient, RefitSettings);
        Releases = RestService.For<IReleasesClient>(_httpClient, RefitSettings);
        Files = RestService.For<IFilesClient>(_httpClient, RefitSettings);
        Storage = RestService.For<IStorageClient>(_httpClient, RefitSettings);
        DeveloperPackages = RestService.For<IDeveloperPackagesClient>(_httpClient, RefitSettings);
        SettingsSync = RestService.For<ISettingsSyncClient>(_httpClient, new RefitSettings
        {
            ContentSerializer = new SystemTextJsonContentSerializer(SettingsSyncJson.WireOptions),
        });
        GitRepositories = RestService.For<IGitRepositoriesClient>(_httpClient, RefitSettings);
        Users = RestService.For<IUsersClient>(_httpClient, RefitSettings);
        Account = RestService.For<IAccountClient>(_httpClient, RefitSettings);
        Discover = RestService.For<IDiscoverClient>(_httpClient, RefitSettings);
        Library = RestService.For<ILibraryClient>(_httpClient, RefitSettings);

        string culture = viewConfig.UICulture.Value.Name;
        if (!string.IsNullOrWhiteSpace(culture))
        {
            _httpClient.DefaultRequestHeaders.AcceptLanguage.Clear();
            _httpClient.DefaultRequestHeaders.AcceptLanguage.Add(new StringWithQualityHeaderValue(culture));
        }

        RegisterAll();
    }

    public ActivitySource ActivitySource { get; } = new("Beutl.Api.Client", BeutlApplication.Version);

    public IPackagesClient Packages { get; }

    public IReleasesClient Releases { get; }

    public IUsersClient Users { get; }

    public IAccountClient Account { get; }

    public IFilesClient Files { get; }

    internal IStorageClient Storage { get; }

    internal IDeveloperPackagesClient DeveloperPackages { get; }

    internal ISettingsSyncClient SettingsSync { get; }

    internal IGitRepositoriesClient GitRepositories { get; }

    public IDiscoverClient Discover { get; }

    public ILibraryClient Library { get; }

    public IAppClient App { get; }

    internal HttpClient HttpClient => _httpClient;

    public AsyncLock Lock { get; } = new();

    public IReadOnlyReactiveProperty<AuthenticatedUser?> AuthenticatedUser => _readOnlyAuthenticatedUser;

    public bool IsDisposed => _disposed;

    // Test seam: tests shorten the deadline; production keeps 30 seconds.
    internal TimeSpan DisposalDeadline { get; set; } = TimeSpan.FromSeconds(30);

    // Check for updates. Return AppUpdateResponse when this application has asset metadata;
    // otherwise, return CheckForUpdatesResponse.
    public async Task<(CheckForUpdatesResponse? V1, AppUpdateResponse? V3)> CheckForUpdatesAsync(
        string version,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource lifetimeCts = CreateLifetimeLinkedTokenSource(cancellationToken);
        CancellationToken token = lifetimeCts.Token;
        var metadata = await LoadMetadata().WaitAsync(token);
        if (metadata == null)
        {
            var updateResponse = await App.CheckForUpdates(version, token);
            token.ThrowIfCancellationRequested();
            return (updateResponse, null);
        }

        var update = await App.GetUpdate(
            version, metadata.Type, metadata.OS, metadata.Arch,
            metadata.Standalone, "false", token);
        token.ThrowIfCancellationRequested();
        return (null, update);
    }

    public static async Task<AssetMetadataJson?> LoadMetadata()
    {
        return await s_metadata;
    }

    // A value that is not an absolute http or https URL is ignored, so a mistyped variable keeps the production
    // server. So is a path, query or fragment: the client, the sign-in pages and the plan pages would each
    // combine it with their own paths differently.
    private static string ResolveBaseUrl(string? configured)
    {
        return Uri.TryCreate(configured?.Trim(), UriKind.Absolute, out Uri? uri)
               && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
               && uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0
