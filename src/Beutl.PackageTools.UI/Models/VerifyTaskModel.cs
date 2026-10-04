using Beutl.Logging;

using Reactive.Bindings;

namespace Beutl.PackageTools.UI.Models;

public class VerifyTaskModel : ITaskStepModel
{
    private readonly ILogger _logger = Log.CreateLogger<VerifyTaskModel>();
    private readonly BeutlApiApplication _app;
    private readonly PackageInstallContext _context;

    public VerifyTaskModel(BeutlApiApplication app, PackageInstallContext context)
    {
        _app = app;
        _context = context;
    }

    public ReactiveProperty<bool> ShowDetails { get; } = new(false);

    public ReactiveProperty<string> VerifyMessage { get; } = new();

    public ProgressState Progress { get; } = new();

    public ReactiveProperty<bool> FailedToVerify { get; } = new();

    public ReactiveProperty<bool> IsProgressBarVisible { get; } = new();

    public ReactiveProperty<string> ErrorMessage { get; } = new();

    public ReactiveProperty<bool> IsRunning { get; } = new();

    public UserAnswer ContinueAnswer { get; } = new();

    public ReactiveProperty<bool> Skipped { get; } = new();

