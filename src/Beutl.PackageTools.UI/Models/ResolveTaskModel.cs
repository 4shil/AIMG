using NuGet.Common;

using Reactive.Bindings;

namespace Beutl.PackageTools.UI.Models;

public class ResolveTaskModel : NuGet.Common.LoggerBase, ITaskStepModel
{
    private readonly Microsoft.Extensions.Logging.ILogger _logger = Logging.Log.CreateLogger<ResolveTaskModel>();
    private readonly BeutlApiApplication _app;
    private readonly PackageInstallContext _context;

    public ResolveTaskModel(BeutlApiApplication app, PackageInstallContext context)
    {
        _app = app;
        _context = context;
    }

    public ReactiveProperty<bool> ShowDetails { get; } = new(false);

    public ReactiveProperty<string> Message { get; } = new();

    public ReactiveProperty<bool> IsProgressBarVisible { get; } = new();

    public ReactiveProperty<string> ErrorMessage { get; } = new();

    public ReactiveProperty<bool> IsRunning { get; } = new();

    public ReactiveProperty<bool> Succeeded { get; } = new();
