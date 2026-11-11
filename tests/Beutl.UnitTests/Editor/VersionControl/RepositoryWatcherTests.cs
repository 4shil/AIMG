using Beutl.Editor;
using Beutl.Editor.VersionControl;
using Beutl.UnitTests.TestInfrastructure;
using Microsoft.Extensions.Time.Testing;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
public class RepositoryWatcherTests
{
    private string _tempDirectory = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), $"beutl-watcher-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDirectory);
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_tempDirectory, recursive: true);
    }

    [TestCase(".git/index")]
    [TestCase(".git/refs/heads/main")]
    [TestCase(".beutl/view-state.json")]
    [TestCase("scenes/.beutl/output-profile.json")]
    [TestCase("project.bep.abc.tmp")]
    public void Excluded_paths_do_not_schedule_changes(string relativePath)
    {
        string path = Path.Combine(_tempDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));

        Assert.That(RepositoryWatcher.ShouldExcludePath(_tempDirectory, path), Is.True);
    }

    [Test]
    public void Watcher_lists_the_project_ancestors_once_for_many_path_events()
    {
        string projectRoot = Path.Combine(_tempDirectory, "project");
        string scenesDirectory = Path.Combine(projectRoot, "scenes");
        Directory.CreateDirectory(scenesDirectory);
        string clip = Path.Combine(scenesDirectory, "main.scene");
        File.WriteAllText(clip, string.Empty);

        var listedDirectories = new List<string>();
        using var watcher = new RepositoryWatcher(
            new RepositoryInfo(projectRoot, projectRoot),
            new FakeTimeProvider(),
            startWatching: false,
            listDirectory: path =>
            {
                listedDirectories.Add(Path.TrimEndingDirectorySeparator(path));
                return Directory.GetFileSystemEntries(path);
            });

        for (int i = 0; i < 5; i++)
        {
            Assert.That(watcher.ShouldExcludeWatchedPath(clip), Is.False);
        }

        string parent = Path.TrimEndingDirectorySeparator(_tempDirectory);
        AssertAncestorListingsNotRepeated(
            listedDirectories,
            parent,
            "Ancestor listings belong to the one root resolution, not to each file event.");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Watcher_never_relists_ancestors_for_path_events(bool throughAlias)
    {
        string realRoot = Path.Combine(_tempDirectory, "project");
        string scenesDirectory = Path.Combine(realRoot, "scenes");
        Directory.CreateDirectory(scenesDirectory);
        File.WriteAllText(Path.Combine(scenesDirectory, "main.scene"), string.Empty);

        string projectRoot = realRoot;
        if (throughAlias)
        {
            projectRoot = Path.Combine(_tempDirectory, "alias");
            SymbolicLinks.CreateOrIgnore(projectRoot, realRoot, directory: true);
        }
        string clip = Path.Combine(projectRoot, "scenes", "main.scene");

        var listedDirectories = new List<string>();
        var probedPaths = new List<string>();
        using var watcher = new RepositoryWatcher(
            new RepositoryInfo(projectRoot, projectRoot),
            new FakeTimeProvider(),
            startWatching: false,
            listDirectory: path =>
            {
                listedDirectories.Add(Path.TrimEndingDirectorySeparator(path));
                return Directory.GetFileSystemEntries(path);
            },
            onProbe: path => probedPaths.Add(path));

        string parent = Path.TrimEndingDirectorySeparator(_tempDirectory);
        int afterRootResolution = listedDirectories.Count(path =>
            string.Equals(path, parent, StringComparison.Ordinal));

        for (int i = 0; i < 5; i++)
        {
            Assert.That(watcher.ShouldExcludeWatchedPath(clip), Is.False);
        }

        string canonicalRoot = FilePathComparison.ResolveCanonicalPath(projectRoot);
        Assert.Multiple(() =>
        {
            Assert.That(
                listedDirectories.Count(path =>
                    string.Equals(path, parent, StringComparison.Ordinal)),
                Is.EqualTo(afterRootResolution),
                "An event already knows the canonical root, so it must not list the ancestors again.");
            Assert.That(probedPaths, Is.Not.Empty);
            Assert.That(
                probedPaths.All(path =>
                    FilePathComparison.IsSameOrDescendantCanonicalPath(canonicalRoot, path)),
                Is.True,
                "Entry probes must stay below the canonical root, including for an aliased project root.");
        });
    }

    [Test]
    public void Watcher_reuses_ancestor_listings_when_a_reserved_directory_exists()
    {
        string projectRoot = Path.Combine(_tempDirectory, "project");
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(Path.Combine(projectRoot, ".beutl"));
        string clip = Path.Combine(projectRoot, "main.scene");
        File.WriteAllText(clip, string.Empty);

        var listedDirectories = new List<string>();
        using var watcher = new RepositoryWatcher(
            new RepositoryInfo(projectRoot, projectRoot),
            new FakeTimeProvider(),
            startWatching: false,
            listDirectory: path =>
            {
                listedDirectories.Add(Path.TrimEndingDirectorySeparator(path));
                return Directory.GetFileSystemEntries(path);
            });

        for (int i = 0; i < 5; i++)
        {
            Assert.That(watcher.ShouldExcludeWatchedPath(clip), Is.False);
        }

        string parent = Path.TrimEndingDirectorySeparator(_tempDirectory);
        AssertAncestorListingsNotRepeated(
            listedDirectories,
            parent,
            "Child-path comparisons must not create a fresh resolution context per event.");
    }

    [Test]
    public void Watcher_follows_a_renamed_reserved_directory()
    {
        string beutlDirectory = Path.Combine(_tempDirectory, ".beutl");
        Directory.CreateDirectory(beutlDirectory);
        string viewState = Path.Combine(beutlDirectory, "view-state.json");
        File.WriteAllText(viewState, string.Empty);

        using var watcher = new RepositoryWatcher(
            new RepositoryInfo(_tempDirectory, _tempDirectory),
            new FakeTimeProvider(),
            startWatching: false);
        Assert.That(watcher.ShouldExcludeWatchedPath(viewState), Is.True);

        string renamed = Path.Combine(_tempDirectory, ".BEUTL");
        try
        {
            Directory.Move(beutlDirectory, renamed);
        }
        catch (IOException)
        {
            Assert.Ignore("The volume does not allow a case-only rename.");
        }

        Assert.That(
            FilePathComparison.TryAreSameChildPath(_tempDirectory, ".BEUTL", ".beutl", out bool sameVolumeNames),
            Is.True);
        Assert.That(
            watcher.ShouldExcludeWatchedPath(Path.Combine(renamed, "view-state.json")),
            Is.EqualTo(sameVolumeNames),
            "A cached case variant must not keep excluding a renamed directory.");
    }

    [TestCase("scenes/main.scene", false)]
    [TestCase(".git/index", true)]
    [TestCase(".beutl/view-state.json", true)]
    [TestCase("project.bep.abc.tmp", true)]
    public void Watcher_keeps_the_exclusion_rules_with_a_cached_root(string relativePath, bool expected)
    {
        using var watcher = new RepositoryWatcher(
            new RepositoryInfo(_tempDirectory, _tempDirectory),
            new FakeTimeProvider(),
            startWatching: false);
        string path = Path.Combine(_tempDirectory, relativePath.Replace('/', Path.DirectorySeparatorChar));

        Assert.That(watcher.ShouldExcludeWatchedPath(path), Is.EqualTo(expected));
    }

    // macOS resolves one existing entry at a time, so a successful native lookup never calls the
    // injected listing delegate. Elsewhere the ancestors are listed once while the root is resolved.
    private static void AssertAncestorListingsNotRepeated(
        IReadOnlyList<string> listedDirectories,
        string parent,
        string message)
    {
        int listings = listedDirectories.Count(path =>
            string.Equals(path, parent, StringComparison.Ordinal));
        Assert.That(
            listings,
            OperatingSystem.IsMacOS() ? Is.LessThanOrEqualTo(1) : Is.EqualTo(1),
            message);
    }

    [TestCase(false, nameof(RepositoryChangeKind.Worktree))]
    [TestCase(true, nameof(RepositoryChangeKind.All))]
    public async Task Debouncing_preserves_metadata_changes_in_a_worktree_burst(bool attributesChanged, string expectedKind)
    {
        var expected = Enum.Parse<RepositoryChangeKind>(expectedKind);
        var time = new FakeTimeProvider();
        using var watcher = new RepositoryWatcher(new RepositoryInfo(_tempDirectory, _tempDirectory), time, false);
        var changed = new TaskCompletionSource<RepositoryChangeKind>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Changed += (_, args) => changed.TrySetResult(((RepositoryChangedEventArgs)args).Kind);
        watcher.NotifyPathChanged(Path.Combine(_tempDirectory, "project.bep"));
        if (attributesChanged) watcher.NotifyPathChanged(Path.Combine(_tempDirectory, ".gitattributes"));
        watcher.NotifyPathChanged(Path.Combine(_tempDirectory, "main.scene"));
        time.Advance(RepositoryWatcher.DebounceInterval);
        Assert.That(await changed.Task.WaitAsync(TimeSpan.FromSeconds(5)), Is.EqualTo(expected));
    }

    [TestCase(".BEUTL/view-state.json")]
    [TestCase(".Git/config")]
    public void Reserved_directories_follow_the_actual_volume_case_semantics(
        string relativePath)
    {
        string reservedName = relativePath.StartsWith(".BEUTL", StringComparison.Ordinal)
            ? ".beutl"
            : ".git";
        Directory.CreateDirectory(Path.Combine(_tempDirectory, reservedName));
        string path = Path.Combine(
            _tempDirectory,
            relativePath.Replace('/', Path.DirectorySeparatorChar));

        string eventName = relativePath.Split('/')[0];
        Assert.That(
            FilePathComparison.TryAreSameChildPath(
                _tempDirectory,
                eventName,
                reservedName,
                out bool areSame),
            Is.True);
        Assert.That(
            RepositoryWatcher.ShouldExcludePath(_tempDirectory, path),
            Is.EqualTo(areSame));
    }

    [Test]
    public void Unix_literal_backslashes_do_not_create_metadata_segments()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Backslashes are directory separators on Windows.");
        }

        string projectPath = Path.Combine(_tempDirectory, @".beutl\clip.scene");
        string metadataPath = Path.Combine(_tempDirectory, @"refs\heads\main");

        Assert.Multiple(() =>
        {
            Assert.That(RepositoryWatcher.ShouldExcludePath(_tempDirectory, projectPath), Is.False);
            Assert.That(RepositoryWatcher.ShouldIncludeGitMetadataPath(_tempDirectory, metadataPath), Is.False);
        });
    }

    // Repository-local attributes have the highest gitattributes precedence, so an external tool
    // editing them changes what Git reports as modified.
    [TestCase("info/attributes", true)]
    [TestCase("index", true)]
    [TestCase("HEAD", true)]
    [TestCase("packed-refs", true)]
    [TestCase("refs/heads/main", true)]
    [TestCase("refs/remotes/origin/main", true)]
    [TestCase("reftable/tables.list", true)]
    [TestCase("reftable/0x000000000001-0x000000000002.ref", true)]
    [TestCase("index.lock", false)]
    [TestCase("HEAD.lock", false)]
    [TestCase("packed-refs.lock", false)]
    [TestCase("refs/heads/main.lock", false)]
    [TestCase("reftable/tables.list.lock", false)]
    [TestCase("objects/ab/cdef", false)]
    [TestCase("logs/HEAD", false)]
    [TestCase("config", true)]
    [TestCase("config.worktree", true)]
    [TestCase("info/exclude", true)]
    [TestCase("info/exclude.lock", false)]
    public void Git_metadata_filter_includes_state_and_refs_without_transient_noise(
        string relativePath,
        bool expected)
    {
        string path = Path.Combine(
            _tempDirectory,
            relativePath.Replace('/', Path.DirectorySeparatorChar));

        Assert.That(
            RepositoryWatcher.ShouldIncludeGitMetadataPath(_tempDirectory, path),
            Is.EqualTo(expected));
    }

    [Test]
    public void Start_watches_the_stable_git_metadata_subdirectories()
    {
        string projectRoot = Path.Combine(_tempDirectory, "project");
        string metadataRoot = Path.Combine(_tempDirectory, ".git");
        string infoDirectory = Path.Combine(metadataRoot, "info");
        string reftableDirectory = Path.Combine(metadataRoot, "reftable");
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(Path.Combine(metadataRoot, "refs"));
        Directory.CreateDirectory(infoDirectory);
        Directory.CreateDirectory(reftableDirectory);
        var watchedDirectories = new List<string>();

        using var watcher = new RepositoryWatcher(
            new RepositoryInfo(_tempDirectory, projectRoot),
            TimeProvider.System,
            startWatching: true,
            watcherFactory: path =>
            {
                watchedDirectories.Add(Path.GetFullPath(path));
                return new FileSystemWatcher(path);
            },
            watcherEnabler: static _ => { });

        Assert.Multiple(() =>
        {
            Assert.That(
                watchedDirectories,
                Does.Contain(Path.GetFullPath(infoDirectory)));
            Assert.That(
                watchedDirectories,
                Does.Contain(Path.GetFullPath(reftableDirectory)));
        });
    }

    [Test]
    public async Task Git_metadata_subdirectory_recreation_replaces_the_stale_watcher_and_schedules_a_change()
    {
        string projectRoot = Path.Combine(_tempDirectory, "project");
        string metadataRoot = Path.Combine(_tempDirectory, ".git");
        string infoDirectory = Path.Combine(metadataRoot, "info");
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(Path.Combine(metadataRoot, "refs"));
        Directory.CreateDirectory(infoDirectory);
        var timeProvider = new FakeTimeProvider();
        var createdWatchers = new List<TrackingFileSystemWatcher>();
        using var watcher = new RepositoryWatcher(
            new RepositoryInfo(_tempDirectory, projectRoot),
            timeProvider,
            startWatching: true,
            watcherFactory: path =>
            {
                var created = new TrackingFileSystemWatcher(path);
                createdWatchers.Add(created);
                return created;
            },
            watcherEnabler: static _ => { });
        TrackingFileSystemWatcher metadataWatcher = createdWatchers.Single(created =>
            !created.IncludeSubdirectories
            && PathsEqual(created.Path, metadataRoot));
        TrackingFileSystemWatcher originalInfoWatcher = createdWatchers.Single(created =>
            !created.IncludeSubdirectories
            && PathsEqual(created.Path, infoDirectory));
        int raised = 0;
        var firstChange = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondChange = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Changed += (_, _) =>
        {
            int count = Interlocked.Increment(ref raised);
            (count == 1 ? firstChange : secondChange).TrySetResult();
        };

        Directory.Delete(infoDirectory, recursive: true);
        metadataWatcher.RaiseDeleted("info");
        Directory.CreateDirectory(infoDirectory);
        await File.WriteAllTextAsync(Path.Combine(infoDirectory, "exclude"), "*.tmp\n");
        metadataWatcher.RaiseCreated("info");
        timeProvider.Advance(RepositoryWatcher.DebounceInterval);
        await firstChange.Task.WaitAsync(TimeSpan.FromSeconds(2));

        TrackingFileSystemWatcher replacementInfoWatcher = createdWatchers
            .Where(created => !ReferenceEquals(created, originalInfoWatcher))
            .Single(created =>
                !created.IncludeSubdirectories
                && PathsEqual(created.Path, infoDirectory));
        replacementInfoWatcher.RaiseChanged("exclude");
        timeProvider.Advance(RepositoryWatcher.DebounceInterval);
        await secondChange.Task.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Multiple(() =>
        {
            Assert.That(originalInfoWatcher.IsDisposed, Is.True);
            Assert.That(replacementInfoWatcher.IsDisposed, Is.False);
            Assert.That(Volatile.Read(ref raised), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task Git_metadata_subdirectory_disappearance_during_reattach_still_schedules_a_change()
    {
        string projectRoot = Path.Combine(_tempDirectory, "project");
        string metadataRoot = Path.Combine(_tempDirectory, ".git");
        string infoDirectory = Path.Combine(metadataRoot, "info");
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(Path.Combine(metadataRoot, "refs"));
        Directory.CreateDirectory(infoDirectory);
        var timeProvider = new FakeTimeProvider();
        var createdWatchers = new List<TrackingFileSystemWatcher>();
        bool deleteInfoDuringReattach = false;
        using var watcher = new RepositoryWatcher(
            new RepositoryInfo(_tempDirectory, projectRoot),
            timeProvider,
            startWatching: true,
            watcherFactory: path =>
            {
                if (deleteInfoDuringReattach && PathsEqual(path, infoDirectory))
                {
                    Directory.Delete(infoDirectory, recursive: true);
                }

                var created = new TrackingFileSystemWatcher(path);
                createdWatchers.Add(created);
                return created;
            },
            watcherEnabler: static _ => { });
        TrackingFileSystemWatcher metadataWatcher = createdWatchers.Single(created =>
            !created.IncludeSubdirectories
            && PathsEqual(created.Path, metadataRoot));
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Changed += (_, _) => changed.TrySetResult();

        deleteInfoDuringReattach = true;
        Assert.DoesNotThrow(() => metadataWatcher.RaiseChanged("info"));
