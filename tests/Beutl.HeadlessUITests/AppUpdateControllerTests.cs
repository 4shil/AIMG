using System.Net;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Api;
using Beutl.Api.Clients;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.Services;
using Beutl.Services.StartupTasks;
using Beutl.Testing.Headless;
using Beutl.Utilities;
using Beutl.ViewModels.Dialogs;
using Beutl.Views;
using Beutl.Views.Dialogs;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.Time.Testing;

namespace Beutl.HeadlessUITests;

// An update prepares behind the editor and comes back with what the user can do next.
[TestFixture, NonParallelizable]
public sealed class AppUpdateControllerTests
{
    private readonly List<Notification> _shown = [];
    private INotificationService _notifications = null!;
    private string _fileName = null!;

    // onUIThread, when given, records for each notification whether it was shown from the UI thread.
    private sealed class RecordingHandler(List<Notification> shown, List<bool>? onUIThread = null) : INotificationServiceHandler
    {
        public void Show(Notification notification)
        {
            onUIThread?.Add(Avalonia.Threading.Dispatcher.UIThread.CheckAccess());
            shown.Add(notification);
        }
    }

    [SetUp]
    public void SetUp()
    {
        _shown.Clear();
        _notifications = new NotificationService(new RecordingHandler(_shown));
        _fileName = "beutl-test-update-" + Guid.NewGuid().ToString("N") + ".bin";
    }

    [TearDown]
    public void TearDown()
    {
        string file = Path.Combine(BeutlEnvironment.GetHomeDirectoryPath(), "tmp", "download", _fileName);
        if (File.Exists(file)) File.Delete(file);
    }

    private AppUpdateResponse Update(string? url = null, bool mustLatest = false, bool hasDownload = true) => new()
    {
        LatestVersion = "2.0.0",
        Url = url,
        DownloadUrl = hasDownload ? "https://downloads.example.test/" + _fileName : null,
        IsLatest = false,
        MustLatest = mustLatest,
    };

    // The installer type needs no unpacking, so it is ready as soon as it has downloaded.
    private static UpdateDialogViewModel ViewModel(
        AppUpdateResponse update, HttpMessageHandler handler, string type = "installer", Func<bool>? claimUpdateFolders = null,
        Func<string, CancellationToken, Task<int>>? prepareExtensions = null, FlatpakUpdater? flatpak = null, TimeProvider? timeProvider = null)
        => new(update, TestShell.Configuration.UpdateConfig, flatpak != null, flatpak, httpClient: new HttpClient(handler), loadMetadata: () => Task.FromResult<AssetMetadataJson?>(new AssetMetadataJson
        {
            Id = "test",
            OS = "test",
            Arch = "test",
            Version = "2.0.0",
            Standalone = "false",
            Type = type,
        }), claimUpdateFolders: claimUpdateFolders, prepareExtensions: prepareExtensions, timeProvider: timeProvider);

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task Stalled_extension_preparation_leaves_the_app_update_installable_unless_canceled(bool flatpak, bool cancelUpdate)
    {
        if (flatpak && OperatingSystem.IsWindows()) Assert.Ignore("Flatpak uses Unix paths.");
        var clock = new FakeTimeProvider();
        var reading = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRead = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var setting = TestShell.Configuration.UpdateConfig.ExtensionUpdates;
        var previous = setting.Value;
        var updater = flatpak ? new FlatpakUpdater($"""
            [Instance]
            arch=x86_64
            branch=master
            app-path=/app/files
            instance-path={BeutlEnvironment.GetHomeDirectoryPath()}
            """) : null;
        var vm = ViewModel(Update(), new Handler(HttpStatusCode.OK), flatpak: updater, timeProvider: clock,
            prepareExtensions: (_, token) =>
            {
                reading.SetResult(token);
                return finishRead.Task;
            });
        try
        {
            setting.Value = ExtensionUpdateMode.WithAppUpdate;
            vm.Start();
            CancellationToken transfer = await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromSeconds(29));
            Assert.That(transfer.IsCancellationRequested, Is.False);
            Assert.That(vm.Phase.Value, Is.EqualTo(AppUpdatePhase.Preparing));
            if (cancelUpdate) vm.Cancel();
            else clock.Advance(TimeSpan.FromSeconds(1));

            if (cancelUpdate)
            {
                await vm.UpdateTask!.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.That(vm.Phase.Value, Is.EqualTo(AppUpdatePhase.Canceled));
            }
            else
            {
                await HeadlessTestHelpers.WaitUntilAsync(() => vm.Phase.Value == AppUpdatePhase.Ready, TimeSpan.FromSeconds(2));
                Assert.That(vm.IsPrimaryButtonEnabled.Value, Is.True);
            }
            Assert.That(transfer.IsCancellationRequested, Is.True);
            Assert.That(vm.CancellationToken.IsCancellationRequested, Is.EqualTo(cancelUpdate));
            Assert.That(vm.IncludedExtensions, Is.Null);
        }
        finally
        {
            vm.Cancel();
            finishRead.TrySetResult(1);
            if (vm.UpdateTask != null) await vm.UpdateTask;
            setting.Value = previous;
        }
    }

    [AvaloniaTest]
    [TestCase(ExtensionUpdateMode.NotifyOnly, 3, false)]
    [TestCase(ExtensionUpdateMode.WithAppUpdate, 3, true)]
    [TestCase(ExtensionUpdateMode.Always, 0, false)]
    public async Task Ready_update_includes_only_prepared_extensions(ExtensionUpdateMode mode, int count, bool showCount)
    {
        var setting = TestShell.Configuration.UpdateConfig.ExtensionUpdates;
        ExtensionUpdateMode previous = setting.Value;
        try
        {
            setting.Value = mode;
            string? requestedHost = null;
            UpdateDialogViewModel? vm = null;
            var controller = new AppUpdateController(update =>
                vm = ViewModel(update, new Handler(HttpStatusCode.OK), prepareExtensions: (version, _) =>
                {
                    requestedHost = version;
                    return Task.FromResult(count);
                }), _notifications);
            controller.StartInBackground(Update(mustLatest: true));
            await vm!.UpdateTask!;
            HeadlessTestHelpers.Settle();
            string? summary = showCount ? string.Format(MessageStrings.ExtensionUpdatesIncluded, count) : null;
            Assert.That(requestedHost, Is.EqualTo(mode == ExtensionUpdateMode.NotifyOnly ? null : "2.0.0"));
            Assert.That(vm.IncludedExtensions, Is.EqualTo(summary));
            string message = "Beutl 2.0.0" + Environment.NewLine + MessageStrings.UpgradeRequired;
            Assert.That(_shown.Single(n => n.Title == MessageStrings.UpdateReady_Title).Message,
                Is.EqualTo(showCount ? message + Environment.NewLine + summary : message));

            if (showCount)
            {
                var window = new Window { Width = 720, Height = 400 };
                window.Show();
                var dialog = new UpdateDialog { DataContext = vm };
                Task closed = dialog.ShowAsync(window);
                try
                {
                    HeadlessTestHelpers.Render(3);
                    Assert.That(dialog.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == summary), Is.True);
                    HeadlessCapture.SaveIfRequested(window, "extension-updates", "ready");
                    setting.Value = ExtensionUpdateMode.NotifyOnly;
                    HeadlessTestHelpers.Render();
                    Assert.That(dialog.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible && t.Text == summary), Is.False);
                }
                finally
                {
                    dialog.Hide();
                    await closed;
                    window.Close();
                }
            }
        }
        finally
        {
            setting.Value = previous;
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task WithAutoDownloadOffTheUserCanDownloadAndThenChooseWhenToInstall(bool mustLatest)
    {
        UpdateDialogViewModel? vm = null;
        var controller = new AppUpdateController(update => vm = ViewModel(update, new Handler(HttpStatusCode.OK)), _notifications);

        await CheckForUpdatesTask.HandleUpdateCheckAsync(null, Update(mustLatest: mustLatest), controller, _notifications);
        Assert.That(vm, Is.Null);
        Notification available = _shown.Single();
        Assert.That(available.Title, Is.EqualTo(mustLatest ? MessageStrings.UpgradeRequired : MessageStrings.NewVersionAvailable));
        available.Actions!.Single(action => action.Text == MessageStrings.UpdateAction_Download).Callback();
        await vm!.UpdateTask!.WaitAsync(TimeSpan.FromSeconds(5));
        HeadlessTestHelpers.Settle();

        Notification ready = _shown[^1];
        Assert.Multiple(() =>
        {
            Assert.That(ready.Title, Is.EqualTo(MessageStrings.UpdateReady_Title));
            Assert.That(ready.Actions!.Select(action => action.Text), Is.EqualTo(new[]
            {
                MessageStrings.UpdateAction_RestartAndUpdate, MessageStrings.UpdateAction_UpdateOnQuit, MessageStrings.ReleaseNotes,
            }));
        });
    }

    // An update found at startup downloads without asking when the settings allow it. Downloading asks for nothing, so
    // its notice is as brief as any other and gives way to the notification that asks for a decision.
    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task AnUpdateFoundAtStartupDownloadsUnaskedWithABriefNotice(bool mustLatest)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UpdateDialogViewModel? vm = null;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        _notifications = new NotificationService(new NotificationServiceHandler(() => view));
        var controller = new AppUpdateController(
            update => vm = ViewModel(update, new Handler(release.Task, HttpStatusCode.OK)), _notifications,
            downloadsAutomatically: () => true);

        var window = new Window { Width = 1000, Height = 600 };
        try
        {
            window.Show();
            window.Content = view;
            await CheckForUpdatesTask.HandleUpdateCheckAsync(null, Update(mustLatest: mustLatest), controller, _notifications)
                .WaitAsync(TimeSpan.FromSeconds(5));

            async Task<Notification> VisibleNotice(string title)
            {
                await HeadlessTestHelpers.WaitUntilAsync(() =>
                {
                    HeadlessTestHelpers.Render();
                    return view.NotificationPanel.Children is [FAInfoBar { Opacity: > 0.99 } bar] && bar.Title == title;
                });
                return (Notification)view.NotificationPanel.Children.Single().DataContext!;
            }

            Notification downloading = await VisibleNotice(MessageStrings.UpdateDownloading_Title);
            HeadlessCapture.SaveIfRequested(view, nameof(AppUpdateControllerTests), $"downloading-required-{mustLatest}");
            string message = mustLatest ? $"Beutl 2.0.0{Environment.NewLine}{MessageStrings.UpgradeRequired}" : "Beutl 2.0.0";
            Assert.Multiple(() =>
            {
                Assert.That(downloading.Message, Is.EqualTo(message));
                Assert.That(downloading.Type, Is.EqualTo(NotificationType.Information));
                Assert.That(downloading.Expiration, Is.Null);
                Assert.That(downloading.Actions!.Select(action => action.Text), Is.EqualTo(new[] { MessageStrings.ReleaseNotes }));
                Assert.That(downloading.CancellationToken.IsCancellationRequested, Is.False);
            });

            release.SetResult();
            await vm!.UpdateTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Notification ready = await VisibleNotice(MessageStrings.UpdateReady_Title);
            Assert.That(ready.Message, Is.EqualTo(message));
            Assert.That(downloading.CancellationToken.IsCancellationRequested, Is.True);
            Assert.That(view.HiddenNotificationPanel.Children, Is.Empty);
            HeadlessCapture.SaveIfRequested(view, nameof(AppUpdateControllerTests), $"ready-required-{mustLatest}");
        }
        finally
        {
            vm?.Cancel();
            release.TrySetResult();
            if (vm?.UpdateTask is { } task) await task;
            view.DataContext = null;
            window.Close();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task AReleaseWithoutADownloadOffersItsReleasePage(bool legacy)
    {
        var controller = new AppUpdateController(
            _ => throw new AssertionException("There is no file to download."), _notifications, downloadsAutomatically: () => true);
        AppUpdateResponse update = Update("https://example.test/releases/2.0.0", hasDownload: false);
        var v1 = new CheckForUpdatesResponse { LatestVersion = update.LatestVersion, Url = update.Url!, IsLatest = false, MustLatest = false };

        await CheckForUpdatesTask.HandleUpdateCheckAsync(legacy ? v1 : null, legacy ? null : update, controller, _notifications);
        Notification notice = _shown.Single();
        Assert.That(notice.Title, Is.EqualTo(MessageStrings.NewVersionAvailable));
