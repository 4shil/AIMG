using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Api.Clients;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Controls.Styling.Themes;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.MissingMediaTab.ViewModels;
using Beutl.Editor.Components.MissingMediaTab.Views;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Language;
using Beutl.Media.Source;
using Beutl.Pages.SettingsPages;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.SettingsPages;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Moq;
using SkiaSharp;
using static Beutl.HeadlessUITests.SharedMediaFolderCloneTestSupport;
using Point = Avalonia.Point;

namespace Beutl.HeadlessUITests;

// Produces PNG captures of the shared media folder UI for manual design review; not a regression test.
[TestFixture, NonParallelizable]
[Explicit("Produces PNG captures for manual design review; not a regression test.")]
public sealed class SharedMediaFolderCaptureTests
{
    [AvaloniaTest]
    public async Task Capture_shared_media_folder_ui()
    {
        ThemeCaptureTests.UseCaptureTheme(ThemeVariant.Dark, BeutlDarkBorderTheme.AccentColor);
        await CaptureSettingsListAndMenuAsync();
        await CaptureSettingsDownloadingAsync();
        await CaptureSettingsFailedAsync();
        await CaptureSettingsMissingCanDownloadAsync();
        await CaptureSettingsLoadingAsync();
        await CaptureSettingsListFailedAsync();
        await CaptureFileBrowserMenuAsync();
        await CaptureFolderNoticeAndMissingMediaTabAsync();
        await CaptureRemoteMismatchAsync();
    }

    private static string CreateCaptureWork(string label)
    {
        string root = Directory.Exists("/tmp") ? "/tmp" : Path.GetTempPath();
        string path = Path.Combine(root, $"b-{label}-{Guid.NewGuid().ToString("N")[..6]}");
        return Directory.CreateDirectory(path).FullName;
    }

    private static GitInstallationLocator CreateCaptureGitLocator(string gitPath)
        => new(new VersionControlConfig { GitExecutablePath = { Value = gitPath } });

    private static async Task<(EditorSettingsPage Page, Window Window)> OpenCaptureSettingsPageAsync(
        EditorSettingsPageViewModel viewModel, Func<bool> ready)
    {
        var page = new EditorSettingsPage { DataContext = viewModel };
        var window = new Window { Content = page, Width = 900, Height = 820 };
        window.Show();
        await HeadlessTestHelpers.WaitUntilAsync(ready, TimeSpan.FromSeconds(10),
            "The settings page did not reach the expected state.");
        HeadlessTestHelpers.Render(3);
        return (page, window);
    }

    private static void CaptureSettingsAtEnd(Window window, EditorSettingsPage page, string name)
    {
        ScrollViewer scroll = page.GetVisualDescendants().OfType<ScrollViewer>().First();
        scroll.ScrollToEnd();
        HeadlessTestHelpers.Render(5);
        ThemeCaptureTests.Capture(window, name);
    }

    private static async Task<(FakeBeutlApi Api, SharedMediaFolderService Service, GlobalConfiguration Configuration,
        string DefaultRoot, string Footage, string Work)> CreateSettingsCaptureContextAsync(
        string prefix, bool withRepositories)
    {
        string work = CreateCaptureWork(prefix);
        FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
        string defaultRoot = Directory.CreateDirectory(Path.Combine(work, "media")).FullName;
        string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
        await File.WriteAllTextAsync(Path.Combine(footage, "clip.png"), "clip");
        var configuration = new GlobalConfiguration();
        if (withRepositories)
        {
            using var gitEnvironment = new IsolatedGitEnvironment();
            string gitPath = GitTestSupport.FindGitOrIgnore();
            string clips = Directory.CreateDirectory(Path.Combine(work, "clips")).FullName;
            await SharedMediaRepositoryServiceTests.InitializeRepositoryAsync(
                gitPath, clips, $"https://beutl.example/api/v3/git/{Guid.NewGuid():D}.git");
            await SharedMediaRepositoryServiceTests.CommitAsync(
                gitPath, clips, "existing.png", "existing\n", "initial");
            await SharedMediaRepositoryServiceTests.SetUpstreamAsync(gitPath, clips);
            configuration.EditorConfig.SharedMediaFolders["clips"] = clips;
            configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
            var service = new SharedMediaFolderService(
                configuration.EditorConfig, CreateCaptureGitLocator(gitPath), defaultRoot);
            await service.RefreshRemotesAsync(CancellationToken.None);
            return (api, service, configuration, defaultRoot, footage, work);
        }

        configuration.EditorConfig.SharedMediaFolders["footage"] = footage;
        return (api, new SharedMediaFolderService(
            configuration.EditorConfig, installation: null, defaultRoot), configuration, defaultRoot, footage, work);
    }

    private static async Task CaptureSettingsListAndMenuAsync()
    {
        (FakeBeutlApi api, SharedMediaFolderService service, GlobalConfiguration configuration,
            string defaultRoot, string footage, string work) = await CreateSettingsCaptureContextAsync(
                "sl", withRepositories: true);
        try
        {
            using var serviceScope = service;
            using var viewModel = new EditorSettingsPageViewModel(
                configuration, service, api.Application, requestIdentity: null, notifications: null);
            GitRepositorySummary bRoll = CaptureRepository("b-roll");
            GitRepositorySummary interviews = CaptureRepository("interviews");
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
            {
                Interlocked.Increment(ref listCalls);
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([bRoll, interviews]);
            };
            (EditorSettingsPage page, Window window) = await OpenCaptureSettingsPageAsync(
                viewModel,
                () => Volatile.Read(ref listCalls) == 1
                    && viewModel.HostedListState.Value is HostedListState.Idle
                    && viewModel.HostedMediaFolderRows.Count == 2);
            try
            {
                Assert.Multiple(() =>
                {
                    Assert.That(viewModel.SharedMediaFolderRows.Select(row => row.Name),
                        Is.EqualTo(new[] { "clips", "footage" }));
                    Assert.That(viewModel.SharedMediaFolderRows[0].RepositoryText,
                        Is.EqualTo(SettingsStrings.SharedMediaFolder_SyncedWithHostedGit));
                    Assert.That(viewModel.HostedMediaFolderRows.Select(row => row.Name),
                        Is.EqualTo(new[] { "b-roll", "interviews" }));
                });
                CaptureSettingsAtEnd(window, page, "shared-media-folder-settings-list.png");

                OptionsDisplayItem hostedRow = page.GetVisualDescendants().OfType<OptionsDisplayItem>()
                    .Single(row => row.DataContext is HostedMediaFolderRowViewModel item && item.Name == "b-roll");
                hostedRow.BringIntoView();
                HeadlessTestHelpers.Render(3);
                DropDownButton button = hostedRow.ActionButton!.GetVisualDescendants().OfType<DropDownButton>()
                    .Single(item => item.Flyout is FAMenuFlyout);
                var menu = (FAMenuFlyout)button.Flyout!;
                menu.ShowAt(button);
                HeadlessTestHelpers.Render(5);
                Assert.Multiple(() =>
                {
                    Assert.That(menu.IsOpen, Is.True, "The hosted download menu did not open.");
                    Assert.That(menu.Items.OfType<FAMenuFlyoutItem>().First().Text,
                        Is.EqualTo(Strings.SharedMediaFolder_DownloadTo));
                    Assert.That(menu.Items.OfType<FAMenuFlyoutItem>().Any(
                        item => item.Tag is string), Is.True);
                });
                ThemeCaptureTests.Capture(window, "shared-media-folder-settings-menu.png");
                menu.Hide();
                HeadlessTestHelpers.Render(3);
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            await api.DisposeAsync();
            TestFolders.Delete(work);
        }
    }

    private static async Task CaptureSettingsDownloadingAsync()
    {
        (FakeBeutlApi api, SharedMediaFolderService service, GlobalConfiguration configuration,
            string defaultRoot, string footage, string work) = await CreateSettingsCaptureContextAsync(
                "sdl", withRepositories: true);
        try
        {
            using var serviceScope = service;
            using var viewModel = new EditorSettingsPageViewModel(
                configuration, service, api.Application, requestIdentity: null, notifications: null);
            GitRepositorySummary bRoll = CaptureRepository("b-roll");
            GitRepositorySummary interviews = CaptureRepository("interviews");
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
            {
                Interlocked.Increment(ref listCalls);
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([bRoll, interviews]);
            };
            (EditorSettingsPage page, Window window) = await OpenCaptureSettingsPageAsync(
                viewModel,
                () => Volatile.Read(ref listCalls) == 1
                    && viewModel.HostedListState.Value is HostedListState.Idle
                    && viewModel.HostedMediaFolderRows.Count == 2);
            try
            {
                var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                string destination = Path.Combine(defaultRoot, "b-roll");
                Task<SharedMediaCloneResult> download = service.CloneWithOverrideAsync(
                    "b-roll",
                    bRoll.Url,
                    destination,
                    api.Application,
                    async (_, _, target, progress, _, cancellationToken) =>
                    {
                        progress.Report("Receiving objects:  42% (42/100), 12.00 MiB | 2.00 MiB/s");
                        await gate.Task.WaitAsync(cancellationToken);
                        Directory.CreateDirectory(target);
                        return new SharedMediaCloneResult.Cloned(target);
                    },
                    CancellationToken.None);
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => viewModel.HostedMediaFolderRows.Any(row =>
                        row.Name == "b-roll" && row.IsDownloading && row.Percentage == 42),
                    TimeSpan.FromSeconds(10),
                    "The hosted row did not show 42% progress.");
                Assert.That(viewModel.HostedMediaFolderRows.Single(row => row.Name == "b-roll").ProgressText,
                    Does.StartWith("Receiving objects"));
                // The bar animates its value in real time, which frame ticks alone do not advance.
                await Task.Delay(TimeSpan.FromSeconds(1));
                HeadlessTestHelpers.Render(3);
                CaptureSettingsAtEnd(window, page, "shared-media-folder-settings-downloading.png");
                gate.SetResult();
                await download.WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            await api.DisposeAsync();
            TestFolders.Delete(work);
        }
    }

    private static async Task CaptureSettingsFailedAsync()
    {
        (FakeBeutlApi api, SharedMediaFolderService service, GlobalConfiguration configuration,
            string defaultRoot, string footage, string work) = await CreateSettingsCaptureContextAsync(
                "sf", withRepositories: true);
        try
        {
            using var serviceScope = service;
            using var viewModel = new EditorSettingsPageViewModel(
                configuration, service, api.Application, requestIdentity: null, notifications: null);
            GitRepositorySummary bRoll = CaptureRepository("b-roll");
            GitRepositorySummary interviews = CaptureRepository("interviews");
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
            {
                Interlocked.Increment(ref listCalls);
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>([bRoll, interviews]);
            };
            viewModel.CloneHostedMediaFolderForTesting = (_, _, _, _, _) =>
                Task.FromResult<SharedMediaCloneResult>(
                    new SharedMediaCloneResult.Failed("The remote repository could not be reached."));
            (EditorSettingsPage page, Window window) = await OpenCaptureSettingsPageAsync(
                viewModel,
                () => Volatile.Read(ref listCalls) == 1
                    && viewModel.HostedListState.Value is HostedListState.Idle
                    && viewModel.HostedMediaFolderRows.Count == 2);
            try
            {
                await viewModel.DownloadAsync(
                    viewModel.HostedMediaFolderRows.Single(row => row.Name == "b-roll"),
                    Path.Combine(defaultRoot, "b-roll"));
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => viewModel.HostedMediaFolderRows.Any(row => row.Name == "b-roll" && row.FailureText is not null),
                    TimeSpan.FromSeconds(10),
                    "The hosted row did not show the failure.");
                CaptureSettingsAtEnd(window, page, "shared-media-folder-settings-failed.png");
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            await api.DisposeAsync();
            TestFolders.Delete(work);
        }
    }

    private static async Task CaptureSettingsMissingCanDownloadAsync()
    {
        await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
        string work = CreateCaptureWork("sm");
        try
        {
            string defaultRoot = Directory.CreateDirectory(Path.Combine(work, "media")).FullName;
            string missingFootage = Path.Combine(work, "missing", "footage");
            var configuration = new GlobalConfiguration();
            configuration.EditorConfig.SharedMediaFolders["footage"] = missingFootage;
            using var service = new SharedMediaFolderService(
                configuration.EditorConfig, installation: null, defaultRoot);
            using var viewModel = new EditorSettingsPageViewModel(
                configuration, service, api.Application, requestIdentity: null, notifications: null);
            int listCalls = 0;
            viewModel.ListHostedMediaFoldersForTesting = (_, _) =>
            {
                Interlocked.Increment(ref listCalls);
                return Task.FromResult<IReadOnlyList<GitRepositorySummary>>(
                    [CaptureRepository("footage")]);
            };
            (EditorSettingsPage page, Window window) = await OpenCaptureSettingsPageAsync(
                viewModel,
                () => Volatile.Read(ref listCalls) == 1
                    && viewModel.HostedListState.Value is HostedListState.Idle
                    && viewModel.SharedMediaFolderRows.Any(row => row.Name == "footage" && row.CanDownload));
            try
            {
                CaptureSettingsAtEnd(window, page, "shared-media-folder-settings-missing-can-download.png");
            }
            finally
            {
                window.Close();
            }
        }
        finally
        {
            TestFolders.Delete(work);
        }
    }

    private static async Task CaptureSettingsLoadingAsync()
    {
        await using FakeBeutlApi api = await FakeBeutlApi.CreateSignedInAsync();
        string work = CreateCaptureWork("slo");
        try
        {
            string defaultRoot = Directory.CreateDirectory(Path.Combine(work, "media")).FullName;
            string footage = Directory.CreateDirectory(Path.Combine(work, "footage")).FullName;
