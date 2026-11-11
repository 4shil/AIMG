using Beutl.Editor;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Media.Decoding;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.FileBrowser;

[TestFixture]
public class DirectoryWatcherServiceTests
{
    private string _projectRoot = null!;

    [SetUp]
    public void SetUp()
    {
        _projectRoot = Path.Combine(
            Path.GetTempPath(),
            $"directory-watcher-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_projectRoot);
    }

    [TearDown]
    public void TearDown()
    {
        Directory.Delete(_projectRoot, recursive: true);
    }

    [TestCase(".git", true)]
    [TestCase(".git/index", true)]
    [TestCase("assets/.git/objects/ab/cdef", true)]
    [TestCase(".gitkeep", false)]
    [TestCase("assets/.gitkeep", false)]
    [TestCase(".github/workflows/ci.yml", false)]
    [TestCase("assets/.git-cache/file.bin", false)]
    [TestCase(".beutl", true)]
    [TestCase(".beutl/view-state.json", true)]
    [TestCase("assets/.beutl/autosave.json", true)]
    [TestCase(".beutl-cache/file.bin", false)]
    [TestCase("assets/project.beutl-cache/file.bin", false)]
    public void Path_filter_excludes_only_exact_reserved_metadata_segments(
        string relativePath,
        bool expected)
    {
        string path = Path.Combine(
            _projectRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar));
        using var service = CreateService();

        Assert.That(service.ShouldExcludePath(path), Is.EqualTo(expected));
    }

    [TestCase("project.bep.0123456789abcdef0123456789abcdef.tmp", true)]
    [TestCase("main.scene.0123456789abcdef0123456789abcdef.tmp", true)]
    [TestCase("clip.belm.0123456789abcdef0123456789abcdef.tmp", true)]
    [TestCase("clip.BELM.0123456789ABCDEF0123456789ABCDEF.tmp", true)]
    [TestCase("clip.belm.\u00a00123456789abcdef0123456789abcdef.tmp", false)]
    [TestCase("clip.belm.0123456789abcdef0123456789abcdef .tmp", false)]
    [TestCase("clip.belm.\u00a00123456789abcdef0123456789abcdef.tmp", false)]
    [TestCase("clip.belm.0123456789abcdef0123456789abcde.tmp", false)]
    [TestCase("clip.belm.0123456789abcdef0123456789abcdef0.tmp", false)]
    [TestCase("clip.belm.0123456789abcdef0123456789abcdeg.tmp", false)]
    [TestCase("clip.belm.0123456789abcdef0123456789abcde .tmp", false)]
    [TestCase("clip.belm.01234567-89ab-cdef-0123-456789abcdef.tmp", false)]
    [TestCase("clip.belm.backup.tmp", false)]
    [TestCase("clip.belm.tmp", false)]
    [TestCase("clip.png.0123456789abcdef0123456789abcdef.tmp", false)]
    [TestCase("notes.tmp", false)]
    public void Atomic_editor_save_sidecars_do_not_refresh_the_browser(string name, bool excluded)
    {
        using var service = CreateService();

        Assert.That(service.ShouldExcludePath(Path.Combine(_projectRoot, name)), Is.EqualTo(excluded));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Special_directories_ignore_editor_save_sidecars_but_keep_the_completed_file(bool template)
    {
        string directory = template
            ? BeutlEnvironment.GetTemplatesDirectoryPath()
            : BeutlEnvironment.GetMaterialsDirectoryPath();
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "item.belm");
        using var service = CreateService();

        Assert.Multiple(() =>
        {
            Assert.That(service.ShouldExcludePath($"{path}.{Guid.NewGuid():N}.tmp"), Is.True);
            Assert.That(service.ShouldExcludePath(path), Is.False);
        });
    }

    [TestCase(".GIT", ".git")]
    [TestCase("assets/.GIT/objects/ab/cdef", ".git")]
    [TestCase(".BEUTL", ".beutl")]
    [TestCase("assets/.BEUTL/view-state.json", ".beutl")]
    public void Alternate_case_reserved_segments_follow_the_actual_volume_case_semantics(
        string relativePath,
        string reservedName)
    {
        string parent = relativePath.StartsWith("assets/", StringComparison.Ordinal)
            ? Path.Combine(_projectRoot, "assets")
            : _projectRoot;
        Directory.CreateDirectory(Path.Combine(parent, reservedName));
        string path = Path.Combine(
            _projectRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar));
        using var service = CreateService();
        Assert.That(
            FilePathComparison.TryAreSameChildPath(
                parent,
                relativePath.Contains(".GIT", StringComparison.Ordinal) ? ".GIT" : ".BEUTL",
                reservedName,
                out bool areSame),
            Is.True);

        Assert.That(
            service.ShouldExcludePath(path),
            Is.EqualTo(areSame));
    }

    [Test]
    public void Concurrent_path_notifications_do_not_race_debounce_disposal()
    {
        string path = Path.Combine(_projectRoot, "assets", "clip.png");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "content");
        var service = CreateService();
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();

        Parallel.For(0, 512, _ =>
        {
            try
            {
                service.NotifyPathChanged(path);
            }
            catch (Exception ex)
            {
                failures.Enqueue(ex);
            }
        });
        service.Dispose();
        Parallel.For(0, 32, _ =>
        {
            try
            {
                service.NotifyPathChanged(path);
            }
            catch (Exception ex)
            {
                failures.Enqueue(ex);
            }
        });

        Assert.That(failures, Is.Empty);
    }

    [Test]
    public async Task Existing_directory_changed_is_ignored_while_child_editor_writes_still_update_entries()
    {
        string child = Path.Combine(_projectRoot, "child");
        Directory.CreateDirectory(child);
        string document = Path.Combine(child, "main.scene");
        File.WriteAllText(document, "content");
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        FileSystemWatcher? registeredWatcher = null;
        using var service = new DirectoryWatcherService(TimeSpan.Zero, posted.Enqueue,
            watcher => registeredWatcher = watcher);
        await service.WatchAsync(_projectRoot);
        FileSystemWatcher watcher = registeredWatcher ?? throw new AssertionException("A watcher must be registered.");
        int reloads = 0;
        IReadOnlyCollection<string>? entries = null;
        service.Changed += () => reloads++;
        service.EntriesChanged += paths => entries = paths;

        // Feed the Windows parent last-write event into the actual registered handler.
        service.OnFileSystemEvent(watcher, new FileSystemEventArgs(WatcherChangeTypes.Changed, watcher.Path, "child"));
        Assert.That(posted, Is.Empty, "a parent directory change must not queue a tree refresh");
        service.OnFileSystemEvent(watcher, new FileSystemEventArgs(WatcherChangeTypes.Changed, watcher.Path,
            Path.Combine("child", "main.scene")));
        TakePostedAction(posted)();

        Assert.Multiple(() =>
        {
            Assert.That(reloads, Is.Zero);
            Assert.That(entries, Is.EquivalentTo(new[] { document }));
            Assert.That(posted, Is.Empty);
        });
    }

    [TestCase(WatcherChangeTypes.Created)]
    [TestCase(WatcherChangeTypes.Deleted)]
    [TestCase(WatcherChangeTypes.Renamed)]
    public async Task Directory_lifecycle_events_continue_to_refresh_the_tree(WatcherChangeTypes changeType)
    {
        const string name = "child";
        if (changeType != WatcherChangeTypes.Deleted)
            Directory.CreateDirectory(Path.Combine(_projectRoot, name));
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        FileSystemWatcher? registeredWatcher = null;
        using var service = new DirectoryWatcherService(TimeSpan.Zero, posted.Enqueue,
            watcher => registeredWatcher = watcher);
        await service.WatchAsync(_projectRoot);
        FileSystemWatcher watcher = registeredWatcher ?? throw new AssertionException("A watcher must be registered.");
        int reloads = 0;
        int entryChecks = 0;
        service.Changed += () => reloads++;
        service.EntriesChanged += _ => entryChecks++;
        FileSystemEventArgs args = changeType == WatcherChangeTypes.Renamed
            ? new RenamedEventArgs(changeType, watcher.Path, name, "previous-child")
            : new FileSystemEventArgs(changeType, watcher.Path, name);

        service.OnFileSystemEvent(watcher, args);

        Assert.That(posted.Count, Is.EqualTo(changeType == WatcherChangeTypes.Renamed ? 2 : 1),
            "renaming must route both the new and old paths through the debounce");
        while (posted.TryDequeue(out Action? callback))
            callback();
        Assert.Multiple(() =>
        {
            Assert.That(reloads, Is.EqualTo(1));
            Assert.That(entryChecks, Is.Zero);
        });
    }

    [Test]
    public void Editor_entry_checks_are_coalesced_without_reloading_content()
    {
        string document = CreateFile("main.scene");
        string temporary = $"{document}.{Guid.NewGuid():N}.tmp";
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        using var service = new DirectoryWatcherService(TimeSpan.Zero, posted.Enqueue);
        int reloads = 0;
        IReadOnlyCollection<string>? entries = null;
        service.Changed += () => reloads++;
        service.EntriesChanged += paths => entries = paths;

        service.NotifyPathChanged(document);
        Action stale = TakePostedAction(posted);
        service.NotifyPathChanged(temporary);
        Action current = TakePostedAction(posted);
        stale();
        Assert.That(entries, Is.Null);
        current();

        Assert.That(reloads, Is.Zero);
        Assert.That(entries, Is.EquivalentTo(new[] { document, temporary }));
    }

    [Test]
    public void Entry_checks_do_not_downgrade_a_pending_content_change()
    {
        string document = CreateFile("main.scene");
        string asset = CreateFile("clip.png");
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        using var service = new DirectoryWatcherService(TimeSpan.Zero, posted.Enqueue);
        int reloads = 0;
        int checks = 0;
        service.Changed += () => reloads++;
        service.EntriesChanged += _ => checks++;

        service.NotifyPathChanged(asset);
        Action stale = TakePostedAction(posted);
        service.NotifyPathChanged(document);
        Action current = TakePostedAction(posted);
        stale();
        current();
        Assert.That(reloads, Is.EqualTo(1));
        Assert.That(checks, Is.Zero);

        service.NotifyPathChanged(document);
        TakePostedAction(posted)();
        Assert.That(reloads, Is.EqualTo(1));
        Assert.That(checks, Is.EqualTo(1));
    }

    [Test]
    public async Task Changing_folders_discards_pending_editor_entry_checks()
    {
        string document = CreateFile("main.scene");
        string next = Path.Combine(_projectRoot, "next");
        Directory.CreateDirectory(next);
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        using var service = new DirectoryWatcherService(TimeSpan.Zero, posted.Enqueue);
        IReadOnlyCollection<string>? entries = null;
        service.EntriesChanged += paths => entries = paths;
        service.NotifyPathChanged(document);
        Action stale = TakePostedAction(posted);
        await service.WatchAsync(next);
        string nextDocument = Path.Combine(next, "next.scene");
        service.NotifyPathChanged(nextDocument);
        Action current = TakePostedAction(posted);
        stale();
        current();
        Assert.That(entries, Is.EquivalentTo(new[] { nextDocument }));
    }

    [Test]
    public void Reserved_metadata_documents_do_not_schedule_entry_checks()
    {
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        using var service = new DirectoryWatcherService(TimeSpan.Zero, posted.Enqueue);
        string document = CreateFile(".beutl/hidden.scene");
        service.NotifyPathChanged(document);
        service.NotifyPathChanged($"{document}.{Guid.NewGuid():N}.tmp");
        Assert.That(posted, Is.Empty);
    }

    [Test]
    public void Newer_notification_invalidates_an_already_queued_delivery()
    {
        string path = CreateFile("assets/clip.png");
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        using var service = new DirectoryWatcherService(TimeSpan.Zero, posted.Enqueue);
        int deliveries = 0;
        service.Changed += () => deliveries++;

        service.NotifyPathChanged(path);
        Action staleDelivery = TakePostedAction(posted);
        service.NotifyPathChanged(path);
        Action currentDelivery = TakePostedAction(posted);

        staleDelivery();
        Assert.That(deliveries, Is.Zero);

        currentDelivery();
        Assert.That(deliveries, Is.EqualTo(1));
    }

    [Test]
    public async Task Changing_the_watched_path_invalidates_an_already_queued_delivery()
    {
        string path = CreateFile("assets/clip.png");
        string nextDirectory = Path.Combine(_projectRoot, "next");
        Directory.CreateDirectory(nextDirectory);
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        using var service = new DirectoryWatcherService(TimeSpan.Zero, posted.Enqueue);
        int deliveries = 0;
        service.Changed += () => deliveries++;

        service.NotifyPathChanged(path);
        Action staleDelivery = TakePostedAction(posted);
        await service.WatchAsync(nextDirectory);

        staleDelivery();

        Assert.That(deliveries, Is.Zero);
    }

    [Test]
    public async Task Navigation_invalidates_old_events_before_background_setup_can_finish()
    {
        string next = Directory.CreateDirectory(Path.Combine(_projectRoot, "next")).FullName;
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        var started = new System.Collections.Concurrent.ConcurrentQueue<FileSystemWatcher>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var service = new DirectoryWatcherService(TimeSpan.Zero, posted.Enqueue, watcher =>
        {
            started.Enqueue(watcher);
            if (started.Count == 1)
            {
                entered.SetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("The test did not release watcher startup.");
            }
        });
        int deliveries = 0;
        service.Changed += () => deliveries++;
        Task first = service.WatchAsync(_projectRoot);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            FileSystemWatcher old = started.First();
            var change = new FileSystemEventArgs(WatcherChangeTypes.Changed, _projectRoot, "old.txt");
            service.OnFileSystemEvent(old, change);
            Action queued = TakePostedAction(posted);

            Task navigation = service.WatchAsync(next);
            queued();
            service.OnFileSystemEvent(old, change);
            Assert.That(deliveries, Is.Zero);
            Assert.That(posted, Is.Empty, "Events from the previous request must also be rejected.");

            release.Set();
            await Task.WhenAll(first, navigation);
            service.OnFileSystemEvent(started.Last(), new FileSystemEventArgs(WatcherChangeTypes.Changed, next, "new.txt"));
            TakePostedAction(posted)();
            Assert.That(deliveries, Is.EqualTo(1), "The destination watcher must still deliver changes.");
        }
        finally
        {
            release.Set();
            await first;
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Same_path_navigation_does_not_reuse_a_failed_watcher(bool errorBeforeNavigation)
    {
        var started = new System.Collections.Concurrent.ConcurrentQueue<FileSystemWatcher>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var service = new DirectoryWatcherService(TimeSpan.Zero, _ => { }, watcher =>
        {
            started.Enqueue(watcher);
            entered.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("The test did not release watcher startup.");
        });
        Task first = service.WatchAsync(_projectRoot, includeSubdirectories: false);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            FileSystemWatcher failed = started.First();
            var error = new ErrorEventArgs(new InternalBufferOverflowException());
            if (errorBeforeNavigation) service.OnWatcherError(failed, error);
            Task navigation = service.WatchAsync(_projectRoot, includeSubdirectories: false);
            if (!errorBeforeNavigation) service.OnWatcherError(failed, error);
            release.Set();
            await Task.WhenAll(first, navigation);

            Assert.That(started, Has.Count.EqualTo(2));
            Assert.That(started.Last(), Is.Not.SameAs(failed));
            Assert.That(started.Last().IncludeSubdirectories, Is.False);
        }
        finally { release.Set(); await first; }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Error_recovery_only_refreshes_its_own_navigation_request(bool navigate)
    {
        string next = Directory.CreateDirectory(Path.Combine(_projectRoot, "next")).FullName;
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        var started = new System.Collections.Concurrent.ConcurrentQueue<FileSystemWatcher>();
        using var service = new DirectoryWatcherService(TimeSpan.Zero, posted.Enqueue, started.Enqueue);
        int deliveries = 0;
        service.Changed += () => deliveries++;
        await service.WatchAsync(_projectRoot);
        service.OnWatcherError(started.Last(), new ErrorEventArgs(new InternalBufferOverflowException()));
        Action recovered = TakePostedAction(posted);
        Assert.That(started, Has.Count.EqualTo(2));
        if (navigate) await service.WatchAsync(next);

        recovered();

        Assert.That(deliveries, Is.EqualTo(navigate ? 0 : 1));
        Assert.That(service.IsWatching, Is.True);
    }

    [Test]
    public void Dispose_invalidates_an_already_queued_delivery()
    {
        string path = CreateFile("assets/clip.png");
        var posted = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        using var service = new DirectoryWatcherService(TimeSpan.Zero, posted.Enqueue);
        int deliveries = 0;
        service.Changed += () => deliveries++;

        service.NotifyPathChanged(path);
        Action staleDelivery = TakePostedAction(posted);
        service.Dispose();

        staleDelivery();

        Assert.That(deliveries, Is.Zero);
    }

    [Test]
    public async Task Watch_accepts_empty_and_null_paths_when_stopping()
    {
        using var service = CreateService();
        await service.WatchAsync(_projectRoot);
        Assert.That(service.IsWatching, Is.True);

        await service.WatchAsync(string.Empty);
        Assert.That(service.IsWatching, Is.False);
        await service.WatchAsync(null);
        Assert.That(service.IsWatching, Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Built_in_template_and_material_paths_override_the_reserved_metadata_filter(
        bool template)
    {
        string directory = template
            ? BeutlEnvironment.GetTemplatesDirectoryPath()
            : BeutlEnvironment.GetMaterialsDirectoryPath();
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "watched.bep");
        using var service = CreateService();

        Assert.That(service.ShouldExcludePath(path), Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    [NonParallelizable]
    public void Deleted_template_and_material_roots_remain_explicit_filter_exceptions(
        bool template)
    {
        string directory = template
            ? BeutlEnvironment.GetTemplatesDirectoryPath()
            : BeutlEnvironment.GetMaterialsDirectoryPath();
        Directory.CreateDirectory(directory);
        Directory.Delete(directory, recursive: true);
        try
        {
            using var service = CreateService();
            Assert.That(service.ShouldExcludePath(directory), Is.False);
        }
        finally
        {
            Directory.CreateDirectory(directory);
        }
    }

    [Test]
    public void Template_thumbnail_scope_includes_both_files_in_the_same_directory()
    {
        string directory = BeutlEnvironment.GetTemplatesDirectoryPath();
        Directory.CreateDirectory(directory);
        using var templates = new Beutl.Editor.Services.ObjectTemplateService(TestFonts.RenderServices);
        using FileThumbnailService service = new(new DecoderRegistry(new()), templates);
        service.ClearCache();
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(service.IsObjectTemplateFile(Path.Combine(directory, "one.json"), directory), Is.True);
                Assert.That(service.IsObjectTemplateFile(Path.Combine(directory, "two.json"), directory), Is.True);
            });
        }
        finally
        {
            service.ClearCache();
        }
    }

    // A file listed while it was still being copied is probed partway. The result is kept only while
    // the file is unchanged, so the next listing after the copy shows the finished file.
    [Test]
    public async Task Media_info_is_probed_again_once_the_file_changes()
    {
        string clip = Path.Combine(_projectRoot, "clip.mp4");
        File.WriteAllBytes(clip, [0]);
        using var templates = new Beutl.Editor.Services.ObjectTemplateService(TestFonts.RenderServices);
        using FileThumbnailService service = new(new DecoderRegistry(new()), templates);
        service.ClearCache();
        try
        {
            MediaFileInfo? partlyWritten = await service.GetMediaInfoAsync(clip);
            File.WriteAllBytes(clip, new byte[4096]);
            MediaFileInfo? finished = await service.GetMediaInfoAsync(clip);

            Assert.Multiple(() =>
            {
                Assert.That(partlyWritten?.FileSize, Is.EqualTo(1));
                Assert.That(finished?.FileSize, Is.EqualTo(4096));
            });
        }
        finally
        {
            service.ClearCache();
