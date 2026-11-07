using Avalonia.Headless.NUnit;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor;
using Beutl.Editor.Operations;
using Beutl.Editor.VersionControl;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class EditorProjectSessionGatewayTests
{
    private static EditorProjectSessionGateway CreateGateway()
        => new(TestShell.Project, TestShell.Editor);

    private static string CreateProjectFilesOnDisk(string name, TimeSpan duration)
    {
        string path = Path.Combine(TestShell.NewWorkspace(name), $"{name}.bep");
        Project project = ProjectOperations.CreateProject(new ProjectCreateOptions(
            path, 640, 360, new Rational(30), duration));
        ProjectOperations.Save(project);
        return path;
    }

    // Shows the project at file, as the user does by opening it, and attaches to it as an agent does.
    private static async Task<ProjectSessionResult> ShowAndAttachAsync(EditorProjectSessionGateway gateway, string file)
    {
        await TestShell.Project.OpenProject(file);
        HeadlessTestHelpers.Settle();
        Assert.That(TestShell.Project.CurrentProject.Value?.Uri?.LocalPath, Is.EqualTo(file));
        return await gateway.OpenProjectAsync(file);
    }

    // The editor of a scene that waits among the tabs put aside for its project.
    private static EditViewModel AsideEditorOf(Project project, Scene scene)
    {
        Assert.That(TestShell.Editor.TryGetInactiveTabs(project, out EditorService.InactiveTabSet? tabs), Is.True);
        return tabs!.Items.Select(item => item.Context.Value).OfType<EditViewModel>().Single(editor => editor.Scene == scene);
    }

    [AvaloniaTest]
    public async Task OpenProject_shows_the_project_while_the_editor_shows_none()
    {
        await TestReset.ResetShellAsync();
        string projectFile = CreateProjectFilesOnDisk("gateway-open", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();

        ProjectSessionResult result = await gateway.OpenProjectAsync(projectFile);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            // Nothing the user looks at is replaced, so the project is shown.
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(result.Project));
            Assert.That(result.Project.Uri!.LocalPath, Is.EqualTo(projectFile));
            Assert.That(result.Session.Source, Is.EqualTo(EditingSessionSource.LiveEditor));
            Assert.That(TestShell.Editor.TryGetTabItem(result.Session.Root, out EditorTabItem? tab), Is.True);
            Assert.That(((EditViewModel)tab!.Context.Value).Scene, Is.SameAs(result.Session.Root));
        });
    }

    [AvaloniaTest]
    public async Task OpenProject_loads_a_second_project_in_the_background_and_keeps_the_shown_one()
    {
        await TestReset.ResetShellAsync();
        string first = CreateProjectFilesOnDisk("gateway-first", TimeSpan.FromSeconds(4));
        string second = CreateProjectFilesOnDisk("gateway-second", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult shown = await ShowAndAttachAsync(gateway, first);
        EditorTabItem[] tabs = [.. TestShell.Editor.TabItems];
        EditorTabItem? selected = TestShell.Editor.SelectedTabItem.Value;

        ProjectSessionResult loaded = await gateway.OpenProjectAsync(second);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(shown.Project));
            Assert.That(TestShell.Editor.TabItems, Is.EqualTo(tabs));
            Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(selected));
            Assert.That(loaded.Project.Uri!.LocalPath, Is.EqualTo(second));
            Assert.That(loaded.Project.Items, Does.Contain(loaded.Session.Root));
            Assert.That(loaded.Session.Source, Is.EqualTo(EditingSessionSource.LiveEditor));
            Assert.That(BeutlApplication.Current.Projects, Is.EqualTo(new[] { shown.Project, loaded.Project }));
            Assert.That(TestShell.Editor.HasInactiveTabs(loaded.Project), Is.True);
            // Listed, so the user can find the project and switch to it, but not the one to open at the next start.
            Assert.That(TestShell.Configuration.ViewConfig.RecentProjects.First(), Is.EqualTo(second));
            Assert.That(TestShell.Configuration.ViewConfig.LastOpenedProjectFile.Value, Is.EqualTo(first));
        });

        ProjectSessionResult again = await gateway.OpenProjectAsync(second);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            // A loaded project is attached as it is, instead of being read from its file again or shown.
            Assert.That(again.Project, Is.SameAs(loaded.Project));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(shown.Project));
            Assert.That(BeutlApplication.Current.Projects, Has.Count.EqualTo(2));
        });

        // The user opens it later: it opens as a project read from its file does, with the agent's editor among its tabs.
        EditViewModel agentEditor = AsideEditorOf(loaded.Project, (Scene)loaded.Session.Root);
        await TestShell.Project.OpenProject(second);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(loaded.Project));
            Assert.That(TestShell.Editor.HasInactiveTabs(loaded.Project), Is.False);
            Assert.That(TestShell.Editor.TryGetTabItem(loaded.Session.Root, out EditorTabItem? tab), Is.True);
            Assert.That(tab!.Context.Value, Is.SameAs(agentEditor));
        });
    }

    [AvaloniaTest]
    public async Task ResolveScene_binds_a_scene_of_a_background_project_without_showing_it()
    {
        await TestReset.ResetShellAsync();
        string first = CreateProjectFilesOnDisk("gateway-resolve-first", TimeSpan.FromSeconds(4));
        string second = CreateProjectFilesOnDisk("gateway-resolve-second", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult background = await ShowAndAttachAsync(gateway, first);
        var backgroundScene = (Scene)background.Session.Root;
        await TestShell.Project.OpenProject(second);
        HeadlessTestHelpers.Settle();
        EditorTabItem[] tabs = [.. TestShell.Editor.TabItems];

        LiveEditingSession session = gateway.ResolveScene(backgroundScene.Id.Value);
        session.Invoke(() =>
        {
            backgroundScene.Name.Value = "edited-in-the-background";
            session.History.Commit();
        });
        ReconcileException? unknown = Assert.Throws<ReconcileException>(() => gateway.ResolveScene(Guid.NewGuid()));

        Assert.Multiple(() =>
        {
            Assert.That(session.Root, Is.SameAs(backgroundScene));
            Assert.That(backgroundScene.Name.Value, Is.EqualTo("edited-in-the-background"));
            Assert.That(unknown!.Error.Code, Is.EqualTo(ErrorCode.StaleHandle));
            // The scene waits among the tabs of its own project; the user's view did not move.
            Assert.That(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath, Is.EqualTo(second));
            Assert.That(TestShell.Editor.TabItems, Is.EqualTo(tabs));
            Assert.That(AsideEditorOf(background.Project, backgroundScene).HasUnsavedSceneChanges, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task OpenProject_with_the_open_projects_path_attaches_without_reopening()
    {
        await TestReset.ResetShellAsync();
        string projectFile = CreateProjectFilesOnDisk("gateway-reattach", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();
        Project opened = (await ShowAndAttachAsync(gateway, projectFile)).Project;

        ProjectSessionResult reattached = await gateway.OpenProjectAsync(projectFile);

        Assert.Multiple(() =>
        {
            Assert.That(BeutlApplication.Current.ActiveProject.Value, Is.SameAs(opened));
            Assert.That(reattached.Session.Source, Is.EqualTo(EditingSessionSource.LiveEditor));
            Assert.That(reattached.Project, Is.SameAs(opened));
        });
    }

    [AvaloniaTest]
    public async Task OpenProject_loads_a_distinct_case_variant_project_as_its_own_session()
    {
        await TestReset.ResetShellAsync();
        string root = TestShell.NewWorkspace("gateway-case-" + Guid.NewGuid().ToString("N"));
        string first = Path.Combine(root, "Project.bep");
        string second = Path.Combine(root, "project.bep");
        ProjectOperations.Save(ProjectOperations.CreateProject(new ProjectCreateOptions(
            first, 64, 64, new Rational(30), TimeSpan.FromSeconds(1), Name: "First")));
        if (File.Exists(second))
            Assert.Ignore("Requires a case-sensitive filesystem.");
        ProjectOperations.Save(ProjectOperations.CreateProject(new ProjectCreateOptions(
            second, 64, 64, new Rational(30), TimeSpan.FromSeconds(1), Name: "Second")));
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult opened = await gateway.OpenProjectAsync(first);

        ProjectSessionResult other = await gateway.OpenProjectAsync(second);

        Assert.Multiple(() =>
        {
            Assert.That(other.Project, Is.Not.SameAs(opened.Project));
            Assert.That(other.Project.Uri!.LocalPath, Is.EqualTo(second));
            Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(opened.Project));
            Assert.That(BeutlApplication.Current.Projects, Is.EqualTo(new[] { opened.Project, other.Project }));
        });
    }

    [AvaloniaTest]
    public async Task OpenProject_accepts_a_directory_alias_of_the_open_project()
    {
        await TestReset.ResetShellAsync();
        string first = CreateProjectFilesOnDisk("gateway-alias-target", TimeSpan.FromSeconds(1));
        string alias = Path.Combine(TestShell.NewWorkspace("gateway-alias"), "link");
        try
        {
            Directory.CreateSymbolicLink(alias, Path.GetDirectoryName(first)!);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Assert.Ignore("Symlink creation is not available in this environment.");
        }
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult opened = await gateway.OpenProjectAsync(first);

        ProjectSessionResult reattached = await gateway.OpenProjectAsync(Path.Combine(alias, Path.GetFileName(first)));

        Assert.That(reattached.Project, Is.SameAs(opened.Project));
        Assert.That(reattached.Session.Root, Is.SameAs(opened.Session.Root));
    }

    [AvaloniaTest]
    public async Task CreateProject_creates_at_the_requested_path_and_shows_it_while_the_editor_shows_none()
    {
        await TestReset.ResetShellAsync();
        string path = Path.Combine(TestShell.NewWorkspace("gateway-create"), "fresh.bep");
        EditorProjectSessionGateway gateway = CreateGateway();

        ProjectSessionResult result = await gateway.CreateProjectAsync(new ProjectCreateOptions(
            path, 800, 450, new Rational(24), TimeSpan.FromSeconds(6)));
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(path), Is.True);
            Assert.That(BeutlApplication.Current.ActiveProject.Value!.Uri!.LocalPath, Is.EqualTo(path));
            Assert.That(result.Session.Source, Is.EqualTo(EditingSessionSource.LiveEditor));
            Scene scene = result.Project.Items.OfType<Scene>().Single();
            Assert.That(scene.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(6)));
            Assert.That(scene.FrameSize.Value.Width, Is.EqualTo(800));
        });
    }

    [AvaloniaTest]
    public async Task CreateProject_at_another_path_loads_it_and_keeps_the_shown_project()
    {
        await TestReset.ResetShellAsync();
        string first = CreateProjectFilesOnDisk("gateway-create-guard", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult opened = await ShowAndAttachAsync(gateway, first);
        string second = Path.Combine(TestShell.NewWorkspace("gateway-create-second"), "other.bep");

        ProjectSessionResult created = await gateway.CreateProjectAsync(new ProjectCreateOptions(
            second, 640, 360, new Rational(30), TimeSpan.FromSeconds(4)));
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(second), Is.True);
            Assert.That(created.Project.Uri!.LocalPath, Is.EqualTo(second));
            Assert.That(BeutlApplication.Current.ActiveProject.Value, Is.SameAs(opened.Project));
            Assert.That(BeutlApplication.Current.Projects, Is.EqualTo(new[] { opened.Project, created.Project }));
        });
    }

    // The new project's file is reserved in its own workspace, so a save of the unrelated active project does not hold
    // the creation back.
    [AvaloniaTest]
    public async Task CreateProject_does_not_wait_for_a_write_of_the_unrelated_active_project()
    {
        await TestReset.ResetShellAsync();
        string first = CreateProjectFilesOnDisk("gateway-create-unrelated", TimeSpan.FromSeconds(4));
        EditorProjectSessionGateway gateway = CreateGateway();
        ProjectSessionResult opened = await ShowAndAttachAsync(gateway, first);
        string second = Path.Combine(TestShell.NewWorkspace("gateway-create-unrelated-new"), "other.bep");
