using System.Text.Json.Nodes;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using ExtensionGuard = Beutl.Api.Services.ExtensionGuard;

namespace Beutl.Editor.Components.WebBrowserTab.ViewModels;

internal sealed class WebBrowserTabViewModel : IToolContext
{
    internal static readonly Uri BlankPage = new("about:blank");
    private const int MaxAddressSuggestions = 100;

    private static readonly ILogger s_logger = Log.CreateLogger<WebBrowserTabViewModel>();
    private static int s_lastInstanceNumber;

    private readonly IEditorContext _editorContext;
    private readonly List<string> _addressSuggestions = [];
    private readonly ReactivePropertySlim<Uri> _currentUri;
    private readonly ReactivePropertySlim<string> _address;
    private readonly ReactivePropertySlim<bool> _canGoBack = new();
    private readonly ReactivePropertySlim<bool> _canGoForward = new();
    private readonly ReactivePropertySlim<bool> _isLoading = new();
    private readonly ReactivePropertySlim<bool> _isLinuxRuntimeHelpVisible = new();
    private readonly ReactivePropertySlim<string?> _errorMessage = new();
    private readonly ReactivePropertySlim<string?> _pageTitle = new();
    private readonly ReadOnlyReactivePropertySlim<string> _header;
    private readonly ReadOnlyReactivePropertySlim<bool> _hasWebAddress;
    private readonly int _instanceNumber;
    private Uri _committedUri = BlankPage;
    private string? _committedPageTitle;
    // The origin a page that opened this tab sends with the tab's first navigation.
    private Uri? _openerReferrer;
    private bool _disposed;
    private bool _navigationStopped;

    internal WebBrowserTabViewModel(IEditorContext editorContext)
        : this(editorContext, BlankPage)
    {
    }

    internal WebBrowserTabViewModel(IEditorContext editorContext, Uri initialUri, BrowserProfile? profile = null)
    {
        if (!IsPersistableUri(initialUri)) initialUri = BlankPage;
        Profile = profile ?? BrowserProfile.Default;
        Profile.HistoryCleared += ClearAddressHistory;
        _editorContext = editorContext;
        _instanceNumber = Interlocked.Increment(ref s_lastInstanceNumber);

        // Uri.Equals ignores the fragment, which can distinguish two browser history entries.
        _currentUri = new ReactivePropertySlim<Uri>(initialUri, equalityComparer: ReferenceEqualityComparer.Instance);
        _address = new ReactivePropertySlim<string>(FormatAddress(initialUri));
        _header = _currentUri
            .CombineLatest(_pageTitle, BuildHeader)
            .ToReadOnlyReactivePropertySlim(BuildHeader(_currentUri.Value, _pageTitle.Value))!;
        _hasWebAddress = _currentUri
            .Select(static uri => uri != BlankPage)
            .ToReadOnlyReactivePropertySlim(initialUri != BlankPage)!;
        Agent = new BrowserTabAgent(Profile, () => _currentUri.Value, () => _isLoading.Value);
    }

    public ToolTabExtension Extension => WebBrowserTabExtension.Instance;

    internal event Action? Disposing;

    internal BrowserProfile Profile { get; }

    // What an agent that operates this tab through the browser tools needs of it.
    public BrowserTabAgent Agent { get; }

    private void ClearAddressHistory() => _addressSuggestions.Clear();

    public IReactiveProperty<bool> IsSelected { get; } = new ReactivePropertySlim<bool>();

    public IReadOnlyReactiveProperty<string> Header => _header;

    internal Uri CurrentUri => _currentUri.Value;

    // The document on display, which stays while another one loads.
    internal Uri CommittedUri => _committedUri;

    internal string? PageTitle => _pageTitle.Value;

    public IReactiveProperty<string> Address => _address;

    public IReadOnlyList<string> AddressSuggestions => _addressSuggestions;

    public System.Collections.ObjectModel.ObservableCollection<BrowserBookmark> Bookmarks => Profile.Bookmarks;

    internal string? ProjectDirectory => _editorContext.Object is Scene scene
        && scene.FindHierarchicalParent<Project>()?.Uri is { IsFile: true } projectUri
            ? Path.GetDirectoryName(projectUri.LocalPath)
            : null;

    internal string? ProjectDownloadDirectory => ProjectDirectory is { } directory ? Path.Combine(directory, "resources", "downloads") : null;

    internal bool CanAddDownloadedMedia => !_disposed && _editorContext.Object is Scene { Uri.IsFile: true }
        && _editorContext.GetService(typeof(IElementAdder)) is IElementAdder;

    // Where a file an extension took over goes without asking, while the editor can still add it.
    internal string? ClaimedDownloadDirectory => CanAddDownloadedMedia ? ProjectDownloadDirectory : null;

    internal IDisposable? BeginDownloadActivity() => Helpers.IToolActivityHost.Begin(_editorContext);

    internal bool CanAddDownloadedFile(string fileName) => CanAddDownloadedMedia
        && (Graphics.Image.SupportedExtensions.Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase)
            || ExtensionGuard.FindService<DecoderRegistry>(_editorContext)?.EnumerateDecoder().SelectMany(decoder => decoder.VideoExtensions().Concat(decoder.AudioExtensions()))
                .Select(DecoderFileExtensions.Normalize).Contains(Path.GetExtension(fileName), StringComparer.OrdinalIgnoreCase) == true);

    internal async Task AddDownloadedMediaAsync(string fileName, CancellationToken cancellationToken)
    {
        if (!CanAddDownloadedMedia || _editorContext.Object is not Scene scene)
        {
            throw new InvalidOperationException(Strings.WebBrowserActionFailed);
        }

        MediaTime start = (_editorContext.GetService(typeof(IEditorClock)) as IEditorClock)?.CurrentTime.Value ?? MediaTime.Zero;
        ElementAddResult result = await ((IElementAdder)_editorContext.GetService(typeof(IElementAdder))!).AddAsync(
            [new ElementDescription(start, MediaTime.FromSeconds(5), 0, new ElementSource.File(fileName)) { StacksAboveScene = true }],
            cancellationToken);
        if (!result.IsSuccess)
            throw new InvalidOperationException(result.Failure!.Message, result.Failure.Exception);
    }

    private IExtensionProvider? Extensions => _editorContext.GetService(typeof(IExtensionProvider)) as IExtensionProvider;

    internal async ValueTask<bool> TryDownloadPageAsync(Uri page, CancellationToken cancellationToken)
    {
        if (Extensions is not { } extensions) return false;
        string? title = page == CurrentUri ? PageTitle : null;
        foreach (ExtensionDescriptor descriptor in extensions.GetDescriptors<BrowserDownloadExtension>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!extensions.TryAcquire(descriptor.Id, out IExtensionLease<BrowserDownloadExtension>? lease)) continue;
            using (lease)
            {
                if (await lease.Extension.TryDownloadPageAsync(_editorContext, page, title, cancellationToken))
                    return true;
            }
        }

        return false;
    }

    // Offers a file to the extensions while it can go straight into the project. The page script of the claim starts
    // now, while the page still shows what produced the file.
    internal BrowserDownloadHandling? ClaimDownload(BrowserDownloadOffer offer, Func<string, Task<string?>> runPageScript)
    {
        if (ClaimedDownloadDirectory == null || Extensions is not { } extensions) return null;
        foreach (ExtensionDescriptor descriptor in extensions.GetDescriptors<BrowserDownloadExtension>())
        {
            if (!extensions.TryAcquire(descriptor.Id, out IExtensionLease<BrowserDownloadExtension>? lease)) continue;
            BrowserDownloadClaim? claim;
            using (lease)
            {
                try
                {
                    claim = lease.Extension.Claim(offer);
                }
                catch (Exception ex)
                {
                    s_logger.LogWarning(ex, "{ExtensionType} failed to consider a download.", descriptor.TypeName);
                    continue;
                }
            }

            if (claim == null) continue;
            Task<string?> pageData = string.IsNullOrWhiteSpace(claim.PageScript)
                ? Task.FromResult<string?>(null)
                : RunPageScript(runPageScript, BrowserDownloadHandling.WrapPageScript(claim.PageScript));
            return new BrowserDownloadHandling(descriptor.Id, offer, claim.Description, pageData);
        }

        return null;
    }

    private static Task<string?> RunPageScript(Func<string, Task<string?>> runPageScript, string script)
    {
        try
        {
            return runPageScript(script);
        }
        catch (Exception ex)
        {
            return Task.FromException<string?>(ex);
        }
    }

    // False when the extension is gone or declines the file, which the browser then adds as one element.
    internal async Task<bool> ImportClaimedDownloadAsync(BrowserDownloadHandling handling, string fileName,
        CancellationToken cancellationToken)
    {
        if (_disposed || Extensions is not { } extensions
            || !extensions.TryAcquire(handling.Extension, out IExtensionLease<BrowserDownloadExtension>? lease))
            return false;

        using (lease)
        {
            string? pageData = await handling.ReadPageDataAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return await lease.Extension.ImportAsync(
                new BrowserDownloadImportContext(_editorContext, fileName, handling.Offer, pageData), cancellationToken);
        }
    }

    public IReadOnlyReactiveProperty<bool> CanGoBack => _canGoBack;

    public IReadOnlyReactiveProperty<bool> CanGoForward => _canGoForward;

    public IReadOnlyReactiveProperty<bool> IsLoading => _isLoading;

    // A frame-ambiguous WebKit media request can settle an app-requested address, but not a page-initiated load.
    internal bool IsLoadingRequestedAddress { get; private set; }

    public IReadOnlyReactiveProperty<bool> IsLinuxRuntimeHelpVisible => _isLinuxRuntimeHelpVisible;

    public IReadOnlyReactiveProperty<string?> ErrorMessage => _errorMessage;

    public IReadOnlyReactiveProperty<bool> HasWebAddress => _hasWebAddress;

    internal bool TryCreateNavigationUri(out Uri uri)
    {
        if (WebSearchSuggestions.IsSearchQuery(_address.Value))
        {
            uri = WebSearchSuggestions.CreateSearchUri(_address.Value, Profile.Engine);
            _errorMessage.Value = null;
            return true;
        }

        if (TryNormalizeAddress(_address.Value, out uri))
        {
            if (_errorMessage.Value == Strings.InvalidWebAddress)
            {
                _errorMessage.Value = null;
            }

            return true;
        }

        _errorMessage.Value = Strings.InvalidWebAddress;
        return false;
    }

    internal static bool TryNormalizeAddress(string? address, out Uri uri)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            uri = BlankPage;
            return true;
        }

        string candidate = address.Trim();
        bool hasHttpScheme = candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
        if (!hasHttpScheme)
        {
            int colonIndex = candidate.IndexOf(':');
            if (colonIndex > 0
                && Uri.CheckSchemeName(candidate[..colonIndex])
                && (colonIndex + 1 >= candidate.Length || !char.IsAsciiDigit(candidate[colonIndex + 1])))
            {
                uri = BlankPage;
