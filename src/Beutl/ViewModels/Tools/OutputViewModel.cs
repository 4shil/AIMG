using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Beutl.Api.Services;
using Beutl.Audio;
using Beutl.Editor;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Services;
using Beutl.FFmpegIpc;
using Beutl.Graphics.Rendering;
using Beutl.Helpers;
using Beutl.IO;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Encoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using DynamicData;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Reactive.Bindings.Extensions;

namespace Beutl.ViewModels.Tools;

public sealed class OutputViewModel : IOutputContext, ISupportOutputPreset, IOutputProgressSource, IOutputDestination
{
    /// <summary>
    /// The key of a preset that sets the output frame size, the frame rate and the sample rate. Platform presets carry
    /// it because their names promise those values; any other preset leaves them as they are.
    /// </summary>
    internal const string AppliesFrameSizeAndRatesKey = "AppliesFrameSizeAndRates";

    private readonly EditViewModel _editViewModel;
    internal INotificationService Notifications => _editViewModel.GetRequiredService<INotificationService>();
    private readonly ILogger _logger = Log.CreateLogger<OutputViewModel>();
    private readonly ReadOnlyObservableCollection<ControllableEncodingExtension> _encoders;
    // Reading the size takes a file operation for each file written, of which an image sequence writes many.
    private static readonly TimeSpan s_sizeReadInterval = TimeSpan.FromMilliseconds(500);
    private readonly CompositeDisposable _disposable = [];
    private readonly OutputProgressTracker _progress = new();
    private long _totalFrames;
    private TimeSpan? _sizeReadAt;
    private long _writtenBytes;

    public OutputViewModel(EditViewModel editViewModel)
    {
        _editViewModel = editViewModel;
        Model = editViewModel.Scene;
        Controller = SelectedEncoder
            .CombineLatest(DestinationFile)
            .CombineWithPrevious()
            .Select(obj =>
            {
                var (newEncoder, newFile) = obj.NewValue;
                var (oldEncoder, _) = obj.OldValue;
                if (newEncoder == null || newFile == null) return null;

                if (oldEncoder == newEncoder
                    && newEncoder.IsSupported(newFile)
                    && Controller?.Value != null)
                {
                    var newController = newEncoder.CreateController(newFile);
                    EncoderSettingsJson.CopyTo(Controller.Value.VideoSettings, newController.VideoSettings);
                    EncoderSettingsJson.CopyTo(Controller.Value.AudioSettings, newController.AudioSettings);
                    return newController;
                }

                var controller = newEncoder.CreateController(newFile);
                controller.VideoSettings.FrameRate.Value = Model.GetFrameRate();
                controller.AudioSettings.SampleRate.Value = Model.GetSampleRate();
                controller.AudioSettings.SetChannels(Model.GetChannelLayout().ChannelCount);
                // A new controller starts at the scene's size, whatever default its encoder gives. Settings copied
                // above, because only the destination changed, keep their output size like everything else.
                controller.VideoSettings.DestinationSize.Value = Model.FrameSize.Value;
                return controller;
            })
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposable);

        VideoSettings = Controller.Select(c => c?.VideoSettings)
            .DistinctUntilChanged()
            .Select(s =>
            {
                if (s == null) return null;

                s.SourceSize.Value = Model.FrameSize.Value;
                return new EncoderSettingsViewModel(s, _editViewModel.ExtensionProvider, _editViewModel);
            })
            .DisposePreviousValue()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposable);

        AudioSettings = Controller.Select(c => c?.AudioSettings)
            .DistinctUntilChanged()
            .Select(s => s == null ? null : new EncoderSettingsViewModel(s, _editViewModel.ExtensionProvider, _editViewModel))
            .DisposePreviousValue()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposable);

        var videoEnabled = Controller
            .Select(c => c == null || SelectedEncoder.Value?.IsSupported(c.OutputFile) != true
                ? Observable.Return(true)
                : Observable.FromEventPattern<PropertyChangedEventHandler, PropertyChangedEventArgs>(
                        h => c.VideoSettings.PropertyChanged += h, h => c.VideoSettings.PropertyChanged -= h)
                    .Select(_ => c.IsVideoEnabled)
                    .StartWith(c.IsVideoEnabled))
            .Switch()
            .DistinctUntilChanged();

        // Pre-validate the render surface only when the output uses video.
        SupersampleWarning = SupersampleFactor
            .CombineLatest(Model.FrameSize.GetObservable(), videoEnabled, (factor, frameSize, enabled) =>
            {
                if (!enabled) return null;
                BufferDimensionBudget budget = BufferDimensionBudget.Resolve(BufferBudgetScope.Prediction);
                if (ExportSupersampling.FitsBufferLimit(frameSize, factor, budget)) return null;

                (long width, long height) = ExportSupersampling.GetRenderSize(frameSize, factor);
                return string.Format(
                    MessageStrings.SupersamplingExceedsMaxRenderSize,
                    Math.Max(1, factor), width, height, budget.MaxDimension);
            })
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposable);

        CanEncode = new[]
            {
                DestinationFile.Select(x => x != null),
                SelectedEncoder.Select(x => x != null),
                SupersampleWarning.Select(w => w == null)
            }
            .CombineLatestValuesAreAllTrue()
            .ToReadOnlyReactivePropertySlim()
            .DisposeWith(_disposable);

        _editViewModel.ExtensionProvider
            .GetExtensions<ControllableEncodingExtension>()
            .AsObservableChangeSet()
            .Filter(DestinationFile.Select<string?, Func<ControllableEncodingExtension, bool>>(f => f == null
                ? _ => false
                : ext => ext.IsSupported(f)))
            .Bind(out _encoders)
            .Subscribe()
            .DisposeWith(_disposable);

    }

    public OutputExtension Extension => SceneOutputExtension.Instance;

    public Scene Model { get; }

    public CoreObject Object => Model;

    public IReactiveProperty<string> Name { get; } = new ReactiveProperty<string>("");

    public ReactivePropertySlim<string?> DestinationFile { get; } = new();

    string? IOutputDestination.DestinationFile => DestinationFile.Value;

    public ReactivePropertySlim<ControllableEncodingExtension?> SelectedEncoder { get; } = new();

    /// <summary>Export supersampling factor: Off (1) / 2x / 4x.</summary>
    public int[] SupersampleFactors { get; } = [1, 2, 4];

    public ReactivePropertySlim<int> SupersampleFactor { get; } = new(1);

    /// <summary>Warning when the supersampled surface exceeds the buffer limit; null when it fits.</summary>
    public ReadOnlyReactivePropertySlim<string?> SupersampleWarning { get; }

    public ReadOnlyObservableCollection<ControllableEncodingExtension> Encoders => _encoders;

    public ReadOnlyReactivePropertySlim<bool> CanEncode { get; }

    public ReadOnlyReactivePropertySlim<EncodingController?> Controller { get; }

    public ReadOnlyReactivePropertySlim<EncoderSettingsViewModel?> VideoSettings { get; }

    public ReadOnlyReactivePropertySlim<EncoderSettingsViewModel?> AudioSettings { get; }

    public ReactiveProperty<double> ProgressMax { get; } = new(1);

    public ReactiveProperty<double> ProgressValue { get; } = new();

    public ReactiveProperty<string> ProgressText { get; } = new();

    // Stays on after a run, so that its figures can be read once it is over.
    public ReactiveProperty<bool> HasProgress { get; } = new();

    public ReactiveProperty<string> Elapsed { get; } = new("00:00:00");

    public ReactiveProperty<string> Eta { get; } = new("--:--:--");

    public ReactiveProperty<string> CurrentSize { get; } = new("0 MB");

    public ReactiveProperty<string> EstimatedSize { get; } = new("-- MB");

    public ReactiveProperty<string> FrameProgressText { get; } = new("0 / 0");

    // The figures above are for the Output tab; this is for the places that list every running export.
    IReadOnlyReactiveProperty<OutputProgress> IOutputProgressSource.Progress => _progress.Progress;

    public FilePickerFileType[] GetFilePickerFileTypes()
    {
        static string[] ToPatterns(ControllableEncodingExtension encoder)
        {
            return encoder.SupportExtensions()
                .Select(x =>
                {
                    if (x.Contains('*', StringComparison.Ordinal))
                    {
                        return x;
                    }
                    else
                    {
                        if (x.StartsWith('.'))
                        {
                            return $"*{x}";
                        }
                        else
                        {
                            return $"*.{x}";
                        }
                    }
                })
                .ToArray();
        }

        string[] patterns = _editViewModel.ExtensionProvider
            .GetExtensions<ControllableEncodingExtension>()
            .SelectMany(ToPatterns)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (patterns.Length == 0)
            return [];

        return
        [
            new FilePickerFileType(Strings.MediaFiles) { Patterns = patterns }
        ];
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using UsageTelemetry.Operation? usage = UsageTelemetry.Current?.Begin("export");
        try
        {
            await RunCoreAsync(cancellationToken);
            usage?.Complete();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            usage?.Complete("cancelled");
            throw;
        }
    }

    private async Task RunCoreAsync(CancellationToken cancellationToken)
    {
        _progress.Start();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            HandleCancellation();
            throw;
        }

        // Read once: the panel stays editable during the export, and the export must use what it validated.
        int supersampleFactor = SupersampleFactor.Value;
        string? destinationFile = DestinationFile.Value;
        ControllableEncodingExtension? selectedEncoder = SelectedEncoder.Value;
        EncodingController? settingsController = Controller.Value;
        bool videoEnabled = settingsController?.IsVideoEnabled != false;
        if (videoEnabled)
            EnsureSupersamplingFits();

        // The Export button stays disabled without them, but a run of the checked profiles can reach a profile that
        // lacks one.
        if (destinationFile == null)
            throw ReportMissingSetting(Strings.Output_DestinationMissing, nameof(DestinationFile));
        if (selectedEncoder == null)
            throw ReportMissingSetting(Strings.Output_EncoderMissing, nameof(SelectedEncoder));
        if (settingsController == null)
            throw new InvalidOperationException(MessageStrings.UnexpectedError);

        bool audioEnabled = settingsController.IsAudioEnabled;
        JsonObject? videoSettingsJson = EncoderSettingsJson.Serialize(settingsController.VideoSettings);
        JsonObject? audioSettingsJson = EncoderSettingsJson.Serialize(settingsController.AudioSettings);
        Rational frameRate = settingsController.VideoSettings.FrameRate.Value;
        int sampleRate = settingsController.AudioSettings.SampleRate.Value;

        // The export renders this copy, taken on the UI thread, so edits made while it runs do not reach it.
        Scene scene = SceneSnapshot.Create(Model);

        // Collect sources on the UI thread and check File.Exists off-thread; scan the range export renders.
        IReadOnlySet<string> referencedSources =
            ExportSourceValidator.CollectRenderableSources(scene, ExportRange.From(scene),
                videoEnabled, audioEnabled, settingsController.VideoSettings.FrameRate.Value);
        IReadOnlyList<string> missingSources;
        try
        {
            missingSources = await Task.Run(
                () => ExportSourceValidator.GetMissingPaths(referencedSources),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            HandleCancellation();
            throw;
        }

        EnsureNoSourceIsMissing(missingSources);

        var stopwatch = new Stopwatch();
        string? publishedPath = null;
        try
        {
            _logger.LogInformation("Starting encoding process.");
            LogEncodingSettings();
            BeginProgress();
            stopwatch.Start();

            var job = new ExportJob(
                scene,
                _editViewModel.GetRequiredService<Beutl.Media.FontManager>(),
                _editViewModel.GetRequiredService<DecoderRegistry>())
            {
                FrameRate = frameRate,
                SampleRate = sampleRate,
                RenderScale = Math.Max(1, supersampleFactor),
                PrepareAsync = (controller, _) =>
                {
                    if (videoSettingsJson != null)
                        EncoderSettingsJson.Populate(controller.VideoSettings, videoSettingsJson);
                    if (audioSettingsJson != null)
                        EncoderSettingsJson.Populate(controller.AudioSettings, audioSettingsJson);
                    controller.VideoSettings.SourceSize.Value = scene.FrameSize.Value;
                    _logger.LogInformation("Using encoding controller: {Controller}", controller);
                    if (controller.IsVideoEnabled)
                        ClearEditViewModelCaches();
                    return ValueTask.CompletedTask;
                },
                ObserveProgress = (providers, controller) => WatchProgress(scene, providers, controller, stopwatch),
                // Publishing a long image sequence takes many file operations, so the stage shows while it runs. On the
                // UI thread, as before: a view that stops the run when it sees the stage stops it before anything is
                // published.
                AfterEncode = (_, _) => Dispatcher.UIThread.Invoke(() => _progress.Publish()),
            };

            // On a worker, publishing included: Cancel has to stay clickable.
            (ExportJobResult result, long publishedBytes) = await Task.Run(async () =>
            {
                ExportJobResult done = await job.RunAsync(selectedEncoder, destinationFile, cancellationToken)
                    .ConfigureAwait(false);
                return (done, done.PublishedFiles.Sum(GetFileSize));
            });
            // An encoder that writes several files may not write the file the user named.
            publishedPath = result.PublishedFiles.Count > 0 ? result.PublishedFiles[0] : Path.GetFullPath(destinationFile);
            ShowCompletedProgress(publishedBytes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            HandleCancellation();
            throw;
        }
        catch (Exception ex)
        {
            ReportEncodingFailure(ex);
            throw;
        }
        finally
        {
            FinishEncoding(stopwatch, publishedPath);
        }
    }

    private void EnsureSupersamplingFits()
    {
        if (SupersampleWarning.Value is { } supersampleWarning)
        {
            Notifications.ShowError(Strings.Supersampling, supersampleWarning);
            _logger.LogWarning(
                "Encoding blocked: supersampling factor {Factor} exceeds the device buffer limit for frame size {FrameSize}.",
                SupersampleFactor.Value, Model.FrameSize.Value);
            throw CreateReportedFailure(supersampleWarning);
        }
    }

    // Names the profile, since a run of the checked profiles can reach one that is not on show.
    private Exception ReportMissingSetting(string format, string setting)
    {
        string message = string.Format(CultureInfo.CurrentCulture, format, Name.Value);
        ProgressText.Value = message;
        // This attempt wrote nothing, so the figures of the last run must not read as its own.
        HasProgress.Value = false;
        Notifications.ShowError(MessageStrings.OutputException, message);
        _logger.LogWarning("Encoding blocked because the output profile has no {Setting}.", setting);
        return CreateReportedFailure(message);
    }

    private void EnsureNoSourceIsMissing(IReadOnlyList<string> missingSources)
    {
        if (missingSources.Count > 0)
        {
            string message = string.Format(
                System.Globalization.CultureInfo.CurrentCulture,
