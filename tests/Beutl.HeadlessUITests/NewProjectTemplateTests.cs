using System.IO.Compression;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.LibraryTab;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dialogs;
using Beutl.ViewModels.Dock;
using Beutl.Views.Dialogs;
using Dock.Model.Controls;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class NewProjectTemplateTests
{
    [AvaloniaTest]
    public void A_template_sets_the_format_and_the_size_picks_the_layout()
    {
        CreateNewProjectViewModel vm = CreateViewModel();

        vm.SelectTemplate(BuiltIn(vm, "portrait-short"));
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That((vm.Width.Value, vm.Height.Value), Is.EqualTo((1080, 1920)));
            Assert.That(vm.FrameRate.Value, Is.EqualTo("30"));
            Assert.That(vm.SampleRate.Value, Is.EqualTo(44100));
            Assert.That(vm.ChannelLayout.Value, Is.EqualTo(SpeakerLayout.Stereo));
            Assert.That(vm.AspectRatio.Value, Is.EqualTo("9:16"));
            Assert.That(vm.SelectedLayout.Value?.BuiltIn, Is.EqualTo(BuiltInDockLayout.Portrait));
            Assert.That(vm.CanEditFormat.Value, Is.True);
        });

        vm.SelectTemplate(BuiltIn(vm, "cinema"));
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(vm.AspectRatio.Value, Is.EqualTo("21:9"));
            Assert.That(vm.SelectedLayout.Value?.BuiltIn, Is.EqualTo(BuiltInDockLayout.Landscape));
        });
    }

    [AvaloniaTest]
    public void A_layout_the_user_picked_stays_when_the_size_changes()
    {
        CreateNewProjectViewModel vm = CreateViewModel();
        DockLayoutOption agent = vm.LayoutOptions.Single(o => o.BuiltIn == BuiltInDockLayout.Agent);

        vm.SelectedLayout.Value = agent;
        vm.SelectTemplate(BuiltIn(vm, "portrait-short"));
        vm.SwapSize();
        HeadlessTestHelpers.Settle();

        Assert.That(vm.SelectedLayout.Value, Is.SameAs(agent));
    }

    [AvaloniaTest]
    [TestCase("ＴｉｋＴｏｋ", new[] { "builtin:portrait-short" })]
    [TestCase("1080 60fps", new[] { "builtin:gameplay-60" })]
    [TestCase("2160P", new[] { "builtin:uhd-4k" })]
    [TestCase("no such template", new string[0])]
    public void The_search_needs_every_word_and_ignores_case_and_width(string search, string[] expected)
    {
        CreateNewProjectViewModel vm = CreateViewModel();

        vm.SearchText.Value = search;
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(vm.VisibleBuiltInTemplates.Select(t => t.Id), Is.EqualTo(expected));
            Assert.That(vm.ShowsNoMatch.Value, Is.EqualTo(expected.Length == 0));
            // Searching hides the hint on how to add a template, as it is not a template.
            Assert.That(vm.ShowsUserTemplatesHint.Value, Is.False);
        });
    }

    [AvaloniaTest]
    public async Task A_user_template_shows_its_own_format_and_layout_and_keeps_them()
    {
        string library = NewLibraryFolder();
        WriteTemplatePackage(Path.Combine(library, "Explainer.beutl"), ArrangedLayout());
        CreateNewProjectViewModel vm = CreateViewModel(templateLibrary: new ProjectTemplateLibrary(library));
        await vm.TemplatesLoading;

        ProjectTemplateItem template = vm.VisibleUserTemplates.Single();
        vm.SelectTemplate(template);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(template.Name, Is.EqualTo("Explainer"));
            Assert.That(template.HasThumbnail, Is.True);
            Assert.That((vm.Width.Value, vm.Height.Value), Is.EqualTo((1280, 720)));
            Assert.That(vm.FrameRate.Value, Is.EqualTo("24"));
            Assert.That(vm.SampleRate.Value, Is.EqualTo(48000));
            Assert.That(vm.ChannelLayout.Value, Is.EqualTo(SpeakerLayout.Surround51));
            Assert.That(vm.CanEditFormat.Value, Is.False);
            Assert.That(vm.SelectedLayout.Value?.Layout, Is.Not.Null);
            Assert.That(vm.SelectedLayout.Value?.Name, Is.EqualTo(Strings.DockLayout_Template));
            Assert.That(Describe(vm.SelectedLayout.Value!.Sketch!), Is.EqualTo("H(0.25:Agent,0.5:V(0.6:Preview,0.4:Timeline),0.25:Tools)"));
            Assert.That(vm.ShowsUserTemplatesHint.Value, Is.False);
        });

        // The template's layout leaves with it.
        vm.SelectTemplate(BuiltIn(vm, "landscape-hd"));
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(vm.LayoutOptions.Select(o => o.Name), Does.Not.Contain(Strings.DockLayout_Template));
            Assert.That(vm.SelectedLayout.Value?.BuiltIn, Is.EqualTo(BuiltInDockLayout.Landscape));
            Assert.That(vm.CanEditFormat.Value, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task A_template_that_opens_in_a_built_in_layout_selects_that_layout()
    {
        string library = NewLibraryFolder();
        WriteTemplatePackage(Path.Combine(library, "Explainer.beutl"), AgentLayoutViewState);
        CreateNewProjectViewModel vm = CreateViewModel(templateLibrary: new ProjectTemplateLibrary(library));
        await vm.TemplatesLoading;

        vm.SelectTemplate(vm.VisibleUserTemplates.Single());
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(vm.SelectedLayout.Value?.BuiltIn, Is.EqualTo(BuiltInDockLayout.Agent));
            Assert.That(vm.LayoutOptions.Select(o => o.Name), Does.Not.Contain(Strings.DockLayout_Template));
        });

        // The next template picks the layout for its size again.
        vm.SelectTemplate(BuiltIn(vm, "landscape-hd"));
        HeadlessTestHelpers.Settle();
        Assert.That(vm.SelectedLayout.Value?.BuiltIn, Is.EqualTo(BuiltInDockLayout.Landscape));
    }

    [AvaloniaTest]
    public async Task A_deleted_user_template_comes_back_on_undo_until_its_deletion_is_final()
    {
        string library = NewLibraryFolder();
        string package = Path.Combine(library, "Explainer.beutl");
        WriteTemplatePackage(package);
        CreateNewProjectViewModel vm = CreateViewModel(templateLibrary: new ProjectTemplateLibrary(library));
        await vm.TemplatesLoading;
        ProjectTemplateItem template = vm.VisibleUserTemplates.Single();
        vm.SelectTemplate(template);
        HeadlessTestHelpers.Settle();

        vm.DeleteUserTemplate(template);
        Assert.Multiple(() =>
        {
            Assert.That(vm.VisibleUserTemplates, Is.Empty);
            Assert.That(vm.SelectedTemplate.Value?.Id, Is.EqualTo(ProjectTemplateItem.DefaultId));
            Assert.That(vm.TemplateDeletedMessage.Value, Is.EqualTo(string.Format(Strings.ProjectTemplates_Deleted, "Explainer")));
            Assert.That(vm.ShowsUserSection.Value, Is.True);
            Assert.That(vm.ShowsUserTemplatesHint.Value, Is.False);
            Assert.That(File.Exists(package), Is.True, "The file stays while the deletion can be undone.");
        });

        vm.UndoTemplateDeletion();
        Assert.Multiple(() =>
        {
            Assert.That(vm.VisibleUserTemplates, Is.EqualTo(new[] { template }));
            Assert.That(vm.SelectedTemplate.Value, Is.SameAs(template));
            Assert.That(vm.TemplateDeletedMessage.Value, Is.Null);
        });

        // A template picked after the deletion stays picked when it is undone.
        vm.DeleteUserTemplate(template);
        vm.SelectTemplate(BuiltIn(vm, "square"));
        vm.UndoTemplateDeletion();
        Assert.Multiple(() =>
        {
            Assert.That(vm.VisibleUserTemplates, Is.EqualTo(new[] { template }));
            Assert.That(vm.SelectedTemplate.Value?.Id, Is.EqualTo("builtin:square"));
        });

        vm.DeleteUserTemplate(template);
        vm.FinishTemplateDeletion();
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(package), Is.False);
            Assert.That(vm.TemplateDeletedMessage.Value, Is.Null);
            Assert.That(vm.ShowsUserTemplatesHint.Value, Is.True);
        });
    }

    [AvaloniaTest]
    public async Task Deleting_another_user_template_makes_the_last_deletion_final()
    {
        string library = NewLibraryFolder();
        WriteTemplatePackage(Path.Combine(library, "First.beutl"));
        WriteTemplatePackage(Path.Combine(library, "Second.beutl"));
        CreateNewProjectViewModel vm = CreateViewModel(templateLibrary: new ProjectTemplateLibrary(library));
        await vm.TemplatesLoading;

        vm.DeleteUserTemplate(vm.VisibleUserTemplates.Single(t => t.Name == "First"));
        vm.DeleteUserTemplate(vm.VisibleUserTemplates.Single(t => t.Name == "Second"));
        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(Path.Combine(library, "First.beutl")), Is.False);
            Assert.That(File.Exists(Path.Combine(library, "Second.beutl")), Is.True);
            Assert.That(vm.TemplateDeletedMessage.Value, Is.EqualTo(string.Format(Strings.ProjectTemplates_Deleted, "Second")));
        });

        // Only the last deletion comes back.
        vm.UndoTemplateDeletion();
        Assert.That(vm.VisibleUserTemplates.Select(t => t.Name), Is.EqualTo(new[] { "Second" }));
    }

    [AvaloniaTest]
    public async Task The_dialog_selects_the_template_the_last_project_was_made_from()
    {
        string library = NewLibraryFolder();
        WriteTemplatePackage(Path.Combine(library, "Explainer.beutl"));
        string? previous = TestShell.Configuration.ViewConfig.LastProjectTemplate.Value;
        try
        {
            TestShell.Configuration.ViewConfig.LastProjectTemplate.Value = "builtin:square";
            Assert.That(CreateViewModel().SelectedTemplate.Value?.Id, Is.EqualTo("builtin:square"));

            TestShell.Configuration.ViewConfig.LastProjectTemplate.Value = "user:Explainer.beutl";
            CreateNewProjectViewModel vm = CreateViewModel(templateLibrary: new ProjectTemplateLibrary(library));
            await vm.TemplatesLoading;
            HeadlessTestHelpers.Settle();
            Assert.That(vm.SelectedUserTemplate.Value?.Id, Is.EqualTo("user:Explainer.beutl"));
        }
        finally
        {
            TestShell.Configuration.ViewConfig.LastProjectTemplate.Value = previous;
        }
    }

    [AvaloniaTest]
    public async Task A_template_picked_while_the_templates_load_stays_picked()
    {
        string library = NewLibraryFolder();
        WriteTemplatePackage(Path.Combine(library, "Explainer.beutl"));
        string? previous = TestShell.Configuration.ViewConfig.LastProjectTemplate.Value;
        try
        {
            TestShell.Configuration.ViewConfig.LastProjectTemplate.Value = "user:Explainer.beutl";
            CreateNewProjectViewModel vm = CreateViewModel(templateLibrary: new ProjectTemplateLibrary(library));
            // Before the loading's continuation can run on this thread.
            vm.SelectTemplate(BuiltIn(vm, "square"));

            await vm.TemplatesLoading;
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(vm.SelectedTemplate.Value?.Id, Is.EqualTo("builtin:square"));
                Assert.That(vm.VisibleUserTemplates.Select(t => t.Name), Is.EqualTo(new[] { "Explainer" }));
            });
        }
        finally
        {
            TestShell.Configuration.ViewConfig.LastProjectTemplate.Value = previous;
        }
    }

    [AvaloniaTest]
    public async Task A_project_made_in_the_agent_layout_opens_in_it_with_the_project_list()
    {
        await TestReset.ResetShellAsync();
        try
        {
            CreateNewProjectViewModel vm = CreateViewModel(TestShell.Project, NewLocation());
            vm.Name.Value = "agent-layout";
            vm.SelectedLayout.Value = vm.LayoutOptions.Single(o => o.BuiltIn == BuiltInDockLayout.Agent);
            await vm.Checking;
            HeadlessTestHelpers.Settle();

            await vm.Create.ExecuteAsync();

            Project project = TestShell.Project.CurrentProject.Value!;
            TestShell.Editor.ActivateTabItem(project.Items.OfType<Scene>().Single());
            HeadlessTestHelpers.Settle();
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            Assert.Multiple(() =>
            {
                Assert.That(ProjectViewState.FindProjectListExpanded(project.Uri!.LocalPath), Is.True);
                Assert.That(ToolsIn(editor, DockAnchor.Left), Is.EqualTo(new[] { typeof(AgentTabExtension) }));
                Assert.That(ToolsIn(editor, DockAnchor.Bottom), Is.EqualTo(new[] { typeof(TimelineTabExtension) }));
                Assert.That(ToolsIn(editor, DockAnchor.Right), Is.Empty);
                Assert.That(TestShell.Configuration.ViewConfig.LastProjectTemplate.Value, Is.EqualTo(ProjectTemplateItem.DefaultId));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(BuiltInDockLayout.Landscape, 1920, 1080)]
    [TestCase(BuiltInDockLayout.Portrait, 1080, 1920)]
    public async Task A_project_made_in_the_layout_for_its_size_opens_with_the_project_list_closed(
        BuiltInDockLayout layout, int width, int height)
    {
        await TestReset.ResetShellAsync();
        try
        {
            CreateNewProjectViewModel vm = CreateViewModel(TestShell.Project, NewLocation());
            vm.Name.Value = $"closed-list-{layout}";
            vm.Width.Value = width;
            vm.Height.Value = height;
            await vm.Checking;
            HeadlessTestHelpers.Settle();
            Assert.That(vm.SelectedLayout.Value?.BuiltIn, Is.EqualTo(layout));

            await vm.Create.ExecuteAsync();

            Project project = TestShell.Project.CurrentProject.Value!;
            Assert.That(ProjectViewState.FindProjectListExpanded(project.Uri!.LocalPath), Is.False);
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public void A_saved_layout_keeps_the_project_list_for_the_project_and_shows_it_in_its_picture()
    {
        const string docks = "H(0.25:Agent,0.5:V(0.6:Preview,0.4:Timeline),0.25:Tools)";
        DockLayoutOption open = Saved(true);
        DockLayoutOption closed = Saved(false);
        // A layout saved before layouts kept the project list.
        DockLayoutOption unsaid = Saved(null);

        Assert.Multiple(() =>
        {
            Assert.That(open.ShowsProjectList, Is.True);
            Assert.That(Describe(open.Sketch!), Is.EqualTo($"H(0.16:ProjectList,0.84:{docks})"));
            Assert.That(open.CreateSceneViewState().ContainsKey(DockLayoutProjectList.Key), Is.False,
                "The project keeps the project list, not the scene.");
            Assert.That(closed.ShowsProjectList, Is.False);
            Assert.That(Describe(closed.Sketch!), Is.EqualTo(docks));
            Assert.That(unsaid.ShowsProjectList, Is.Null);
            Assert.That(Describe(unsaid.Sketch!), Is.EqualTo(docks));
        });

        static DockLayoutOption Saved(bool? projectList)
        {
            var layout = (JsonObject)JsonNode.Parse(ArrangedLayout())!;
            if (projectList is { } expanded)
                layout[DockLayoutProjectList.Key] = expanded;

            return DockLayoutOption.ForPreset(new DockLayoutPresetItem("Saved", layout));
        }
    }

    [AvaloniaTest]
    public async Task A_project_made_from_a_user_template_is_a_copy_under_the_new_name()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string library = NewLibraryFolder();
            await ExportTemplateAsync(Path.Combine(library, "Sample.beutl"));
            string location = NewLocation();
            CreateNewProjectViewModel vm = CreateViewModel(TestShell.Project, location, new ProjectTemplateLibrary(library));
            await vm.TemplatesLoading;
            vm.SelectTemplate(vm.VisibleUserTemplates.Single());
            vm.Name.Value = "from-template";
            await vm.Checking;
            HeadlessTestHelpers.Settle();

            await vm.Create.ExecuteAsync();

            Project project = TestShell.Project.CurrentProject.Value!;
            Assert.Multiple(() =>
            {
                Assert.That(project.Uri!.LocalPath, Is.EqualTo(Path.Combine(location, "from-template", "from-template.bep")));
                Assert.That(project.Items.OfType<Scene>().Single().FrameSize.Value, Is.EqualTo(new Beutl.Media.PixelSize(800, 600)));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_project_from_a_template_is_prepared_inside_its_creation()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string package = Path.Combine(NewLibraryFolder(), "Sample.beutl");
            await ExportTemplateAsync(package);
            ProjectTransitionContext? during = null;

            // Version control records the first version only inside the creation that wrote the project.
            Project? project = await TestShell.Project.CreateProjectFromTemplate(
                package,
                "prepared",
                NewLocation(),
                (_, _) =>
                {
                    during = TestShell.Project.CurrentTransition;
                    return Task.CompletedTask;
                });

            Assert.Multiple(() =>
            {
                Assert.That(project, Is.Not.Null);
                Assert.That(during?.Owner, Is.InstanceOf<ProjectService.ProjectCreation>());
                Assert.That(TestShell.Project.CurrentProject.Value, Is.SameAs(project));
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_project_opens_in_the_layout_picked_over_its_template_layout()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string library = NewLibraryFolder();
            string package = Path.Combine(library, "Sample.beutl");
            await ExportTemplateAsync(package);
            SetSceneViewState(package, AgentLayoutViewState);
            CreateNewProjectViewModel vm = CreateViewModel(TestShell.Project, NewLocation(), new ProjectTemplateLibrary(library));
            await vm.TemplatesLoading;
            vm.SelectTemplate(vm.VisibleUserTemplates.Single());
            HeadlessTestHelpers.Settle();
            Assert.That(vm.SelectedLayout.Value?.BuiltIn, Is.EqualTo(BuiltInDockLayout.Agent));

            // The layout an 800 x 600 project opens in without a view state.
            vm.SelectedLayout.Value = vm.LayoutOptions.Single(o => o.BuiltIn == BuiltInDockLayout.Landscape);
            vm.Name.Value = "picked-layout";
            await vm.Checking;
            HeadlessTestHelpers.Settle();
            await vm.Create.ExecuteAsync();

            Project project = TestShell.Project.CurrentProject.Value!;
            TestShell.Editor.ActivateTabItem(project.Items.OfType<Scene>().Single());
            HeadlessTestHelpers.Settle();
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            Assert.That(
                Describe(DockLayoutSketch.FromLayout(editor.DockHost.CaptureLayout())!),
                Is.EqualTo(Describe(DockLayoutSketch.For(BuiltInDockLayout.Landscape, agentShare: 0))));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_built_in_layout_applied_to_a_scene_opens_or_closes_the_project_list()
    {
        await TestReset.ResetShellAsync();
        bool previous = TestShell.Configuration.ViewConfig.IsProjectListExpanded.Value;
        try
        {
            TestShell.Configuration.ViewConfig.IsProjectListExpanded.Value = false;
            EditViewModel editor = await TestShell.OpenNewSceneEditorAsync("agent-apply", 1920, 1080);

            editor.DockHost.ApplyBuiltInLayout(BuiltInDockLayout.Agent);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Configuration.ViewConfig.IsProjectListExpanded.Value, Is.True);
                Assert.That(ToolsIn(editor, DockAnchor.Left), Is.EqualTo(new[] { typeof(AgentTabExtension) }));
                Assert.That(ToolsIn(editor, DockAnchor.Bottom), Is.EqualTo(new[] { typeof(TimelineTabExtension) }));
            });

            // Back to the landscape layout, with the tools it opens by default and without the project list.
            editor.DockHost.ApplyBuiltInLayout(BuiltInDockLayout.Landscape);
            HeadlessTestHelpers.Settle();
