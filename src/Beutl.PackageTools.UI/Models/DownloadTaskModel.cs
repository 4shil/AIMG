using Beutl.Api.Clients;
using Beutl.Logging;
using Reactive.Bindings;
using Refit;

namespace Beutl.PackageTools.UI.Models;

public class DownloadTaskModel : ITaskStepModel
{
    private readonly ILogger _logger = Log.CreateLogger<DownloadTaskModel>();
    private readonly BeutlApiApplication _app;
    private readonly PackageChangeModel _model;

    public DownloadTaskModel(PackageChangeModel model, BeutlApiApplication app)
    {
        _app = app;
        _model = model;
        PackageFileName = $"{_model.Id}.{_model.Version}.nupkg";
    }

    public string PackageFileName { get; }

    public ReactiveProperty<string> DownloadMessage { get; } = new();

    public ProgressState Progress { get; } = new();

    public ReactiveProperty<bool> ShowDetails { get; } = new(false);

    public ReactiveProperty<bool> IsProgressBarVisible { get; } = new();

    public ReactiveProperty<bool> DownloadSkipped { get; } = new();

    public bool Conflict => _model.Conflict;

    public UserAnswer PreferLocalSourceAnswer { get; } = new();

    public PackageInstallContext? Context { get; private set; }

    public ReactiveProperty<string> ErrorMessage { get; } = new();

    public ReactiveProperty<bool> IsRunning { get; } = new();

    public ReactiveProperty<bool> Succeeded { get; } = new();

    public ReactiveProperty<bool> Failed { get; } = new();

    public void SetPreferLocalSource(bool value)
    {
        PreferLocalSourceAnswer.Answer(value);
    }

    public async Task<bool> Run(CancellationToken token)
