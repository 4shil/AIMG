using System.Collections.Specialized;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels.Dialogs;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// "Delete from Disk" in the start page's recent list: what it deletes, what it refuses to touch, and
// that it cannot interleave with a project transition.
[TestFixture]
public class ProjectDiskDeletionTests
{
    private static string NewWorkspace(string name) => TestShell.NewWorkspace(Path.Combine("disk-deletion", name));

    private static async Task<(string ProjectFile, string SceneFile)> CreateClosedProjectAsync(
        string name,
        string location)
    {
        Project project = (await TestShell.Project.CreateProject(320, 180, new Rational(30), 44100, name, location))!;
        HeadlessTestHelpers.Settle();
        string projectFile = project.Uri!.LocalPath;
        string sceneFile = project.Items.OfType<Scene>().Single().Uri!.LocalPath;
        await TestShell.Project.CloseProjectAsync();
        HeadlessTestHelpers.Settle();
        return (projectFile, sceneFile);
    }

    private static ProjectDiskDeletion CreateDeletion(
        List<FAContentDialog> shown,
        FAContentDialogResult answer = FAContentDialogResult.Primary)
    {
        return new ProjectDiskDeletion(TestShell.Project, TestShell.Editor)
        {
            ConfirmAsync = dialog =>
            {
                shown.Add(dialog);
                return Task.FromResult(answer);
            },
        };
    }

    private static string DialogText(FAContentDialog dialog)
    {
        return dialog.Content is Panel panel
            ? string.Join("\n", panel.Children.OfType<TextBlock>().Select(text => text.Text))
            : dialog.Content?.ToString() ?? string.Empty;
    }

    private static string CreateFile(string path, string contents = "")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
        return path;
    }

    [AvaloniaTest]
    public async Task Deletes_a_projects_own_folder_and_forgets_what_was_in_it()
    {
        await TestReset.ResetShellAsync();
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        string workspace = NewWorkspace("own-folder");
        (string projectFile, string sceneFile) = await CreateClosedProjectAsync("doomed", workspace);
        string folder = Path.GetDirectoryName(projectFile)!;
        // Git keeps its objects read-only, which Windows refuses to delete as they are.
        string gitObject = CreateFile(Path.Combine(folder, ".git", "objects", "ab", "cdef"), "object");
        File.SetAttributes(gitObject, FileAttributes.ReadOnly);
        string render = CreateFile(Path.Combine(folder, "doomed", "doomed.mp4"));
        string unrelated = Path.Combine(workspace, "elsewhere", "elsewhere.scene");
        viewConfig.UpdateRecentFile(sceneFile);
        viewConfig.UpdateRecentFile(unrelated);
        var shown = new List<FAContentDialog>();
        try
        {
            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(shown, Has.Count.EqualTo(1));
                Assert.That(DialogText(shown[0]), Does.Contain(MessageStrings.ConfirmDeleteProjectFolderFromDisk));
                Assert.That(DialogText(shown[0]), Does.Contain(folder));
                Assert.That(shown[0].DefaultButton, Is.EqualTo(FAContentDialogButton.Close));
                Assert.That(Directory.Exists(folder), Is.False);
                Assert.That(File.Exists(render), Is.False);
                Assert.That(Directory.Exists(workspace), Is.True);
                Assert.That(viewConfig.RecentProjects, Does.Not.Contain(projectFile));
                Assert.That(viewConfig.RecentFiles, Does.Not.Contain(projectFile));
                Assert.That(viewConfig.RecentFiles, Does.Not.Contain(sceneFile));
                // Missing, but not something this deletion removed.
                Assert.That(viewConfig.RecentFiles, Does.Contain(unrelated));
            });
        }
        finally
        {
            viewConfig.RecentFiles.Remove(unrelated);
        }
    }

    [AvaloniaTest]
    public async Task Deletes_a_project_whose_folder_the_active_project_shares()
    {
        await TestReset.ResetShellAsync();
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        Project active = (await TestShell.Project.CreateProject(
            320, 180, new Rational(30), 44100, "overlap-active", NewWorkspace("overlap-active")))!;
        HeadlessTestHelpers.Settle();
        // Saved next to the active project, so the two workspaces overlap and share their reservations.
        string projectFile = CreateFile(Path.Combine(Path.GetDirectoryName(active.Uri!.LocalPath)!, "neighbor.bep"), "{}");
        viewConfig.UpdateRecentProject(projectFile);
        var shown = new List<FAContentDialog>();
        try
        {
            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(shown, Has.Count.EqualTo(1));
                Assert.That(File.Exists(projectFile), Is.False, "The overlapping active workspace does not block the deletion.");
                Assert.That(File.Exists(active.Uri!.LocalPath), Is.True);
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(active));
            });
        }
        finally
        {
            viewConfig.RecentProjects.Remove(projectFile);
            await TestShell.Project.CloseProjectAsync();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task Deletes_only_the_project_file_from_a_folder_it_shares()
    {
        await TestReset.ResetShellAsync();
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        // An agent can save a project straight into its output folder, next to unrelated files.
        string shared = NewWorkspace("shared-render-output");
        string projectFile = CreateFile(Path.Combine(shared, "clip.bep"), "{}");
        string render = CreateFile(Path.Combine(shared, "render.mp4"));
        string scene = CreateFile(Path.Combine(shared, "clip", "clip.scene"), "{}");
        viewConfig.UpdateRecentFile(projectFile);
        viewConfig.UpdateRecentProject(projectFile);
        viewConfig.UpdateRecentFile(scene);
        var shown = new List<FAContentDialog>();
        try
        {
            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(shown, Has.Count.EqualTo(1));
                Assert.That(DialogText(shown[0]), Does.Contain(MessageStrings.ConfirmDeleteProjectFileFromDisk));
                Assert.That(DialogText(shown[0]), Does.Contain(projectFile));
                Assert.That(File.Exists(projectFile), Is.False);
                Assert.That(File.Exists(render), Is.True);
                Assert.That(File.Exists(scene), Is.True);
                Assert.That(viewConfig.RecentFiles, Does.Not.Contain(projectFile));
                Assert.That(viewConfig.RecentProjects, Does.Not.Contain(projectFile));
                Assert.That(viewConfig.RecentFiles, Does.Contain(scene));
            });
        }
        finally
        {
            viewConfig.RecentFiles.Remove(scene);
        }
    }

    [AvaloniaTest]
    public async Task Cancelling_the_confirmation_deletes_nothing()
    {
        await TestReset.ResetShellAsync();
        (string projectFile, _) = await CreateClosedProjectAsync("kept", NewWorkspace("cancelled"));
        // The instance the start page uses.
        ProjectDiskDeletion deletion = TestShell.MainViewModel.ProjectDiskDeletion;
        Func<FAContentDialog, Task<FAContentDialogResult>> previousConfirm = deletion.ConfirmAsync;
        int shown = 0;
        deletion.ConfirmAsync = _ =>
        {
            shown++;
            return Task.FromResult(FAContentDialogResult.None);
        };
        try
        {
            await deletion.DeleteAsync(projectFile);
        }
        finally
        {
            deletion.ConfirmAsync = previousConfirm;
        }

        Assert.Multiple(() =>
        {
            Assert.That(shown, Is.EqualTo(1));
            Assert.That(File.Exists(projectFile), Is.True);
            Assert.That(TestShell.Configuration.ViewConfig.RecentProjects, Does.Contain(projectFile));
        });
    }

    [AvaloniaTest]
    public async Task Reports_a_failed_deletion_and_forgets_what_is_already_gone()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Keeping a folder from being removed takes an ACL change on Windows.");
            return;
        }

        await TestReset.ResetShellAsync();
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        string workspace = NewWorkspace("undeletable");
        (string projectFile, _) = await CreateClosedProjectAsync("stuck", workspace);
        string folder = Path.GetDirectoryName(projectFile)!;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        // What is inside the folder can go, but not the folder itself.
        File.SetUnixFileMode(workspace, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            try
            {
                File.WriteAllText(Path.Combine(workspace, "probe"), string.Empty);
                Assert.Ignore("This process can write to a folder it has no permission to write to.");
            }
            catch (UnauthorizedAccessException)
            {
            }

            await CreateDeletion([]).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(projectFile), Is.False);
                Assert.That(Directory.Exists(folder), Is.True);
                Assert.That(
                    notifications.All.Where(notification => notification.Type == NotificationType.Error)
                        .Select(notification => notification.Title),
                    Does.Contain(Strings.DeleteFromDisk));
                Assert.That(viewConfig.RecentProjects, Does.Not.Contain(projectFile));
            });
        }
        finally
        {
            File.SetUnixFileMode(
                workspace,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [AvaloniaTest]
    public async Task Keeps_the_folder_when_the_project_file_vanished_during_the_confirmation()
    {
        await TestReset.ResetShellAsync();
        (string projectFile, string sceneFile) = await CreateClosedProjectAsync("vanished", NewWorkspace("vanished"));
        var deletion = new ProjectDiskDeletion(TestShell.Project, TestShell.Editor)
        {
            ConfirmAsync = _ =>
            {
                File.Delete(projectFile);
                return Task.FromResult(FAContentDialogResult.Primary);
            },
        };
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await deletion.DeleteAsync(projectFile);

        Assert.Multiple(() =>
        {
            // Without its project file the folder can no longer be shown to be the project's own.
            Assert.That(File.Exists(sceneFile), Is.True);
            Assert.That(
                notifications.All.Select(notification => notification.Message),
                Does.Contain(MessageStrings.FileDoesNotExist));
            Assert.That(TestShell.Configuration.ViewConfig.RecentProjects, Does.Not.Contain(projectFile));
        });
    }

    [AvaloniaTest]
    public async Task Refuses_to_delete_an_open_project()
    {
        await TestReset.ResetShellAsync();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            Project project = (await TestShell.Project.CreateProject(
                320, 180, new Rational(30), 44100, "busy", NewWorkspace("open")))!;
            HeadlessTestHelpers.Settle();
            string projectFile = project.Uri!.LocalPath;
            var shown = new List<FAContentDialog>();

            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(shown, Is.Empty);
                Assert.That(File.Exists(projectFile), Is.True);
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(project));
                Assert.That(
                    notifications.All.Select(notification => notification.Message),
                    Does.Contain(MessageStrings.ProjectInUseCannotDeleteFromDisk));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Deletes_nothing_when_the_project_is_opened_again_after_its_close()
    {
        await TestReset.ResetShellAsync();
        Project project = (await TestShell.Project.CreateProject(
            320, 180, new Rational(30), 44100, "closed-reopened", NewWorkspace("closed-reopened")))!;
        HeadlessTestHelpers.Settle();
        string projectFile = project.Uri!.LocalPath;
        var shown = new List<FAContentDialog>();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            // The close commits, and the project is opened again before the deletion takes the gate.
            await CreateDeletion(shown).DeleteAsync(projectFile, async () =>
            {
                bool closed = await TestShell.Project.TryCloseProjectAsync(project, ProjectService.ProjectCloseIntent.SaveChanges);
                await TestShell.Project.OpenProject(projectFile);
                return closed;
            });

            Assert.Multiple(() =>
            {
                Assert.That(shown, Has.Count.EqualTo(1), "A loaded project is offered for deletion.");
                Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(projectFile));
                Assert.That(File.Exists(projectFile), Is.True);
                Assert.That(
                    notifications.All.Select(notification => notification.Message),
                    Does.Contain(MessageStrings.ProjectInUseCannotDeleteFromDisk));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Rechecks_after_the_confirmation_that_the_project_is_still_closed()
    {
        await TestReset.ResetShellAsync();
        (string projectFile, _) = await CreateClosedProjectAsync("reopened", NewWorkspace("reopened"));
        var deletion = new ProjectDiskDeletion(TestShell.Project, TestShell.Editor)
        {
            // The project is opened again while the confirmation is showing.
            ConfirmAsync = async _ =>
            {
                await TestShell.Project.OpenProject(projectFile);
                return FAContentDialogResult.Primary;
            },
        };
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            await deletion.DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(projectFile));
                Assert.That(File.Exists(projectFile), Is.True);
                Assert.That(
                    notifications.All.Select(notification => notification.Message),
                    Does.Contain(MessageStrings.ProjectInUseCannotDeleteFromDisk));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Deletes_nothing_when_the_folder_changed_during_the_confirmation()
    {
        await TestReset.ResetShellAsync();
        (string projectFile, _) = await CreateClosedProjectAsync("changed", NewWorkspace("changed"));
        string folder = Path.GetDirectoryName(projectFile)!;
        var deletion = new ProjectDiskDeletion(TestShell.Project, TestShell.Editor)
        {
            // Another project lands in the folder while the confirmation names the whole folder.
            ConfirmAsync = dialog =>
            {
                CreateFile(Path.Combine(folder, "copy", "copy.bep"), "{}");
                return Task.FromResult(FAContentDialogResult.Primary);
            },
        };
        using var notifications = new NotificationCapture(TestShell.Notifications);
        await deletion.DeleteAsync(projectFile);

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(projectFile), Is.True);
            Assert.That(File.Exists(Path.Combine(folder, "copy", "copy.bep")), Is.True);
            Assert.That(
                notifications.All.Select(notification => notification.Message),
                Does.Contain(MessageStrings.OperationFailed));
        });
    }

    // Deleting a project in the background holds off only the active project's file opens, so a render of the active
    // project does not refuse it (#4931).
    [AvaloniaTest]
    public async Task Deletes_a_project_in_the_background_while_the_active_project_renders()
    {
        await TestReset.ResetShellAsync();
        (string projectFile, _) = await CreateClosedProjectAsync("background-deleted", NewWorkspace("background-deleted"));
        (string activeFile, _) = await CreateClosedProjectAsync("rendering", NewWorkspace("rendering"));
        await TestShell.Project.OpenProject(projectFile);
        await TestShell.Project.OpenProject(activeFile);
        HeadlessTestHelpers.Settle();
        using var notifications = new NotificationCapture(TestShell.Notifications);
        IDisposable render = TestShell.Editor.ActiveWorkspace.Value.TryBeginOutputOperation()!;
        try
        {
            var shown = new List<FAContentDialog>();
            await CreateDeletion(shown).DeleteAsync(projectFile, () => TestShell.Project.TryCloseProjectAsync(
                TestShell.Project.Sessions.Find(projectFile)!.Project, ProjectService.ProjectCloseIntent.DiscardChanges));

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(projectFile), Is.False);
                Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(activeFile));
                Assert.That(notifications.All.Select(notification => notification.Message),
                    Does.Not.Contain(MessageStrings.ProjectBusyCannotDeleteFromDisk));
            });
        }
        finally
        {
            render.Dispose();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Refuses_while_an_export_that_outlived_its_project_holds_the_workspace()
    {
        await TestReset.ResetShellAsync();
        (string projectFile, _) = await CreateClosedProjectAsync("exported", NewWorkspace("exporting"));
        using var notifications = new NotificationCapture(TestShell.Notifications);
        // A running export keeps its output lease after the project it renders is closed.
        IDisposable export = TestShell.Editor.ActiveWorkspace.Value.TryBeginOutputOperation()!;
        try
        {
            var shown = new List<FAContentDialog>();
            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(shown, Has.Count.EqualTo(1));
                Assert.That(File.Exists(projectFile), Is.True);
                Assert.That(
                    notifications.All.Select(notification => notification.Message),
                    Does.Contain(MessageStrings.ProjectBusyCannotDeleteFromDisk));
            });

            export.Dispose();
            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(File.Exists(projectFile), Is.False);
                // The reservation ends with the deletion.
                Assert.That(TestShell.Editor.ActiveWorkspace.Value.IsWorktreeMutationActive, Is.False);
            });
        }
        finally
        {
            export.Dispose();
        }
    }

    // The export reserves the workspace of the project it renders, which it keeps once the project is closed and the
    // editor shows another workspace.
    [AvaloniaTest]
    public async Task Refuses_while_an_export_started_before_its_project_closed_holds_the_projects_workspace()
    {
        await TestReset.ResetShellAsync();
        Project project = (await TestShell.Project.CreateProject(
            320, 180, new Rational(30), 44100, "exported-own", NewWorkspace("exporting-own")))!;
        HeadlessTestHelpers.Settle();
        string projectFile = project.Uri!.LocalPath;
        IDisposable export = TestShell.Editor.ActiveWorkspace.Value.TryBeginOutputOperation()!;
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            await TestShell.Project.CloseProjectAsync();
            HeadlessTestHelpers.Settle();
            var shown = new List<FAContentDialog>();
            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.Multiple(() =>
            {
                Assert.That(shown, Has.Count.EqualTo(1));
                Assert.That(File.Exists(projectFile), Is.True);
                Assert.That(
                    notifications.All.Select(notification => notification.Message),
                    Does.Contain(MessageStrings.ProjectBusyCannotDeleteFromDisk));
            });

            export.Dispose();
            await CreateDeletion(shown).DeleteAsync(projectFile);

            Assert.That(File.Exists(projectFile), Is.False);
        }
        finally
        {
            export.Dispose();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
