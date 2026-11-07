using System.Collections.Specialized;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Reactive.Linq;
using System.Reflection;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.Components.OutputTab.ViewModels;
using Beutl.Editor.Components.OutputTab.Views;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.FFmpegIpc;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Encoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Tools;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class ExportTests
{
    [Test]
    public void Output_failure_reporting_is_scoped_to_the_reported_exception()
    {
        var reported = new InvalidOperationException("reported");
        var unrelated = new InvalidOperationException("unrelated");
        OutputFailureReporting.MarkFailureAsReported(reported);

        Assert.Multiple(() =>
        {
            Assert.That(OutputFailureReporting.WasFailureReported(reported), Is.True);
            Assert.That(OutputFailureReporting.WasFailureReported(unrelated), Is.False);
            Assert.That(
                OutputFailureReporting.WasFailureReported(new AggregateException(reported)),
                Is.True);
            Assert.That(
                OutputFailureReporting.WasFailureReported(
                    new AggregateException(reported, unrelated)),
                Is.False);
        });
    }

    private sealed class TestCoreObject : CoreObject;

    private sealed class TestOutputContext(string fileName) : IOutputContext, IOutputDestination
    {
        private readonly TaskCompletionSource _started = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _finish = new(
            TaskCreationOptions.RunContinuationsAsynchronously);
        private int _disposeCount;
        private int _runCount;

        public OutputExtension Extension { get; init; } = SceneOutputExtension.Instance;

        public CoreObject Object { get; } = new TestCoreObject
        {
            Uri = new Uri(Path.Combine(BeutlHomeIsolation.CurrentHome!, fileName))
        };

        public IReactiveProperty<string> Name { get; } = new ReactivePropertySlim<string>(fileName);

        public string? Destination { get; init; }

        string? IOutputDestination.DestinationFile => Destination;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public int RunCount => Volatile.Read(ref _runCount);

        public Task Started => _started.Task;

        public Action? RunEntered { get; init; }

        public bool IgnoreCancellation { get; init; }

        public Exception? SynchronousFailure { get; init; }

        public Exception? AsynchronousFailure { get; init; }

        public Exception? DisposeFailure { get; init; }

        public TaskCompletionSource? DisposeStarted { get; init; }

        public Task? DisposeRelease { get; init; }

        public void Finish()
        {
            _finish.TrySetResult();
        }

        public Task RunAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _runCount);
            RunEntered?.Invoke();
            _started.TrySetResult();
            if (SynchronousFailure is not null)
            {
                throw SynchronousFailure;
            }

            if (AsynchronousFailure is not null)
            {
                return Task.FromException(AsynchronousFailure);
            }

            if (IgnoreCancellation)
            {
                return _finish.Task;
            }

            return _finish.Task.WaitAsync(cancellationToken);
        }

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
            DisposeStarted?.TrySetResult();
            DisposeRelease?.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
            if (DisposeFailure is not null)
            {
                throw DisposeFailure;
            }
        }

        public void WriteToJson(JsonObject json)
        {
        }

        public void ReadFromJson(JsonObject json)
        {
        }
    }

    private static async Task<EditViewModel> OpenEditorWithRectangle(string name)
    {
        EditViewModel editor = await TestShell.OpenNewSceneEditorAsync(name, 320, 240);
        editor.Scene.Duration.Value = MediaTime.FromSeconds(0.2);
        await TestShell.AddElementAsync(
            editor,
            () => new RectShape { Width = { Value = 200 }, Height = { Value = 150 } },
            MediaTime.Zero,
            MediaTime.FromSeconds(0.2));
        await TestShell.WaitForProjectWritesAsync();
        await editor.WaitForMediaFingerprintsAsync();
        return editor;
    }

    // An export prepares on a worker thread, while the user goes on opening, closing and reordering tabs.
    [AvaloniaTest]
    public async Task Clearing_the_caches_for_an_export_leaves_the_tabs_free_to_change([Values] bool closes)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await OpenEditorWithRectangle("export-cache-clear");
        var second = new Scene(320, 240, "second")
        {
            Uri = Beutl.Serialization.UriHelper.CreateFromPath(Path.Combine(TestShell.ProjectRoot(editor), "second", "second.scene")),
        };
        Beutl.Serialization.CoreSerializer.StoreToUri(second, second.Uri);
        TestShell.Project.CurrentProject.Value!.Items.Add(second);
        TestShell.Editor.ActivateTabItem(second);
        HeadlessTestHelpers.Settle();
        using var output = new OutputViewModel(editor);
        Beutl.Collections.ICoreList<EditorTabItem> tabs = TestShell.Editor.TabItems;
        Assert.That(tabs, Has.Count.EqualTo(2));

        using var release = new ManualResetEventSlim();
        // Clearing a renderer waits for the render thread, which keeps the clearing in the middle of the tabs.
        Beutl.Graphics.Rendering.RenderThread.Dispatcher.Dispatch(() => release.Wait(TimeSpan.FromSeconds(30)));
        Task clearing = Task.Run(output.ClearEditViewModelCaches);
        Task changing = Task.CompletedTask;
        try
        {
            await Task.Delay(500);
            if (closes)
                changing = TestShell.Editor.CloseTabItem(tabs[1], saveChanges: false).AsTask();
            else
                tabs.Move(0, 1);
        }
        finally
        {
            release.Set();
        }

        await HeadlessTestHelpers.WaitUntilAsync(
            () => clearing.IsCompleted && changing.IsCompleted, TimeSpan.FromSeconds(30), "The caches were not cleared.");
        await changing;
        Assert.That(clearing.Exception, Is.Null);
    }

    // The clearing takes the open tabs first, so one of them can close before its turn comes.
    [AvaloniaTest]
    public async Task Clearing_the_caches_for_an_export_passes_over_an_editor_that_has_closed()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await OpenEditorWithRectangle("export-cache-closed");
        using var output = new OutputViewModel(editor);

        editor.Renderer.Value.Dispose();

        Assert.DoesNotThrow(output.ClearEditViewModelCaches);
    }

    [AvaloniaTest]
    public async Task OutputViewModel_constructs_with_sane_defaults()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await OpenEditorWithRectangle("exportvm");

        using var output = new OutputViewModel(editor);
        HeadlessTestHelpers.Settle();

        Assert.That(output.Model, Is.SameAs(editor.Scene));
        Assert.That(output.DestinationFile.Value, Is.Null);
        Assert.That(output.SelectedEncoder.Value, Is.Null);
        Assert.That(output.SupersampleFactor.Value, Is.EqualTo(1));
        Assert.That(output.SupersampleFactors, Is.EqualTo(new[] { 1, 2, 4 }));
        Assert.That(output.CanEncode.Value, Is.False);
    }

    [AvaloniaTest]
    [TestCase("en-US", "Media Files")]
    [TestCase("ja-JP", "メディアファイル")]
    public async Task OutputViewModel_picker_combines_normalizes_and_deduplicates_all_encoders(
        string cultureName, string expectedName)
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await OpenEditorWithRectangle("exportpicker");
        const int packageId = 274601;
        CultureInfo previousCulture = CultureInfo.CurrentUICulture;
        try
        {
            editor.ExtensionProvider.AddExtensions(packageId,
            [
                new PickerEncoderExtension(".mp4", "mkv", "*.mov", "clip-*.avi", ".wav"),
                new OtherPickerEncoderExtension("MP4", ".MKV", "*.MOV", "webm", "mp3", "WAV")
            ]);
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
            using var output = new OutputViewModel(editor);

            FilePickerFileType[] choices = output.GetFilePickerFileTypes();

            Assert.That(choices, Has.Length.EqualTo(1));
            Assert.Multiple(() =>
            {
                Assert.That(choices[0].Name, Is.EqualTo(expectedName));
                Assert.That(choices[0].Patterns,
                    Is.EquivalentTo(new[] { "*.mp4", "*.mkv", "*.mov", "clip-*.avi", "*.wav", "*.webm", "*.mp3" }));
            });
        }
        finally
        {
            CultureInfo.CurrentUICulture = previousCulture;
            editor.ExtensionProvider.RemoveExtensions(packageId);
        }
    }

    private class PickerEncoderExtension(params string[] extensions) : ControllableEncodingExtension
    {
        public override IEnumerable<string> SupportExtensions() => extensions;

        public override EncodingController CreateController(string file)
            => throw new InvalidOperationException("This test only inspects picker options.");
    }

    private sealed class OtherPickerEncoderExtension(params string[] extensions)
        : PickerEncoderExtension(extensions);

    [AvaloniaTest]
    public async Task OutputViewModel_flags_a_supersample_factor_that_exceeds_the_buffer_limit()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await OpenEditorWithRectangle("exportwarn");
        // 5000 * 4 = 20000 > MaxBufferDimension (16384), so a 4x factor overflows the buffer.
        editor.Scene.FrameSize.Value = new Media.PixelSize(5000, 240);

        using var output = new OutputViewModel(editor);
        HeadlessTestHelpers.Settle();
        Assert.That(output.SupersampleWarning.Value, Is.Null);

        output.SupersampleFactor.Value = 4;
        HeadlessTestHelpers.Settle();
        Assert.That(output.SupersampleWarning.Value, Is.Not.Null);
        Assert.That(output.CanEncode.Value, Is.False);
        Exception? rejection = null;
        try
        {
            await output.RunAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            rejection = ex;
        }
        Assert.That(rejection, Is.TypeOf<InvalidOperationException>());
        Assert.That(OutputFailureReporting.WasFailureReported(rejection!), Is.True);

        output.SupersampleFactor.Value = 1;
        HeadlessTestHelpers.Settle();
        Assert.That(output.SupersampleWarning.Value, Is.Null);
    }

    [AvaloniaTest]
    public async Task OutputViewModel_without_a_registered_encoder_cannot_encode()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await OpenEditorWithRectangle("exportnoenc");

        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("exportnoenc"), "out.mp4");
        HeadlessTestHelpers.Settle();

        Assert.That(output.Encoders, Is.Empty);
        Assert.That(output.CanEncode.Value, Is.False);
        Assert.That(output.GetFilePickerFileTypes(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task OutputViewModel_translates_a_known_ffmpeg_error_when_encoding_fails()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditorWithRectangle("exportfailure");

        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("exportfailure"), "out.mp4");
        output.SelectedEncoder.Value = ThrowingMp4EncoderExtension.Instance;
        HeadlessTestHelpers.Settle();

        using var notifications = new NotificationCapture(TestShell.Notifications);
        // A synchronous async assertion would block the UI continuations in RunAsync.
        Exception? failure = null;
        try
        {
            await output.RunAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        Assert.That(failure, Is.TypeOf<FFmpegWorkerException>());

        string expected = MessageStrings.FFmpegErrorInvalidData;
        Assert.That(output.ProgressText.Value, Is.EqualTo(expected));
        Assert.That(
            Messages(notifications, NotificationType.Error),
            Does.Contain(expected),
            "The error notification must carry the translated message.");
        Assert.That(Messages(notifications, NotificationType.Error).Count(message => message == expected), Is.EqualTo(1));
    }

    [AvaloniaTest]
    public async Task OutputViewModel_renders_the_scene_as_it_was_when_the_export_started()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditorWithRectangle("export-snapshot");

        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("export-snapshot"), "out.mp4");
        var encoder = new FirstFrameEncoderExtension();
        output.SelectedEncoder.Value = encoder;
        HeadlessTestHelpers.Settle();
        encoder.EditBeforeEncoding = () => editor.Scene.Children.Clear();

        await output.RunAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(editor.Scene.Children, Is.Empty);
            Assert.That(encoder.CenterPixel, Is.Not.Zero, "The frame still shows the rectangle removed during the export.");
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task OutputViewModel_renders_a_property_that_another_scene_holds(bool stringExpression)
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditorWithRectangle("export-cross-scene");
        string folder = Path.GetDirectoryName(editor.Scene.Uri!.LocalPath)!;
        var source = new RectShape { Width = { Value = 200 } };
        var sourceElement = new Element
        {
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(folder, "source.belm"))
        };
        sourceElement.AddObject(source);
        var other = new Scene(320, 240, "Other") { Uri = new Uri(Path.Combine(folder, "other.scene")) };
        other.Children.Add(sourceElement);
        editor.Scene.FindHierarchicalParent<Project>()!.Items.Add(other);
        RectShape rect = editor.Scene.Children.Single().Objects.OfType<RectShape>().Single();
        rect.Width.Value = 0;
        rect.Width.Expression = stringExpression
            ? new StringExpression<float>($"GetProperty<float>(\"{{{source.Id.Value}}}.Width\")")
            : new ReferenceExpression<float>(source.Id.Value, nameof(RectShape.Width));

        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("export-cross-scene"), "out.mp4");
        var encoder = new FirstFrameEncoderExtension();
        output.SelectedEncoder.Value = encoder;
        HeadlessTestHelpers.Settle();

        await output.RunAsync(CancellationToken.None);

        Assert.That(encoder.CenterPixel, Is.Not.Zero, "The rectangle takes its width from the other scene.");
    }

    [AvaloniaTest]
    public async Task OutputViewModel_renders_at_the_supersampling_factor_it_validated()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditorWithRectangle("export-validated-factor");

        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("export-validated-factor"), "out.mp4");
        var encoder = new FirstFrameEncoderExtension();
        output.SelectedEncoder.Value = encoder;
        HeadlessTestHelpers.Settle();
        encoder.EditBeforeEncoding = () => output.SupersampleFactor.Value = 2;

        await output.RunAsync(CancellationToken.None);

        Assert.That(encoder.RenderScale, Is.EqualTo(1f));
    }

    [AvaloniaTest]
    public async Task OutputViewModel_encodes_with_the_settings_it_validated()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditorWithRectangle("export-validated-settings");

        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("export-validated-settings"), "out.mp4");
        var encoder = new FirstFrameEncoderExtension();
        output.SelectedEncoder.Value = encoder;
        HeadlessTestHelpers.Settle();
        Rational validated = output.Controller.Value!.VideoSettings.FrameRate.Value;
        encoder.EditBeforeEncoding = () => output.Controller.Value!.VideoSettings.FrameRate.Value = new Rational(60, 1);

        await output.RunAsync(CancellationToken.None);

        Assert.That(encoder.FrameRate, Is.EqualTo(validated));
    }

    // The export creates its controller after it takes the snapshot and before any frame renders.
    private sealed class FirstFrameEncoderExtension : ControllableEncodingExtension
    {
        public Action? EditBeforeEncoding { get; set; }

        public uint CenterPixel { get; private set; }

        public float RenderScale { get; private set; }

        public Rational FrameRate { get; private set; }

        public override IEnumerable<string> SupportExtensions()
        {
            yield return ".mp4";
        }

        public override EncodingController CreateController(string file)
        {
            Action? edit = EditBeforeEncoding;
            EditBeforeEncoding = null;
            // The export creates its controller on a worker; the edit stands for the user's, made on the UI thread.
            if (edit != null)
                Dispatcher.UIThread.Invoke(edit);
            return new Controller(file, this);
        }

        private sealed class Controller(string outputFile, FirstFrameEncoderExtension owner) : EncodingController(outputFile)
        {
            public override VideoEncoderSettings VideoSettings { get; } = new();

            public override AudioEncoderSettings AudioSettings { get; } = new();

            public override async ValueTask Encode(
                IFrameProvider frameProvider,
                ISampleProvider sampleProvider,
                CancellationToken cancellationToken)
            {
                var renderer = (SceneRenderer)typeof(FrameProviderImpl)
                    .GetField("_renderer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(frameProvider)!;
                owner.RenderScale = renderer.OutputScale;
                owner.FrameRate = frameProvider.FrameRate;
                using Bitmap frame = (await frameProvider.ReadNextFrame())!;
                owner.CenterPixel = frame.GetRow<uint>(frame.Height / 2)[frame.Width / 2];
                await File.WriteAllBytesAsync(OutputFile, [], cancellationToken);
            }
        }
    }

    private sealed class SequenceEncoderExtension(bool fail = false) : ControllableEncodingExtension
    {
        public bool PublishedOnUiThread { get; set; }

        public override IEnumerable<string> SupportExtensions()
        {
            yield return ".png";
        }

        public override EncodingController CreateController(string file) => new SequenceController(file, fail, this);
    }

    private sealed class SequenceController(string outputFile, bool fail, SequenceEncoderExtension owner) : EncodingController(outputFile)
    {
        private string Frame(int index) => Path.Combine(
            Path.GetDirectoryName(OutputFile)!, $"{Path.GetFileNameWithoutExtension(OutputFile)}_{index}.png");

        public override VideoEncoderSettings VideoSettings { get; } = new();

        public override AudioEncoderSettings AudioSettings { get; } = new();

        public override IReadOnlyList<string> OutputFiles
        {
            get
            {
                owner.PublishedOnUiThread = Dispatcher.UIThread.CheckAccess();
                return [Frame(0), Frame(1)];
            }
        }

        public override async ValueTask Encode(
            IFrameProvider frameProvider,
            ISampleProvider sampleProvider,
            CancellationToken cancellationToken)
        {
            await File.WriteAllTextAsync(Frame(0), "new", cancellationToken);
            if (fail)
                throw new IOException("The disk is full.");

            await File.WriteAllTextAsync(Frame(1), "new", cancellationToken);
        }
    }

    [AvaloniaTest]
    public async Task An_encoder_that_writes_several_files_publishes_them_together()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditorWithRectangle("export-sequence");
        string folder = TestShell.NewWorkspace("export-sequence");
        await File.WriteAllTextAsync(Path.Combine(folder, "frame_0.png"), "old");

        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(folder, "frame.png");
        var encoder = new SequenceEncoderExtension();
        output.SelectedEncoder.Value = encoder;
        HeadlessTestHelpers.Settle();

        using var notifications = new NotificationCapture(TestShell.Notifications);
        await output.RunAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(encoder.PublishedOnUiThread, Is.False, "A long sequence would freeze the window, Cancel included.");
            Assert.That(File.ReadAllText(Path.Combine(folder, "frame_0.png")), Is.EqualTo("new"));
            Assert.That(File.ReadAllText(Path.Combine(folder, "frame_1.png")), Is.EqualTo("new"));
            Assert.That(File.Exists(Path.Combine(folder, "frame.png")), Is.False, "No extra file for the name the user chose.");
            Assert.That(Directory.GetDirectories(folder).Where(path => Path.GetFileName(path).StartsWith(".beutl-output-", StringComparison.Ordinal)), Is.Empty);
        });
    }

    [AvaloniaTest]
    public async Task A_failed_encoder_that_writes_several_files_changes_nothing()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditorWithRectangle("export-sequence-failure");
        string folder = TestShell.NewWorkspace("export-sequence-failure");
        await File.WriteAllTextAsync(Path.Combine(folder, "frame_0.png"), "old");

        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(folder, "frame.png");
        output.SelectedEncoder.Value = new SequenceEncoderExtension(fail: true);
        HeadlessTestHelpers.Settle();

        using var notifications = new NotificationCapture(TestShell.Notifications);
        Exception? failure = null;
        try
        {
            await output.RunAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        Assert.Multiple(() =>
        {
            Assert.That(failure, Is.TypeOf<IOException>());
            Assert.That(File.ReadAllText(Path.Combine(folder, "frame_0.png")), Is.EqualTo("old"));
            Assert.That(File.Exists(Path.Combine(folder, "frame_1.png")), Is.False);
        });
    }

    // Writes a file, reads a frame, which reports the progress, and writes another.
    private sealed class SizedSequenceEncoderExtension : ControllableEncodingExtension
    {
        public Func<string>? ReadSize { get; set; }

        public string? SizeAfterTheFirstFile { get; set; }

        public override IEnumerable<string> SupportExtensions()
        {
            yield return ".png";
        }

        public override EncodingController CreateController(string file) => new SizedSequenceController(file, this);
    }

    private sealed class SizedSequenceController(string outputFile, SizedSequenceEncoderExtension owner) : EncodingController(outputFile)
    {
        private string Frame(int index) => Path.Combine(
            Path.GetDirectoryName(OutputFile)!, $"{Path.GetFileNameWithoutExtension(OutputFile)}_{index}.png");

        public override VideoEncoderSettings VideoSettings { get; } = new();

        public override AudioEncoderSettings AudioSettings { get; } = new();

        // Only frames report the progress then, and the first is read once a file is written.
        public override bool IsAudioEnabled => false;

        public override IReadOnlyList<string> OutputFiles => [Frame(0), Frame(1)];

        public override async ValueTask Encode(
            IFrameProvider frameProvider,
            ISampleProvider sampleProvider,
            CancellationToken cancellationToken)
        {
            await File.WriteAllBytesAsync(Frame(0), new byte[2048], cancellationToken);
            using (await frameProvider.ReadNextFrame())
            {
            }

            owner.SizeAfterTheFirstFile = owner.ReadSize?.Invoke();
            await File.WriteAllBytesAsync(Frame(1), new byte[2048], cancellationToken);
        }
    }

    // The encoder never writes the file the user named, so the size is that of the files it does write.
    [AvaloniaTest]
    public async Task An_encoder_that_writes_several_files_shows_the_size_of_all_of_them()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditorWithRectangle("export-sequence-size");
        string folder = TestShell.NewWorkspace("export-sequence-size");

        using var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(folder, "frame.png");
        var encoder = new SizedSequenceEncoderExtension { ReadSize = () => output.CurrentSize.Value };
        output.SelectedEncoder.Value = encoder;
        HeadlessTestHelpers.Settle();

        using var notifications = new NotificationCapture(TestShell.Notifications);
        await output.RunAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(encoder.SizeAfterTheFirstFile, Is.EqualTo($"{2.0:0.0} KB"), "while writing");
            Assert.That(output.CurrentSize.Value, Is.EqualTo($"{4.0:0.0} KB"), "once published");
        });
    }

    private sealed class ThrowingMp4EncoderExtension : ControllableEncodingExtension
    {
        public static ThrowingMp4EncoderExtension Instance { get; } = new();

        public override IEnumerable<string> SupportExtensions()
        {
            yield return ".mp4";
        }

        public override EncodingController CreateController(string file) => new ThrowingController(file);
    }

    private sealed class ThrowingController(string outputFile) : EncodingController(outputFile)
    {
        public override VideoEncoderSettings VideoSettings { get; } = new();

        public override AudioEncoderSettings AudioSettings { get; } = new();

        public override ValueTask Encode(
            IFrameProvider frameProvider,
            ISampleProvider sampleProvider,
            CancellationToken cancellationToken)
        {
            // Simulate AVERROR_INVALIDDATA from a corrupt input.
            return ValueTask.FromException(new FFmpegWorkerException(
                "FFmpeg error [-1094995529] Invalid data found when processing input",
                ffmpegErrorCode: FFmpegErrorMessageMapper.InvalidDataCode));
        }
    }

    private sealed class CancellableMp4EncoderExtension : ControllableEncodingExtension
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override IEnumerable<string> SupportExtensions()
        {
            yield return ".mp4";
        }

        public override EncodingController CreateController(string file) => new CancellableController(file, Started);
    }

    private sealed class CancellableController(string outputFile, TaskCompletionSource started) : EncodingController(outputFile)
    {

        public override VideoEncoderSettings VideoSettings { get; } = new();

        public override AudioEncoderSettings AudioSettings { get; } = new();

        public override async ValueTask Encode(
            IFrameProvider frameProvider,
            ISampleProvider sampleProvider,
            CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private static IEnumerable<string> Messages(NotificationCapture notifications, NotificationType type)
        => notifications.All.Where(notification => notification.Type == type).Select(notification => notification.Message);

    [AvaloniaTest]
    public async Task Built_in_output_cancellation_cancels_the_shared_execution_task()
    {
        await TestReset.ResetShellAsync();
        TestGpu.RequireAnyDevice();
        EditViewModel editor = await OpenEditorWithRectangle("export-built-in-cancel");
        var extension = new CancellableMp4EncoderExtension();
        var output = new OutputViewModel(editor);
        output.DestinationFile.Value = Path.Combine(TestShell.NewWorkspace("export-built-in-cancel"), "out.mp4");
        output.SelectedEncoder.Value = extension;
        HeadlessTestHelpers.Settle();
        var item = new OutputProfileItem(output, editor, TestShell.Editor.ActiveWorkspace.Value);
        Task execution = StartOutput(item);

        try
        {
            await extension.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            item.Cancel();

            try
            {
                await execution.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
            }

            Assert.Multiple(() =>
            {
                Assert.That(execution.IsCanceled, Is.True);
                Assert.That(output.ProgressText.Value, Is.EqualTo(MessageStrings.Canceled));
                Assert.That(item.IsRunning.Value, Is.False);
            });
            AssertWorkspaceMutationAvailable();
        }
        finally
        {
            item.Cancel();
            try
            {
                await execution.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
            }

            item.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task OutputViewModel_preflight_cancellation_resets_completion_state()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await OpenEditorWithRectangle("export-preflight-cancel");
        using var output = new OutputViewModel(editor);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        try
        {
            await output.RunAsync(cancellation.Token);
            Assert.Fail("The cancelled output preflight unexpectedly completed.");
        }
        catch (OperationCanceledException)
        {
        }

        Assert.That(output.ProgressText.Value, Is.EqualTo(MessageStrings.Canceled));
    }

    [AvaloniaTest]
    public async Task OutputProfileItem_acquires_the_lease_before_context_work_starts()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await OpenEditorWithRectangle("export-lease-before-run");
        bool leaseHeldAtEntry = false;
        var context = new TestOutputContext("export-lease-before-run.scene")
        {
            RunEntered = () => leaseHeldAtEntry = !CanBeginWorkspaceMutation()
        };
        var item = new OutputProfileItem(context, editor, TestShell.Editor.ActiveWorkspace.Value);
        Task execution = StartOutput(item);

        try
        {
            await context.Started.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Multiple(() =>
            {
                Assert.That(leaseHeldAtEntry, Is.True);
                Assert.That(context.RunCount, Is.EqualTo(1));
                Assert.That(item.IsRunning.Value, Is.True);
                Assert.That(editor.IsEnabled.Value, Is.True, "Editing stays possible while an output runs.");
            });
            AssertWorkspaceMutationBlocked();

            context.Finish();
            await execution.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Multiple(() =>
            {
                Assert.That(item.IsRunning.Value, Is.False);
                Assert.That(editor.IsEnabled.Value, Is.True);
            });
            AssertWorkspaceMutationAvailable();

            await StartOutput(item).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(context.RunCount, Is.EqualTo(2));
        }
        finally
        {
            context.Finish();
            await execution.WaitAsync(TimeSpan.FromSeconds(5));
            item.Dispose();
        }
    }

    [AvaloniaTest]
    public async Task OutputProfileItem_does_not_enter_context_when_a_mutation_is_active()
    {
        await TestReset.ResetShellAsync();
        EditViewModel editor = await OpenEditorWithRectangle("export-refused");
        var context = new TestOutputContext("export-refused.scene");
        var item = new OutputProfileItem(context, editor, TestShell.Editor.ActiveWorkspace.Value);
        using IDisposable mutation = TestShell.Editor.ActiveWorkspace.Value.TryBeginWorktreeMutation()!;

        try
        {
            bool started = item.TryStart(out Task? execution);

            Assert.Multiple(() =>
            {
                Assert.That(started, Is.False);
                Assert.That(execution, Is.Null);
                Assert.That(context.RunCount, Is.Zero);
                Assert.That(item.IsRunning.Value, Is.False);
                Assert.That(editor.IsEnabled.Value, Is.True);
