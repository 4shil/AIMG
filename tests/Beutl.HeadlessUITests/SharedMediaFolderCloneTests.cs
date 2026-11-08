using System.Text;
using Avalonia.Headless.NUnit;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.MissingMediaTab;
using Beutl.Graphics;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Models;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using static Beutl.HeadlessUITests.GitTestSupport;
using static Beutl.HeadlessUITests.SharedMediaFolderCloneTestSupport;
using static Beutl.HeadlessUITests.SharedMediaRepositoryServiceTests;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class SharedMediaFolderCloneTests
{
    private static async Task<Notification> WaitForAsync(
        Func<Notification?> find, string message, double seconds = 30)
    {
        await HeadlessTestHelpers.WaitUntilAsync(
            () => find() is not null, TimeSpan.FromSeconds(seconds), message);
        return find()!;
    }

    private static async Task<Notification> ShowFolderNoticeAsync(
        SharedMediaFolderCloneFixture fixture, NotificationCapture notifications)
    {
        fixture.Editor.NotifyMissingMedia();
        await fixture.Editor.WaitForMissingMediaAsync();
        string listedRemote = fixture.Project.ListedSharedMediaFolders["footage"]!;
        string folderMessage = string.Format(
            MissingMediaStrings.SharedMediaFolderMissingWithRemote,
            "footage",
            listedRemote,
            fixture.Footage);
        return await WaitForAsync(
            () => notifications.All.FirstOrDefault(notification => notification.Message == folderMessage),
            "The absent folder notice was not shown.");
    }

    private static void StartNoticeDownload(Notification notice, string destination)
    {
        NotificationAction action = notice.Actions![0];
        Assert.That(action.MenuItems, Is.Not.Null, "The Download action has no destination menu.");
        // A label is the shortened path, or the whole one where two short forms would read the same.
        NotificationAction item = action.MenuItems!.Single(
            item => item.Text == SharedMediaDownloadMenu.FormatDestination(destination) || item.Text == destination);
        Assert.That(item.DismissOnInvoke, Is.False);
        item.Callback();
    }

    [AvaloniaTest]
    public async Task Clone_from_the_notice_clones_the_folder_raises_arrival_reloads_media_and_learns_the_remote()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        string work = Directory.CreateTempSubdirectory("beutl-shared-clone-notice-").FullName;
        var arrived = new List<SharedMediaFolderArrivedEventArgs>();
        void OnArrived(object? sender, SharedMediaFolderArrivedEventArgs e)
        {
            lock (arrived)
                arrived.Add(e);
        }

        try
        {
            string origin = await CreateBareRepositoryAsync(git.GitPath, Path.Combine(work, "origin.git"));
            SharedMediaFolderCloneFixture fixture = await PrepareAsync(
                git.GitPath,
                work,
                "SharedCloneNotice",
                [("logo.png", Png)],
                (scene, editor, footage) =>
                {
                    using (editor.HistoryManager.SuppressRecording())
                        AddImageElement(scene, Path.Combine(footage, "logo.png"));
                },
                gitOrigin: origin,
                listedRemote: origin);
            using var notifications = new NotificationCapture(TestShell.Notifications);
            Service.FolderArrived += OnArrived;
            try
            {
                Notification folderNotice = await ShowFolderNoticeAsync(fixture, notifications);
                Assert.Multiple(() =>
                {
                    Assert.That(folderNotice.Title, Is.EqualTo(Strings.SharedMediaFolder));
                    Assert.That(folderNotice.Actions, Has.Count.EqualTo(2));
                    Assert.That(folderNotice.Actions![0].Text, Is.EqualTo(MissingMediaStrings.CloneFolder));
                    Assert.That(folderNotice.Actions[0].DismissOnInvoke, Is.False);
                    Assert.That(folderNotice.Actions[1].Text, Is.EqualTo(MissingMediaStrings.ChooseFolder));
                    Assert.That(folderNotice.Actions[1].DismissOnInvoke, Is.False);
                });

                StartNoticeDownload(folderNotice, Path.TrimEndingDirectorySeparator(fixture.Footage));
                await HeadlessTestHelpers.WaitUntilAsync(
                    () => Directory.Exists(fixture.Footage)
                        && File.Exists(Path.Combine(fixture.Footage, "logo.png"))
                        && folderNotice.CancellationToken.IsCancellationRequested,
                    TimeSpan.FromSeconds(30),
                    "The cloned folder did not arrive and close the notice.");

                string clonedOrigin = (await RunGitAsync(git.GitPath, fixture.Footage, "remote", "get-url", "origin")).Trim();
                string noticeMessage = string.Format(MissingMediaStrings.CloningFolder, "footage");
                Notification cloningNotice = notifications.All.Single(notification => notification.Message == noticeMessage);
                fixture.Editor.NotifyMissingMedia();
                await fixture.Editor.WaitForMissingMediaAsync();
                HeadlessTestHelpers.Settle();
                IReadOnlyList<MissingMedia> missing = await ((IMediaRepairHost)fixture.Editor)
                    .FindMissingMediaAsync(CancellationToken.None);
                SharedMediaFolderArrivedEventArgs[] arrival;
                lock (arrived)
                    arrival = arrived.ToArray();

                Assert.Multiple(() =>
                {
                    Assert.That(File.ReadAllBytes(Path.Combine(fixture.Footage, "logo.png")), Is.EqualTo(Png));
                    Assert.That(Directory.Exists(Path.Combine(fixture.Footage, ".git")), Is.True);
                    Assert.That(clonedOrigin, Is.EqualTo(origin));
                    Assert.That(folderNotice.CancellationToken.IsCancellationRequested, Is.True);
                    Assert.That(arrival, Has.Length.EqualTo(1));
                    Assert.That(arrival[0].Name, Is.EqualTo("footage"));
                    Assert.That(arrival[0].Location, Is.EqualTo(Path.TrimEndingDirectorySeparator(fixture.Footage)));
                    Assert.That(missing, Is.Empty);
                    Assert.That(notifications.All.Any(notification => notification.Title == MissingMediaStrings.Title), Is.False);
                    Assert.That(cloningNotice.Type, Is.EqualTo(NotificationType.Information));
                    Assert.That(cloningNotice.CancellationToken.IsCancellationRequested, Is.True);
                    Assert.That(Service.Current.GetRemote("footage"), Is.EqualTo(origin));
                });
            }
            finally
            {
                Service.FolderArrived -= OnArrived;
            }
        }
        finally
        {
            await CleanupAsync(work);
        }
    }

    [AvaloniaTest]
    public async Task Closing_the_notice_does_not_stop_a_clone_it_started()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        string work = Directory.CreateTempSubdirectory("beutl-shared-clone-close-").FullName;
        var arrived = new List<SharedMediaFolderArrivedEventArgs>();
        void OnArrived(object? sender, SharedMediaFolderArrivedEventArgs e)
        {
            lock (arrived)
                arrived.Add(e);
        }

        try
        {
            string origin = await CreateBareRepositoryAsync(git.GitPath, Path.Combine(work, "origin.git"));
            SharedMediaFolderCloneFixture fixture = await PrepareAsync(
                git.GitPath,
                work,
                "SharedCloneClose",
                [("logo.png", Png)],
                (scene, editor, footage) =>
                {
                    using (editor.HistoryManager.SuppressRecording())
                        AddImageElement(scene, Path.Combine(footage, "logo.png"));
                },
                gitOrigin: origin,
                listedRemote: origin);
            using var notifications = new NotificationCapture(TestShell.Notifications);
            Service.FolderArrived += OnArrived;
            try
            {
                Notification folderNotice = await ShowFolderNoticeAsync(fixture, notifications);

                StartNoticeDownload(folderNotice, Path.TrimEndingDirectorySeparator(fixture.Footage));
                folderNotice.OnClose?.Invoke();
                Assert.That(folderNotice.CancellationToken.IsCancellationRequested, Is.True);
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                    {
                        lock (arrived)
                            return arrived.Count == 1;
                    },
                    TimeSpan.FromSeconds(30),
                    "The clone stopped when its notice closed.");

                Assert.Multiple(() =>
                {
                    Assert.That(File.ReadAllBytes(Path.Combine(fixture.Footage, "logo.png")), Is.EqualTo(Png));
                    Assert.That(notifications.All.Any(notification => notification.Type == NotificationType.Error), Is.False);
                });
            }
            finally
            {
                Service.FolderArrived -= OnArrived;
            }
        }
        finally
        {
            await CleanupAsync(work);
        }
    }

    [AvaloniaTest]
    public async Task Clone_to_a_chosen_destination_registers_it_and_reloads_the_open_project()
    {
        await using RealGitScope git = await RealGitScope.StartAsync(
            autoCommitOnSave: false,
            autoCommitOnClose: false,
            useLfsWhenAvailable: false);
        string work = Directory.CreateTempSubdirectory("beutl-shared-clone-chosen-").FullName;
        var arrived = new List<SharedMediaFolderArrivedEventArgs>();
        void OnArrived(object? sender, SharedMediaFolderArrivedEventArgs e)
        {
            lock (arrived)
                arrived.Add(e);
        }

        try
        {
            string origin = await CreateBareRepositoryAsync(git.GitPath, Path.Combine(work, "origin.git"));
            SharedMediaFolderCloneFixture fixture = await PrepareAsync(
                git.GitPath,
                work,
                "SharedCloneChosen",
                [("logo.png", Png)],
                (scene, editor, footage) =>
                {
                    using (editor.HistoryManager.SuppressRecording())
                        AddImageElement(scene, Path.Combine(footage, "logo.png"));
                },
                gitOrigin: origin,
                listedRemote: origin);
            string destination = Path.Combine(work, "chosen", "footage");
            SourceImage image = (SourceImage)fixture.Scene.Children.Single().Objects.Single();
            Service.FolderArrived += OnArrived;
            try
            {
                SharedMediaCloneResult result = await Service.CloneAsync(
                    "footage", origin, destination, TestShell.Editor.ApiApplication, CancellationToken.None);
                await HeadlessTestHelpers.WaitUntilAsync(
                    () =>
                    {
                        lock (arrived)
                            return arrived.Count == 1
                                && image.Source.Value?.Uri.LocalPath == Path.Combine(destination, "logo.png");
                    },
                    TimeSpan.FromSeconds(30),
                    "The open project did not load the media from the chosen destination.");
                fixture.Editor.NotifyMissingMedia();
                await fixture.Editor.WaitForMissingMediaAsync();
                HeadlessTestHelpers.Settle();
                IReadOnlyList<MissingMedia> missing = await ((IMediaRepairHost)fixture.Editor)
                    .FindMissingMediaAsync(CancellationToken.None);
                SharedMediaFolderArrivedEventArgs[] arrival;
                lock (arrived)
                    arrival = arrived.ToArray();

                Assert.Multiple(() =>
                {
                    Assert.That(result, Is.EqualTo(new SharedMediaCloneResult.Cloned(destination)));
                    Assert.That(File.ReadAllBytes(Path.Combine(destination, "logo.png")), Is.EqualTo(Png));
                    Assert.That(Service.Current.GetRemote("footage"), Is.EqualTo(origin));
                    Assert.That(TestShell.Configuration.EditorConfig.SharedMediaFolders["footage"],
                        Is.EqualTo(destination));
                    Assert.That(arrival, Has.Length.EqualTo(1));
                    Assert.That(arrival[0].Name, Is.EqualTo("footage"));
                    Assert.That(arrival[0].Location, Is.EqualTo(destination));
                    Assert.That(image.Source.Value!.Uri.LocalPath, Is.EqualTo(Path.Combine(destination, "logo.png")));
                    Assert.That(missing, Is.Empty);
                });
            }
            finally
            {
                Service.FolderArrived -= OnArrived;
            }
