using Beutl.Animation;
using Beutl.Configuration;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Editor.VersionControl;
using Beutl.Editor.VersionControl.Changes;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Moq;
using Reactive.Bindings;
using static Beutl.UnitTests.Editor.VersionControl.Changes.ProjectChangeDetectorTesting;

namespace Beutl.UnitTests.Editor.VersionControl;

// The changes since the last version in the Version Control tab: the pinned row, the list, its refresh and the places
// its rows take the editor to. The old side comes from a mocked revision reader, the new side from files on disk.
[TestFixture]
public class VersionControlWorkingChangesTests
{
    private const string HeadSha = "0123456789abcdef0123456789abcdef01234567";
    private const string ScenePath = "scene/main.scene";
    private const string ClipPath = "scene/clip.belm";
    private const string GonePath = "scene/gone.belm";
    private const string ProjectPath = "project.bep";
    private static readonly Rational s_frameRate = new(30);

    private string _root = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), $"beutl-working-changes-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(_root, "scene"));
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Test]
    public async Task The_pinned_row_shows_only_while_the_working_tree_has_changes()
    {
        using Fixture fixture = await CreateFixtureAsync(dirty: false);
        VersionControlTabViewModel viewModel = fixture.ViewModel;
        Assert.That(viewModel.HasWorkingChanges.Value, Is.False);

        fixture.RaiseStatus(dirty: true);
        Assert.That(viewModel.HasWorkingChanges.Value, Is.True);
        viewModel.OpenWorkingChangesDetail();
        await viewModel.WorkingChangesComputation;
        Assert.That(viewModel.WorkingChanges.Rows, Is.Not.Empty);

        fixture.RaiseStatus(dirty: false);
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.HasWorkingChanges.Value, Is.False);
            Assert.That(viewModel.IsWorkingChangesSelected.Value, Is.False);
            Assert.That(viewModel.ShowingDetail.Value, Is.False);
            Assert.That(viewModel.WorkingChanges.Rows, Is.Empty);
        });
    }

    [Test]
    public async Task Selecting_the_pinned_row_lists_the_changes_by_element()
    {
        using Fixture fixture = await CreateFixtureAsync();
        VersionControlTabViewModel viewModel = fixture.ViewModel;

        viewModel.SelectedWorkingChangesRow.Value = viewModel.WorkingChangesRow;
        await viewModel.WorkingChangesComputation;

        IReadOnlyList<VersionChangeRowViewModel> rows = viewModel.WorkingChanges.Rows;
        Assert.That(rows.OfType<VersionChangeSectionRowViewModel>().Select(row => row.Text), Is.EqualTo(new[]
        {
            Format(Strings.VersionChange_ElementsFormat, 2),
            Format(Strings.VersionChange_OtherFilesFormat, 1),
        }));
        VersionChangeElementRowViewModel[] elements = [.. rows.OfType<VersionChangeElementRowViewModel>()];
        VersionChangeItemRowViewModel color = FindItem(viewModel, ProjectChangeKind.PropertyChanged);
        VersionChangeItemRowViewModel keyFrame = FindItem(viewModel, ProjectChangeKind.KeyFrameAdded);
        VersionChangeFileRowViewModel file = rows.OfType<VersionChangeFileRowViewModel>().Single();
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.DetailTitle.Value, Is.EqualTo(Strings.VersionChange_SinceLastVersion));
            Assert.That(viewModel.DetailCaption.Value, Is.EqualTo(Strings.VersionChange_WorkingTree));
            Assert.That(viewModel.WorkingChanges.Summary.Value, Is.EqualTo(
                $"{Format(Strings.VersionChange_ElementsFormat, 2)} · {Format(Strings.VersionChange_FilesFormat, 1)}"));
            Assert.That(viewModel.WorkingChangesRow.Summary.Value, Is.EqualTo(viewModel.WorkingChanges.Summary.Value));
            Assert.That(elements.Select(element => element.Name), Is.EqualTo(new[] { "Clip", "Gone" }));
            Assert.That(elements[0].Detail, Is.EqualTo(string.Format(
                Strings.VersionChange_ElementSpanFormat, 1, FormatTime(2), FormatTime(6))));
            Assert.That(elements[0].IsExpanded.Value, Is.True);
            Assert.That(elements[0].Children, Is.EquivalentTo(new[] { color, keyFrame }));
            Assert.That(elements[1].IsRemoved, Is.True);
            Assert.That(elements[1].BadgeText, Is.EqualTo(Strings.VersionChange_Removed));
            Assert.That(elements[1].HasChildren, Is.False);
            Assert.That(color.OldText, Is.EqualTo("#FFFFFF"));
            Assert.That(color.NewText, Is.EqualTo("#FF0000"));
            Assert.That(color.HasOldSwatch && color.HasNewSwatch, Is.True);
            Assert.That(color.HasTime, Is.False);
            Assert.That(keyFrame.TimeText, Is.EqualTo(FormatTime(3)));
            Assert.That(file.Path, Is.EqualTo(ProjectPath));
            Assert.That(file.StatusText, Is.EqualTo("M"));
            Assert.That(file.IsText, Is.True);
            Assert.That(rows.OfType<VersionChangeNoteRowViewModel>(), Is.Empty);
        });

        elements[0].IsExpanded.Value = false;
        Assert.That(viewModel.WorkingChanges.Rows, Does.Not.Contain(color).And.Not.Contain(keyFrame));
        elements[0].IsExpanded.Value = true;
        Assert.That(viewModel.WorkingChanges.Rows.IndexOf(color), Is.GreaterThan(viewModel.WorkingChanges.Rows.IndexOf(elements[0])));
    }

    [Test]
    public async Task The_status_bar_opens_the_pinned_row_and_a_version_replaces_it()
    {
        CommitInfo commit = new(HeadSha, HeadSha[..7], "Save", "Beutl Test", DateTimeOffset.UtcNow, SnapshotKind.Save);
        using Fixture fixture = await CreateFixtureAsync(history: [commit]);
        VersionControlTabViewModel viewModel = fixture.ViewModel;
        fixture.Service.Setup(x => x.GetCommitFilesAsync(HeadSha, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new FileChange(ClipPath, FileChangeStatus.Modified)]);
        await viewModel.SelectCommitAsync(viewModel.Commits[0]);

        viewModel.ShowWorkingChangesCommand.Execute();
        await viewModel.WorkingChangesComputation;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.SelectedWorkingChangesRow.Value, Is.SameAs(viewModel.WorkingChangesRow));
            Assert.That(viewModel.ShowingDetail.Value, Is.True);
            Assert.That(viewModel.SelectedCommit.Value, Is.Null);
        });

        // The wide history deselects its version when the pinned row takes over; the list stays open.
        await viewModel.SelectCommitAsync(null);
        Assert.That(viewModel.ShowingDetail.Value, Is.True);

        await viewModel.OpenCommitDetailAsync(viewModel.Commits[0]);
        Assert.Multiple(() =>
        {
            Assert.That(viewModel.SelectedWorkingChangesRow.Value, Is.Null);
            Assert.That(viewModel.SelectedCommit.Value, Is.SameAs(viewModel.Commits[0]));
            Assert.That(viewModel.DetailCaption.Value, Is.EqualTo(commit.ShortSha));
        });
    }

    // A save records a version, which reloads the history with no version selected; the open list stays open.
    [Test]
    public async Task A_new_version_in_the_history_keeps_the_open_list()
    {
        CommitInfo first = new(HeadSha, HeadSha[..7], "Save", "Beutl Test", DateTimeOffset.UtcNow, SnapshotKind.Save);
        using Fixture fixture = await CreateFixtureAsync(history: [first]);
        VersionControlTabViewModel viewModel = fixture.ViewModel;
        viewModel.OpenWorkingChangesDetail();
        await viewModel.WorkingChangesComputation;
        string next = new string('f', 40);
        CommitInfo second = new(next, next[..7], "Save", "Beutl Test", DateTimeOffset.UtcNow, SnapshotKind.Save);
        fixture.Service.Setup(x => x.GetHistoryAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([second, first]);

        fixture.Service.Raise(x => x.StatusChanged += null, fixture.Service.Object,
            new WorkspaceStatus("main", 0, 0, [new FileChange(ClipPath, FileChangeStatus.Modified)], false)
            {
                HeadCommit = next,
                NotificationSequence = 1,
                ChangeKind = RepositoryChangeKind.Metadata,
            });
        await viewModel.Initialization;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.Commits.Select(commit => commit.Commit.Sha), Is.EqualTo(new[] { next, HeadSha }));
            Assert.That(viewModel.SelectedWorkingChangesRow.Value, Is.SameAs(viewModel.WorkingChangesRow));
            Assert.That(viewModel.ShowingDetail.Value, Is.True);
        });
    }

    [Test]
    public async Task A_worktree_notification_recomputes_only_while_the_tab_is_visible()
    {
        using Fixture fixture = await CreateFixtureAsync();
        VersionControlTabViewModel viewModel = fixture.ViewModel;

        fixture.RaiseStatus(dirty: true);
        await viewModel.WorkingChangesComputation;
        fixture.VerifyListed(Times.Never());

        viewModel.IsSelected.Value = true;
        await viewModel.WorkingChangesComputation;
        fixture.VerifyListed(Times.Once());
        Assert.That(viewModel.WorkingChangesRow.Summary.Value, Is.Not.Empty);

        fixture.RaiseStatus(dirty: true);
        await viewModel.WorkingChangesComputation;
        fixture.VerifyListed(Times.Exactly(2));

        viewModel.IsSelected.Value = false;
        fixture.RaiseStatus(dirty: true);
        await viewModel.WorkingChangesComputation;
        fixture.VerifyListed(Times.Exactly(2));
    }

    [Test]
    public async Task A_superseded_computation_is_discarded()
    {
        using Fixture fixture = await CreateFixtureAsync();
        VersionControlTabViewModel viewModel = fixture.ViewModel;
        viewModel.IsSelected.Value = true;
        await viewModel.WorkingChangesComputation;
        var stale = new TaskCompletionSource<IReadOnlyList<FileChange>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken staleToken = default;
        int calls = 0;
        fixture.Reader.Setup(x => x.GetChangesAgainstWorkingTreeAsync(It.IsAny<ProjectRevision>(), It.IsAny<CancellationToken>()))
            .Returns((ProjectRevision _, CancellationToken token) =>
            {
                if (++calls > 1)
                {
                    return Task.FromResult<IReadOnlyList<FileChange>>([new FileChange(ClipPath, FileChangeStatus.Modified)]);
                }

                staleToken = token;
                return stale.Task;
            });

        fixture.RaiseStatus(dirty: true);
        Task superseded = viewModel.WorkingChangesComputation;
        fixture.RaiseStatus(dirty: true);
        Task latest = viewModel.WorkingChangesComputation;
        Assert.That(staleToken.IsCancellationRequested, Is.True);
        stale.SetResult([new FileChange(ProjectPath, FileChangeStatus.Added)]);
        await superseded;
        await latest;

        Assert.Multiple(() =>
        {
            Assert.That(viewModel.WorkingChanges.Rows.OfType<VersionChangeFileRowViewModel>(), Is.Empty);
            Assert.That(viewModel.WorkingChanges.Rows.OfType<VersionChangeElementRowViewModel>().Single().Name, Is.EqualTo("Clip"));
            Assert.That(viewModel.WorkingChanges.IsComputing.Value, Is.False);
        });
    }

    [Test]
    public async Task A_read_limit_lists_the_files_only()
    {
        using Fixture fixture = await CreateFixtureAsync();
        VersionControlTabViewModel viewModel = fixture.ViewModel;
        fixture.Reader.Setup(x => x.ReadFilesAsync(
                It.IsAny<ProjectRevision>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new RevisionReadLimitExceededException(1024));

        viewModel.OpenWorkingChangesDetail();
        await viewModel.WorkingChangesComputation;

        IReadOnlyList<VersionChangeRowViewModel> rows = viewModel.WorkingChanges.Rows;
        Assert.Multiple(() =>
        {
            Assert.That(rows[0], Is.TypeOf<VersionChangeNoteRowViewModel>());
            Assert.That(((VersionChangeNoteRowViewModel)rows[0]).Text, Is.EqualTo(Strings.VersionChange_FileListOnly));
            Assert.That(rows.OfType<VersionChangeElementRowViewModel>(), Is.Empty);
            Assert.That(rows.OfType<VersionChangeFileRowViewModel>().Select(row => (row.Path, row.StatusText, row.IsText)),
                Is.EqualTo(new[] { (ProjectPath, "M", true), (ClipPath, "M", true), (GonePath, "D", true) }));
            Assert.That(viewModel.WorkingChanges.Summary.Value, Is.EqualTo(Format(Strings.VersionChange_FilesFormat, 3)));
        });
    }

    [Test]
    public async Task Clicking_an_element_row_selects_the_element_and_brings_nothing_else_to_the_front()
    {
        using Fixture fixture = await CreateListedFixtureAsync();
        VersionChangeElementRowViewModel clip = fixture.ViewModel.WorkingChanges.Rows
            .OfType<VersionChangeElementRowViewModel>().First();

        fixture.ViewModel.WorkingChanges.Locate(clip);

        (SceneLocation location, SceneLocateOptions options) = fixture.Locator.Calls.Single();
        Assert.Multiple(() =>
        {
            Assert.That(options, Is.EqualTo(SceneLocateOptions.None));
            Assert.That(location.Scene, Is.SameAs(fixture.Scene));
            Assert.That(location.Element, Is.SameAs(fixture.Clip));
            Assert.That(location.TargetObject, Is.Null);
            Assert.That(location.Time, Is.Null);
            Assert.That(location.Range, Is.Null);
        });
    }

    [Test]
    public async Task Clicking_a_property_row_targets_the_object_that_holds_it()
    {
        using Fixture fixture = await CreateListedFixtureAsync();

        fixture.ViewModel.WorkingChanges.Locate(FindItem(fixture.ViewModel, ProjectChangeKind.PropertyChanged));

        (SceneLocation location, SceneLocateOptions options) = fixture.Locator.Calls.Single();
        Assert.Multiple(() =>
        {
            Assert.That(options, Is.EqualTo(SceneLocateOptions.None));
            Assert.That(location.Element, Is.SameAs(fixture.Clip));
            Assert.That(location.TargetObject, Is.SameAs(fixture.Brush));
            Assert.That(location.PropertyOwner, Is.SameAs(fixture.Brush));
            Assert.That(location.PropertyName, Is.EqualTo("Color"));
            Assert.That(location.KeyFrame, Is.Null);
            Assert.That(location.Time, Is.Null);
        });
    }

    [Test]
    public async Task Clicking_a_key_frame_row_targets_the_live_key_frame_and_its_time()
    {
        using Fixture fixture = await CreateListedFixtureAsync();
        // Moved after the list was computed: the click follows the key frame, not the time the list saw.
        fixture.AddedKeyFrame.KeyTime.Value = MediaTime.FromSeconds(1.5);

        fixture.ViewModel.WorkingChanges.Locate(FindItem(fixture.ViewModel, ProjectChangeKind.KeyFrameAdded));

        (SceneLocation location, SceneLocateOptions options) = fixture.Locator.Calls.Single();
        Assert.Multiple(() =>
        {
            Assert.That(options, Is.EqualTo(SceneLocateOptions.None));
            Assert.That(location.Element, Is.SameAs(fixture.Clip));
            Assert.That(location.TargetObject, Is.SameAs(fixture.Shape));
            Assert.That(location.PropertyName, Is.EqualTo("Width"));
            Assert.That(location.Animation, Is.SameAs(fixture.Animation));
            Assert.That(location.KeyFrame, Is.SameAs(fixture.AddedKeyFrame));
            // Without a time, the locator seeks to the key frame where it is now.
            Assert.That(location.Time, Is.Null);
        });
    }

    [Test]
    public async Task Clicking_a_removed_element_row_flashes_its_former_span()
    {
        using Fixture fixture = await CreateListedFixtureAsync();
        VersionChangeElementRowViewModel gone = fixture.ViewModel.WorkingChanges.Rows
            .OfType<VersionChangeElementRowViewModel>().Single(row => row.IsRemoved);

        fixture.ViewModel.WorkingChanges.Locate(gone);

        (SceneLocation location, SceneLocateOptions options) = fixture.Locator.Calls.Single();
        Assert.Multiple(() =>
        {
            Assert.That(options, Is.EqualTo(SceneLocateOptions.None));
            Assert.That(location.Scene, Is.SameAs(fixture.Scene));
            Assert.That(location.Element, Is.Null);
            Assert.That(location.Range, Is.EqualTo(new TimeRange(MediaTime.FromSeconds(6), MediaTime.FromSeconds(2))));
            Assert.That(location.LayerNumber, Is.EqualTo(2));
            Assert.That(location.Time, Is.EqualTo(MediaTime.FromSeconds(6)));
        });
