using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Api;
using Beutl.Editor;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.ExtensionsPages;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// What must not miss the projects of another window: the checks before files change, go, or are offered as unused,
// package changes, and everything that opens a project (#5303).
[TestFixture, NonParallelizable]
public sealed class MultiWindowGuardTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [AvaloniaTest]
    public async Task A_file_only_the_project_of_the_other_window_uses_is_in_use()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        ProjectSession owner = await TwoMainWindows.OpenProjectAsync(windows.First, TwoMainWindows.WriteProject("owner"));
        string resources = new ProjectAssetPaths(owner.Project).Resources;
        string saved = TwoMainWindows.WriteImage(resources, "saved.png");
        string unsaved = TwoMainWindows.WriteImage(resources, "unsaved.png");
        string history = TwoMainWindows.WriteImage(resources, "history.png");
        string background = TwoMainWindows.WriteImage(resources, "background.png");
        string standalone = TwoMainWindows.WriteImage(resources, "standalone.png");
        string unused = TwoMainWindows.WriteImage(resources, "unused.png");
        EditorService files = windows.First.EditorService;
        Assert.That(files.IsFileInUse(saved, isDirectory: false), Is.False, "Nothing uses it yet.");

        await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("user-background"));
        TwoMainWindows.AddImage(TwoMainWindows.EditorOf(windows.Second).Scene, background);
        await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("user"));
        EditViewModel editor = TwoMainWindows.EditorOf(windows.Second);
        TwoMainWindows.AddImage(editor.Scene, saved);
        editor.HistoryManager.Commit();
        await windows.Second.MenuBar.SaveAll.ExecuteAsync();
        TwoMainWindows.AddImage(editor.Scene, unsaved);
        Element removed = TwoMainWindows.AddImage(editor.Scene, history);
        editor.HistoryManager.Commit();
        editor.Scene.Children.Remove(removed);
        editor.HistoryManager.Commit();

        Assert.Multiple(() =>
        {
            Assert.That(files.IsFileInUse(saved, isDirectory: false), Is.True);
            Assert.That(files.IsFileInUse(unsaved, isDirectory: false), Is.True, "The edit that uses it is not saved.");
            Assert.That(files.IsFileInUse(background, isDirectory: false), Is.True);
            Assert.That(files.IsFileInUse(resources, isDirectory: true), Is.True);
            Assert.That(files.IsFileInUse(unused, isDirectory: false), Is.False);
        });

        ProjectAssetPreview preview = await files.ProjectAssets!.PreviewAsync(owner.Project, CancellationToken.None);
        Assert.That(preview.Unused.Select(item => (item.Path, item.Issue)), Is.EquivalentTo(new[]
        {
            (history, (ProjectAssetIssue?)ProjectAssetIssue.EditHistory),
            (standalone, null),
            (unused, null),
        }));

        // A project that a transition has closed goes on using its files, as it is about to come back.
        await using (ProjectService.ProjectTransitionScope transition =
                     await windows.Second.ProjectService.BeginVersionControlTransitionAsync(this, CancellationToken.None))
        {
            string file = windows.Second.ProjectService.CurrentProject.Value!.Uri!.LocalPath;
            await transition.CloseProjectAsync();
            Assert.That(files.IsFileInUse(saved, isDirectory: false), Is.True);
            Assert.That(windows.Second.EditorService.IsFileInUse(saved, isDirectory: false), Is.False,
                "In its own window it is closed, as a rename of its files expects.");
            await transition.OpenProjectAsync(file);
        }

        // A window can also have a scene open outside any project.
        await windows.Second.ProjectService.CloseAllProjectsAsync();
        HeadlessTestHelpers.Settle();
        string scene = Path.ChangeExtension(TwoMainWindows.WriteProject("outside"), null);
        windows.Second.MenuBar.OpenFileCore(Path.Combine(scene, "outside.scene"));
        HeadlessTestHelpers.Settle();
        TwoMainWindows.AddImage(TwoMainWindows.EditorOf(windows.Second).Scene, standalone);
        Assert.That(files.IsFileInUse(standalone, isDirectory: false), Is.True);
        preview = await files.ProjectAssets!.PreviewAsync(owner.Project, CancellationToken.None);
        Assert.That(preview.Unused.Select(item => item.Path), Does.Not.Contain(standalone));
    }

    // The project on its way uses the very file that is about to go. The clean-up looks once it is loaded, and finds
    // that its plan is out of date.
    [AvaloniaTest]
    public async Task Cleaning_up_assets_waits_for_a_project_the_other_window_is_opening()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string user = TwoMainWindows.WriteProject("user");
        ProjectSession owner = await TwoMainWindows.OpenProjectAsync(windows.First, TwoMainWindows.WriteProject("owner"));
        string image = TwoMainWindows.WriteImage(new ProjectAssetPaths(owner.Project).Resources, "wanted.png");
        await TwoMainWindows.OpenProjectAsync(windows.Second, user);
        TwoMainWindows.AddImage(TwoMainWindows.EditorOf(windows.Second).Scene, image);
        await windows.Second.MenuBar.SaveAll.ExecuteAsync();
        await windows.Second.ProjectService.CloseProjectAsync();
        HeadlessTestHelpers.Settle();
        ProjectAssetCoordinator assets = windows.First.EditorService.ProjectAssets!;
        ProjectAssetPreview preview = await assets.PreviewAsync(owner.Project, CancellationToken.None);
        ProjectAssetItem item = preview.Unused.Single(entry => entry.Path == image);
        Assert.That(item.CanApply(ProjectAssetAction.Quarantine), Is.True, "No loaded project uses it.");
        TwoMainWindows.HeldOpening opening = await windows.HoldOpeningAsync(windows.Second, user);

        Task apply = assets.ApplyAsync(owner.Project, preview, ProjectAssetAction.Quarantine, [item], CancellationToken.None);
        HeadlessTestHelpers.Settle();
        Assert.That(apply.IsCompleted, Is.False);
        Assert.That(File.Exists(image), Is.True);

        Assert.That(await opening.ReleaseAsync(), Is.Not.Null);
        await Assert.ThrowsAsync<ProjectAssetPlanChangedException>(async () => await apply.WaitAsync(s_timeout));
        Assert.That(File.Exists(image), Is.True);
    }

    [AvaloniaTest]
    public async Task While_assets_are_cleaned_up_the_other_window_opens_no_project_and_takes_no_edit()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        ProjectService other = windows.Second.ProjectService;
        string file = TwoMainWindows.WriteProject("opened-later");
        ProjectSession owner = await TwoMainWindows.OpenProjectAsync(windows.First, TwoMainWindows.WriteProject("owner"));
        string image = TwoMainWindows.WriteImage(new ProjectAssetPaths(owner.Project).Resources, "unused.png");
        ProjectSession shown = await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.WriteProject("shown"));
        EditViewModel editor = TwoMainWindows.EditorOf(windows.Second);
        ProjectAssetCoordinator assets = windows.First.EditorService.ProjectAssets!;
        ProjectAssetPreview preview = await assets.PreviewAsync(owner.Project, CancellationToken.None);
        Task<ProjectSession?>? opening = null;
        bool? waits = null, editable = null, opensFiles = null;
        // Raised once the files have moved, before anything is let go of.
        assets.AssetsChanged += () =>
        {
            opening = other.EnsureSessionAsync(file);
            waits = !opening.IsCompleted && other.CurrentTransition is null;
            editable = editor.IsEnabled.Value || new EditViewModelLiveBinding(editor).IsAlive;
            using IDisposable? open = windows.Second.EditorService.TryBeginEditorFileOpen();
            opensFiles = open is not null;
        };

        await assets.ApplyAsync(owner.Project, preview, ProjectAssetAction.Quarantine,
            [preview.Unused.Single(entry => entry.Path == image)], CancellationToken.None).WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(image), Is.False);
            Assert.That(waits, Is.True);
            Assert.That(editable, Is.False);
            Assert.That(opensFiles, Is.False);
        });
        ProjectSession? opened = await opening!.WaitAsync(s_timeout);
        Assert.Multiple(() =>
        {
            Assert.That(opened?.IsAt(file), Is.True, "It opens once the clean-up is over.");
            Assert.That(other.Sessions.Sessions, Is.EqualTo(new[] { shown, opened }));
            Assert.That(editor.IsEnabled.Value, Is.True);
        });
    }

    // Each of the two windows would keep the other one waiting if a project that is being opened waited for a clean-up.
    [AvaloniaTest]
    public async Task Two_windows_that_clean_up_while_both_are_asked_for_a_project_get_through()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        using var cancellation = new CancellationTokenSource();
        var cleanUps = new List<Func<Task>>();
        foreach ((MainViewModel window, string name) in new[] { (windows.First, "first"), (windows.Second, "second") })
        {
            ProjectSession owner = await TwoMainWindows.OpenProjectAsync(window, TwoMainWindows.WriteProject($"{name}-owner"));
            string image = TwoMainWindows.WriteImage(new ProjectAssetPaths(owner.Project).Resources, "unused.png");
            ProjectAssetCoordinator assets = window.EditorService.ProjectAssets!;
            ProjectAssetPreview preview = await assets.PreviewAsync(owner.Project, CancellationToken.None);
            ProjectAssetItem item = preview.Unused.Single(entry => entry.Path == image);
            cleanUps.Add(() => assets.ApplyAsync(
                owner.Project, preview, ProjectAssetAction.Quarantine, [item], cancellation.Token));
        }

        string[] files = [TwoMainWindows.WriteProject("first-next"), TwoMainWindows.WriteProject("second-next")];
        Task[] work =
        [
            .. cleanUps.Select(cleanUp => cleanUp()),
            windows.First.ProjectService.EnsureSessionAsync(files[0]),
            windows.Second.ProjectService.EnsureSessionAsync(files[1]),
        ];
        try
        {
            Assert.That(work.Select(task => task.IsCompleted), Is.All.False);
            await Task.WhenAll(work).WaitAsync(s_timeout);
        }
        finally
        {
            // Windows that do wait for each other could not close either.
            cancellation.Cancel();
        }

        Assert.Multiple(() =>
        {
            Assert.That(windows.First.ProjectService.Sessions.ActiveSession.Value?.IsAt(files[0]), Is.True);
            Assert.That(windows.Second.ProjectService.Sessions.ActiveSession.Value?.IsAt(files[1]), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_project_or_a_scene_of_the_other_window_is_neither_deleted_nor_renamed()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string file = TwoMainWindows.WriteProject("theirs");
        ProjectSession theirs = await TwoMainWindows.OpenProjectAsync(windows.First, file);
        int asked = 0;
        windows.Second.ProjectDiskDeletion.ConfirmAsync = _ =>
        {
            asked++;
            return Task.FromResult(FAContentDialogResult.Primary);
        };
        windows.Second.ProjectDiskRename.PromptNewNameAsync = _ =>
        {
            asked++;
            return Task.FromResult<string?>("renamed");
        };
        windows.Second.SceneDiskRename.PromptNewNameAsync = _ => Task.FromResult<string?>("renamed");
        var messages = new List<string>();
        using var notifications = new NotificationCapture(TestShell.Notifications, shown => messages.Add(shown.Message));

        await windows.Second.ProjectDiskDeletion.DeleteAsync(file);
        RecentProjectItem entry = windows.Second.ProjectList.Items.Single(item => item.FullName == file);
        await windows.Second.ProjectList.DeleteFromDiskAsync(entry);
        Assert.That(await windows.Second.ProjectDiskRename.RenameAsync(file), Is.Null);
        Assert.Multiple(() =>
        {
            Assert.That(asked, Is.Zero, "There is nothing to decide.");
            Assert.That(messages, Is.EqualTo(new[]
            {
                MessageStrings.ProjectInUseCannotDeleteFromDisk,
                MessageStrings.ProjectInUseCannotDeleteFromDisk,
                MessageStrings.ProjectInUseCannotRename,
            }));
            Assert.That(File.Exists(file), Is.True);
        });

        // A second project of the folder has the same scene, which the first window is editing.
        ProjectSession own = await TwoMainWindows.OpenProjectAsync(windows.Second, TwoMainWindows.CopyProject(file, "alternate"));
        Scene scene = own.Project.Items.OfType<Scene>().Single();
        messages.Clear();
        Assert.That(await windows.Second.SceneDiskRename.RenameAsync(own.Project, scene).WaitAsync(s_timeout), Is.Null);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(messages, Is.EqualTo(new[] { MessageStrings.SceneInUseCannotRename }));
            Assert.That(File.Exists(scene.Uri!.LocalPath), Is.True);
            Assert.That(windows.Second.ProjectService.Sessions.ActiveSession.Value?.FilePath, Is.EqualTo(own.FilePath), "It is open again.");
            Assert.That(windows.First.ProjectService.Sessions.ActiveSession.Value, Is.SameAs(theirs));
        });
    }

    // The question was answered while the other window was opening the project. The deletion looks again once it is
    // loaded.
    [AvaloniaTest]
    public async Task A_project_the_other_window_is_opening_is_not_deleted()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        string file = TwoMainWindows.WriteProject("on-its-way");
        TwoMainWindows.HeldOpening opening = await windows.HoldOpeningAsync(windows.First, file);
        windows.Second.ProjectDiskDeletion.ConfirmAsync = _ => Task.FromResult(FAContentDialogResult.Primary);
        using var notifications = new NotificationCapture(TestShell.Notifications);

        Task deletion = windows.Second.ProjectDiskDeletion.DeleteAsync(file);
        await HeadlessTestHelpers.WaitUntilAsync(() => windows.Second.ProjectService.CurrentTransition is not null, s_timeout);
        HeadlessTestHelpers.Settle();
        Assert.That(deletion.IsCompleted, Is.False);

        Assert.That(await opening.ReleaseAsync(), Is.Not.Null);
        await deletion.WaitAsync(s_timeout);

        Assert.Multiple(() =>
        {
            Assert.That(notifications.Single().Message, Is.EqualTo(MessageStrings.ProjectInUseCannotDeleteFromDisk));
            Assert.That(File.Exists(file), Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_package_change_saves_and_closes_the_projects_of_every_window()
    {
        await using TwoMainWindows windows = await TwoMainWindows.OpenAsync();
        var scenes = new List<(Scene Scene, int Seconds)>();
        int seconds = 60;
        foreach (MainViewModel window in new[] { windows.Second, windows.First })
        {
            foreach (string name in new[] { "package-background", "package-active" })
            {
                await TwoMainWindows.OpenProjectAsync(window, TwoMainWindows.WriteProject(name));
                scenes.Add((TwoMainWindows.Edit(window, ++seconds), seconds));
            }
        }

        PackageOperationHandler handler = CreateHandler(windows.First);
        Project active = windows.First.ProjectService.CurrentProject.Value!;
        Assert.That(await handler.HandleProjectCloseChoice(FAContentDialogResult.None, active), Is.False);
        Assert.That(BeutlApplication.Current.Projects, Has.Count.EqualTo(4), "Cancelling closes nothing.");

        bool closed = await handler.HandleProjectCloseChoice(FAContentDialogResult.Secondary, active).WaitAsync(s_timeout);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(closed, Is.True);
            Assert.That(BeutlApplication.Current.Projects, Is.Empty);
            Assert.That(windows.Second.EditorService.TabItems, Is.Empty, "The other window closed its tabs itself.");
