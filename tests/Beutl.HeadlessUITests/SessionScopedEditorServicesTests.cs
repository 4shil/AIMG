using System.Collections.Immutable;
using Avalonia.Headless.NUnit;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.OutputTab;
using Beutl.Editor.VersionControl;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

// Each loaded project has its own editor workspace, version control, palettes and asset host, so work on one project
// neither waits for, suspends nor covers the editors of another (#4792).
[TestFixture]
[NonParallelizable]
public sealed class SessionScopedEditorServicesTests
{
    private bool _oldAutoCommitOnClose;
    private bool _oldAutoSaveSuppressed;

    private static ProjectSessionRegistry Registry => TestShell.Project.Sessions;

    [SetUp]
    public void SuppressBackgroundSaves()
    {
        VersionControlConfig config = TestShell.Configuration.VersionControlConfig;
        _oldAutoCommitOnClose = config.AutoCommitOnClose.Value;
        _oldAutoSaveSuppressed = EditViewModel.IsAutoSaveSuppressedForTesting;
        config.AutoCommitOnClose.Value = false;
        EditViewModel.IsAutoSaveSuppressedForTesting = true;
    }

    [TearDown]
    public void RestoreBackgroundSaves()
    {
        TestShell.Configuration.VersionControlConfig.AutoCommitOnClose.Value = _oldAutoCommitOnClose;
        EditViewModel.IsAutoSaveSuppressedForTesting = _oldAutoSaveSuppressed;
    }

    [AvaloniaTest]
    public async Task Work_on_one_project_neither_blocks_nor_suspends_another()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, EditViewModel backgroundEditor, ProjectSession foreground, EditViewModel foregroundEditor)
                = await OpenTwoProjectsAsync("work-isolation");
            EditorWorkspace backgroundWorkspace = TestShell.Editor.WorkspaceFor(background);
            EditorWorkspace foregroundWorkspace = TestShell.Editor.WorkspaceFor(foreground);

            Assert.Multiple(() =>
            {
                Assert.That(backgroundWorkspace, Is.Not.SameAs(foregroundWorkspace));
                Assert.That(TestShell.Editor.ActiveWorkspace.Value, Is.SameAs(foregroundWorkspace));
                Assert.That(backgroundEditor.Workspace, Is.SameAs(backgroundWorkspace));
                Assert.That(backgroundEditor.GetService(typeof(Beutl.Editor.Components.FileBrowserTab.IProjectAssetHost)),
                    Is.SameAs(backgroundWorkspace.ProjectAssets), "A background editor's file browser shows its own project's assets.");
                Assert.That(foregroundEditor.Workspace, Is.SameAs(foregroundWorkspace));
                Assert.That(backgroundWorkspace.TabItems.Select(tab => tab.Context.Value), Is.EqualTo(new[] { backgroundEditor }));
                Assert.That(foregroundWorkspace.TabItems.Select(tab => tab.Context.Value), Is.EqualTo(new[] { foregroundEditor }));
            });

            // An export still running in the background project leaves the active project's files free.
            using (IDisposable? output = backgroundWorkspace.TryBeginOutputOperation())
            {
                Assert.That(output, Is.Not.Null);
                using IDisposable? mutation = foregroundWorkspace.TryBeginWorktreeMutation();
                Assert.Multiple(() =>
                {
                    Assert.That(mutation, Is.Not.Null);
                    Assert.That(TestShell.Editor.ActiveWorkspace.Value.IsWorktreeMutationActive, Is.True);
                    Assert.That(backgroundWorkspace.IsWorktreeMutationActive, Is.False);
                });
            }

            using (backgroundWorkspace.SuspendEditors())
            {
                Assert.Multiple(() =>
                {
                    Assert.That(backgroundEditor.IsEnabled.Value, Is.False);
                    Assert.That(foregroundEditor.IsEnabled.Value, Is.True);
                });
            }

            using (TestShell.Editor.SuspendEditors())
            {
                Assert.Multiple(() =>
                {
                    Assert.That(foregroundEditor.IsEnabled.Value, Is.False);
                    Assert.That(backgroundEditor.IsEnabled.Value, Is.True, "Saving the active project leaves the others usable.");
                });
            }

            Assert.Multiple(() =>
            {
                Assert.That(backgroundEditor.IsEnabled.Value, Is.True);
                Assert.That(foregroundEditor.IsEnabled.Value, Is.True);
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Projects_whose_files_overlap_share_the_reservation()
    {
        await TestReset.ResetShellAsync();
        try
        {
            // Two project files in one folder load the same scene files.
            string original = await CreateClosedProjectAsync("overlap-original");
            string alternate = Path.Combine(Path.GetDirectoryName(original)!, "alternate.bep");
            File.Copy(original, alternate);
            (ProjectSession first, _, ProjectSession second, _) = await OpenTwoProjectsAsync(original, alternate);
            EditorWorkspace firstWorkspace = TestShell.Editor.WorkspaceFor(first);
            EditorWorkspace secondWorkspace = TestShell.Editor.WorkspaceFor(second);
            Assert.That(firstWorkspace, Is.Not.SameAs(secondWorkspace));

            using (IDisposable? output = firstWorkspace.TryBeginOutputOperation())
            {
                Assert.That(output, Is.Not.Null);
                Assert.That(secondWorkspace.TryBeginWorktreeMutation(), Is.Null,
                    "An export reading the shared files keeps them from being replaced.");
            }

            ValueTask<IProjectFileWriteLease> waitingWrite;
            using (IDisposable? mutation = secondWorkspace.TryBeginWorktreeMutation())
            {
                Assert.That(mutation, Is.Not.Null);
                Assert.Multiple(() =>
                {
                    Assert.That(firstWorkspace.TryBeginOutputOperation(), Is.Null);
                    Assert.That(firstWorkspace.TryBeginEditorFileOpen(), Is.Null);
                    Assert.That(firstWorkspace.TryBeginProjectFileWrite(), Is.Null);
                });
                waitingWrite = firstWorkspace.BeginProjectFileWriteAsync(CancellationToken.None);
                HeadlessTestHelpers.Settle();
                Assert.That(waitingWrite.IsCompleted, Is.False, "A write waits until the shared files are replaced.");
            }

            using IProjectFileWriteLease write = await waitingWrite.AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_project_inside_another_projects_repository_shares_its_reservation()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, ProjectSession foreground, _) = await OpenTwoProjectsAsync("repository-overlap");
            EditorWorkspace backgroundWorkspace = TestShell.Editor.WorkspaceFor(background);
            EditorWorkspace foregroundWorkspace = TestShell.Editor.WorkspaceFor(foreground);
            using (IDisposable? output = backgroundWorkspace.TryBeginOutputOperation())
            {
                using IDisposable? unrelated = foregroundWorkspace.TryBeginWorktreeMutation();
                Assert.That(unrelated, Is.Not.Null, "Projects in separate folders keep separate reservations.");
            }

            // A branch switch replaces the whole worktree, the folders of both projects included.
            foregroundWorkspace.SetRepositoryRoot(BeutlHomeIsolation.CurrentHome!);
            try
            {
                using IDisposable? output = backgroundWorkspace.TryBeginOutputOperation();
                Assert.That(output, Is.Not.Null);
                Assert.That(foregroundWorkspace.TryBeginWorktreeMutation(), Is.Null);
            }
            finally
            {
                foregroundWorkspace.SetRepositoryRoot(null);
            }
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task An_opened_file_is_scanned_for_conflict_markers_once()
    {
        await TestReset.ResetShellAsync();
        VersionControlCoordinators versionControl = TestShell.MainViewModel.VersionControl;
        var previous = new Dictionary<VersionControlCoordinator, Func<string, Task>>();
        try
        {
            string loaded = await CreateClosedProjectAsync("conflict-scan-loaded");
            string conflicted = await CreateClosedProjectAsync("conflict-scan-conflicted");
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(conflicted)!, "conflict-scan-conflicted", "conflicted.belm"),
                "<<<<<<< ours\n{}\n=======\n{}\n>>>>>>> theirs\n");
            await TestShell.Project.OpenProject(loaded);
            HeadlessTestHelpers.Settle();
            Assert.That(versionControl.All, Has.Count.EqualTo(2), "The loaded project's coordinator and the one waiting.");

            int warnings = 0;
            foreach (VersionControlCoordinator coordinator in versionControl.All)
            {
                previous[coordinator] = coordinator.WarnConflictMarkersAsync;
                coordinator.WarnConflictMarkersAsync = _ =>
                {
                    warnings++;
                    return Task.CompletedTask;
                };
            }

            await TestShell.Project.OpenProject(conflicted);
            HeadlessTestHelpers.Settle();

            Assert.That(warnings, Is.EqualTo(1));
        }
        finally
        {
            foreach ((VersionControlCoordinator coordinator, Func<string, Task> warning) in previous)
                coordinator.WarnConflictMarkersAsync = warning;
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Only_the_active_project_and_work_outside_projects_cover_the_editor_area()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, _, ProjectSession foreground, _) = await OpenTwoProjectsAsync("activity-isolation");
            EditorWorkspace backgroundWorkspace = TestShell.Editor.WorkspaceFor(background);
            EditorWorkspace foregroundWorkspace = TestShell.Editor.WorkspaceFor(foreground);

            using (backgroundWorkspace.BeginLifecycleActivity(ProjectLifecycleActivity.ClosingProject))
            {
                Assert.Multiple(() =>
                {
                    Assert.That(backgroundWorkspace.LifecycleActivity.Value, Is.EqualTo(ProjectLifecycleActivity.ClosingProject));
                    Assert.That(TestShell.Editor.LifecycleActivity.Value, Is.EqualTo(ProjectLifecycleActivity.None));
                    Assert.That(TestShell.MainViewModel.EditorHost.LifecycleProgress.Value, Is.Null);
                });

                using (foregroundWorkspace.BeginLifecycleActivity(ProjectLifecycleActivity.CommittingVersion))
                {
                    Assert.That(TestShell.Editor.LifecycleActivity.Value, Is.EqualTo(ProjectLifecycleActivity.CommittingVersion));
                    using (TestShell.Editor.BeginLifecycleActivity(ProjectLifecycleActivity.CreatingProject))
                    {
                        Assert.That(TestShell.Editor.LifecycleActivity.Value, Is.EqualTo(ProjectLifecycleActivity.CreatingProject),
                            "Work outside any project, such as creating one, is shown over whichever project is active.");
                    }

                    Assert.That(TestShell.Editor.LifecycleActivity.Value, Is.EqualTo(ProjectLifecycleActivity.CommittingVersion));
                }

                // Activating the background project shows the work running on it.
                await TestShell.Project.OpenProject(background.FilePath!);
                HeadlessTestHelpers.Settle();
                Assert.That(TestShell.Editor.LifecycleActivity.Value, Is.EqualTo(ProjectLifecycleActivity.ClosingProject));
            }

            Assert.That(TestShell.Editor.LifecycleActivity.Value, Is.EqualTo(ProjectLifecycleActivity.None));
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_background_editor_writes_through_its_own_project()
    {
        await TestReset.ResetShellAsync();
        try
        {
            (ProjectSession background, EditViewModel backgroundEditor, _, EditViewModel foregroundEditor)
                = await OpenTwoProjectsAsync("admission-isolation");
            IProjectFileWriteAdmission backgroundAdmission = HostProjectFileWriteAdmission.Resolve(backgroundEditor)!;
            IProjectFileWriteAdmission foregroundAdmission = HostProjectFileWriteAdmission.Resolve(foregroundEditor)!;

            Assert.Multiple(() =>
            {
                Assert.That(backgroundAdmission, Is.SameAs(TestShell.Editor.WorkspaceFor(background)));
                Assert.That(backgroundEditor.GetService(typeof(IProjectFileWriteAdmission)), Is.SameAs(backgroundAdmission));
                Assert.That(foregroundAdmission, Is.SameAs(TestShell.Editor.ActiveWorkspace.Value));
            });

            using IProjectFileWriteLease foregroundWrite = await TestShell.Editor.BeginProjectFileWriteAsync(CancellationToken.None);
            using IProjectFileWriteLease? backgroundWrite = backgroundAdmission.TryBeginProjectFileWrite();
            Assert.Multiple(() =>
            {
                Assert.That(backgroundWrite, Is.Not.Null, "A write in one project does not wait for one in another.");
                Assert.That(foregroundAdmission.TryBeginProjectFileWrite(), Is.Null);
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task A_file_only_a_background_project_uses_is_in_use()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("file-usage-background");
            string second = await CreateClosedProjectAsync("file-usage-foreground");
            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();
            var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
            string media = Path.Combine(Path.GetDirectoryName(first)!, "background-media.png");
            File.WriteAllBytes(media, [0]);
            var source = new ImageSource();
            source.ReadFrom(new Uri(media));
            var element = new Element();
            element.Objects.Add(new SourceImage { Source = { Value = source } });
            editor.Scene.Children.Add(element);

            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(TestShell.Project.CurrentProject.Value!.Uri!.LocalPath, Is.EqualTo(second));
                Assert.That(TestShell.Editor.IsFileInUse(media, false), Is.True);
                Assert.That(TestShell.Editor.IsFileInUse(Path.GetDirectoryName(first)!, true), Is.True);
            });
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Each_project_has_its_own_asset_host_and_palettes_and_the_pickers_follow_the_active_one()
    {
        await TestReset.ResetShellAsync();
        try
        {
            string first = await CreateClosedProjectAsync("palette-first");
            string second = await CreateClosedProjectAsync("palette-second");
            ImmutableArray<ColorPalette> firstPalettes = [new ColorPalette("First", [new PaletteColor(0xFF112233)])];
            ImmutableArray<ColorPalette> secondPalettes = [new ColorPalette("Second", [new PaletteColor(0xFF445566)])];
            ProjectColorPaletteFile.Write(ProjectColorPaletteFile.GetPath(first), firstPalettes);
            ProjectColorPaletteFile.Write(ProjectColorPaletteFile.GetPath(second), secondPalettes);
            var pickers = TestShell.MainViewModel.AppServices.GetRequiredService<ColorPaletteService>();

            await TestShell.Project.OpenProject(first);
            HeadlessTestHelpers.Settle();
            ProjectSession firstSession = Registry.ActiveSession.Value!;
            Assert.That(pickers.GetPalettes(PaletteScope.Project), Is.EqualTo(firstPalettes));

            await TestShell.Project.OpenProject(second);
            HeadlessTestHelpers.Settle();
            ProjectSession secondSession = Registry.ActiveSession.Value!;
            EditorWorkspace firstWorkspace = TestShell.Editor.WorkspaceFor(firstSession);
            EditorWorkspace secondWorkspace = TestShell.Editor.WorkspaceFor(secondSession);

            Assert.Multiple(() =>
            {
                Assert.That(pickers.GetPalettes(PaletteScope.Project), Is.EqualTo(secondPalettes));
                Assert.That(firstWorkspace.ColorPalettes!.Palettes, Is.EqualTo(firstPalettes), "The background project keeps its palettes.");
                Assert.That(firstWorkspace.ProjectAssets, Is.Not.SameAs(secondWorkspace.ProjectAssets));
                Assert.That(firstWorkspace.ProjectAssets!.CurrentProject.Value, Is.SameAs(firstSession.Project));
                Assert.That(TestShell.Editor.ProjectAssets, Is.SameAs(secondWorkspace.ProjectAssets));
            });

