using System.Collections.Concurrent;
using System.Reactive.Linq;
using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.FileBrowserTab.Views;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Moq;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class FileBrowserWatchingTests
{
    [AvaloniaTest]
    public async Task Watch_scope_follows_flat_tree_and_home_views()
    {
        string root = Directory.CreateTempSubdirectory("beutl-browser-watch-").FullName;
        string nested = Directory.CreateDirectory(Path.Combine(root, "Documents")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "Pictures"));
        File.WriteAllText(Path.Combine(root, "notes.txt"), "notes");
        var started = new ConcurrentQueue<FileSystemWatcher>();
        var watcher = new DirectoryWatcherService(TimeSpan.FromMilliseconds(20),
            action => Dispatcher.UIThread.Post(action), instance =>
            {
                instance.EnableRaisingEvents = true;
                started.Enqueue(instance);
            });
        var context = TestShell.CreateEditorContextMock();
        var scene = new Scene { Uri = new Uri(Path.Combine(root, "main.scene")) };
        var browser = new FileBrowserTabViewModel(context.Object, null, watcher);
        var window = new Window
        {
            Content = new FileBrowserTabView { DataContext = browser },
            Width = 480,
            Height = 400
        };
        try
        {
            browser.RootPath.Value = root;
            window.Show();
            await HeadlessTestHelpers.WaitUntilAsync(() => started.Count == 1);
            Assert.That(started.Last().IncludeSubdirectories, Is.False, "Icons only show the current directory.");
            FileSystemItemViewModel original = browser.Items.First();
            browser.SelectedItems.Add(original);
            File.WriteAllText(Path.Combine(nested, "nested.txt"), "nested");
            await Task.Delay(100);
            HeadlessTestHelpers.Render();
            Assert.That(browser.Items.First(), Is.SameAs(original), "Unshown descendant writes must not rebuild the icons.");
            Assert.That(browser.SelectedItems, Does.Contain(original));
            HeadlessCapture.SaveIfRequested(window, nameof(FileBrowserWatchingTests), "icons");

            string visible = Path.Combine(root, "new.txt");
            File.WriteAllText(visible, "new");
            await HeadlessTestHelpers.WaitUntilAsync(() => browser.Items.Any(item => item.FullPath == visible));

            browser.ViewMode.Value = FileBrowserViewMode.Tree;
            await HeadlessTestHelpers.WaitUntilAsync(() => started.Count == 2);
            Assert.That(started.Last().IncludeSubdirectories, Is.True);
            File.Delete(Path.Combine(nested, "nested.txt"));
            await HeadlessTestHelpers.WaitUntilAsync(() => browser.TreeRootItems
                .Single(item => item.FullPath == nested).Children!.Count == 0);
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(window, nameof(FileBrowserWatchingTests), "tree");

            browser.ViewMode.Value = FileBrowserViewMode.List;
            await HeadlessTestHelpers.WaitUntilAsync(() => started.Count == 3);
            Assert.That(started.Last().IncludeSubdirectories, Is.False);
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(window, nameof(FileBrowserWatchingTests), "list");

            context.Setup(x => x.GetService(typeof(Scene))).Returns(scene);
            browser.NavigateToHome();
            await HeadlessTestHelpers.WaitUntilAsync(() => started.Count == 4);
            Assert.That(started.Last().IncludeSubdirectories, Is.True, "Home media results include descendants.");
        }
        finally
        {
            window.Close();
            browser.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaTest]
    [TestCase(FileBrowserViewMode.Icon)]
    [TestCase(FileBrowserViewMode.List)]
    [TestCase(FileBrowserViewMode.Tree)]
    public async Task Startup_catches_up_file_details_and_thumbnails_without_replacing_items(FileBrowserViewMode mode)
    {
        string root = Directory.CreateTempSubdirectory("beutl-browser-details-").FullName;
        string file = Path.Combine(root, "notes.txt");
        string image = Path.Combine(root, "image.png");
        File.WriteAllText(file, "a");
        WriteImage(image, SKColors.Red);
        using var startup = new PausedWatcher();
        using var browser = new FileBrowserTabViewModel(TestShell.CreateEditorContextMock().Object, null, startup.Service);
        try
        {
            browser.ViewMode.Value = mode;
            browser.RootPath.Value = root;
            await startup.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var items = mode == FileBrowserViewMode.Tree ? browser.TreeRootItems : browser.Items;
            var textItem = items.Single(item => item.FullPath == file);
            var imageItem = items.Single(item => item.FullPath == image);
            await HeadlessTestHelpers.WaitUntilAsync(() => imageItem.Thumbnail.Value is not null);
            var thumbnail = imageItem.Thumbnail.Value;
            browser.SelectedItems.Add(textItem);

            File.WriteAllText(file, new string('x', 4096));
            string added = Path.Combine(root, "aaa-added.txt");
            File.WriteAllText(added, "new entry before the selection");
            DateTime modified = File.GetLastWriteTimeUtc(image).AddSeconds(2);
            WriteImage(image, SKColors.Blue);
            File.SetLastWriteTimeUtc(image, modified);
            startup.Resume();
            await HeadlessTestHelpers.WaitUntilAsync(() => textItem.MediaInfoText.Value!.StartsWith("4 KB")
                && imageItem.Thumbnail.Value is not null && imageItem.Thumbnail.Value != thumbnail);
            Assert.That(items.Single(item => item.FullPath == file), Is.SameAs(textItem));
            Assert.That(items.Single(item => item.FullPath == image), Is.SameAs(imageItem));
            Assert.That(items.Any(item => item.FullPath == added), Is.True);
            Assert.That(browser.SelectedItems, Does.Contain(textItem));
        }
        finally { startup.Resume(); browser.Dispose(); Directory.Delete(root, true); }
    }

    [AvaloniaTest]
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task Home_startup_keeps_selection_and_reconciles_media_results(bool changeMedia, bool changeProject)
    {
        string root = Directory.CreateTempSubdirectory("beutl-browser-home-start-").FullName;
        string assets = Directory.CreateDirectory(Path.Combine(root, "assets")).FullName;
        string keep = Path.Combine(assets, "keep.png");
        string removed = Path.Combine(assets, "removed.png");
        string added = Path.Combine(assets, "added.png");
        WriteImage(keep, SKColors.Red);
        WriteImage(removed, SKColors.Blue);
        string removedProjectFile = Path.Combine(root, "removed.txt");
        string addedProjectDirectory = Path.Combine(root, "a-added");
        if (changeProject) File.WriteAllText(removedProjectFile, "removed");
        var context = TestShell.CreateEditorContextMock();
        context.Setup(x => x.GetService(typeof(Scene))).Returns(new Scene { Uri = new Uri(Path.Combine(root, "main.scene")) });
        using var startup = new PausedWatcher();
        using var browser = new FileBrowserTabViewModel(context.Object, null, startup.Service);
        var window = new Window { Content = new FileBrowserTabView { DataContext = browser }, Width = 480, Height = 600 };
        try
        {
            await startup.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await HeadlessTestHelpers.WaitUntilAsync(() => !browser.IsLoadingMediaFiles.Value);
            var projectItems = browser.ProjectDirectoryItems.ToArray();
            var favorites = browser.FavoriteItems.ToArray();
            var mediaItems = browser.MediaFileItems.ToArray();
            var retained = mediaItems.Single(item => item.FullPath == keep);
            var items = changeMedia ? browser.MediaFileItems : browser.ProjectDirectoryItems;
            var selected = changeMedia ? retained : projectItems.Single(item => item.FullPath == assets);
            if (changeProject) selected.IsExpanded.Value = true;
            window.Show();
            HeadlessTestHelpers.Render();
            var list = window.GetVisualDescendants().OfType<ListBox>()
                .First(control => control.IsVisible && ReferenceEquals(control.ItemsSource, items));
            list.SelectedItem = selected;
            Assert.That(list.SelectedItem, Is.SameAs(selected));
            int rescans = 0;
            using var subscription = browser.IsLoadingMediaFiles.Subscribe(loading => { if (loading) rescans++; });
            if (changeMedia)
            {
                File.Delete(removed);
                WriteImage(added, SKColors.Green);
            }
            if (changeProject)
            {
                File.Delete(removedProjectFile);
                Directory.CreateDirectory(addedProjectDirectory);
            }
            startup.Resume();
            await HeadlessTestHelpers.WaitUntilAsync(() => rescans > 0 && !browser.IsLoadingMediaFiles.Value);
            HeadlessTestHelpers.Render();
            if (changeProject)
            {
                Assert.That(browser.ProjectDirectoryItems.Select(item => item.FullPath),
                    Is.EqualTo(new[] { addedProjectDirectory, assets }));
                Assert.That(browser.ProjectDirectoryItems[1], Is.SameAs(selected));
                Assert.That(selected.IsExpanded.Value, Is.True);
            }
            else
                Assert.That(browser.ProjectDirectoryItems, Is.EqualTo(projectItems));
            Assert.That(browser.FavoriteItems, Is.EqualTo(favorites));
            Assert.That(list.SelectedItem, Is.SameAs(selected));
            Assert.That(browser.SelectedItems, Does.Contain(selected));
            Assert.That(browser.MediaFileItems.Single(item => item.FullPath == keep), Is.SameAs(retained));
            if (changeMedia)
                Assert.That(browser.MediaFileItems.Select(item => item.FullPath), Is.EquivalentTo(new[] { keep, added }));
            else
                Assert.That(browser.MediaFileItems, Is.EqualTo(mediaItems));
            HeadlessCapture.SaveIfRequested(window, nameof(FileBrowserWatchingTests), $"home-startup-{changeMedia}-{changeProject}");
        }
        finally { startup.Resume(); window.Close(); browser.Dispose(); Directory.Delete(root, true); }
    }

    [AvaloniaTest]
    [TestCase(FileBrowserViewMode.Icon, "added.txt")]
    [TestCase(FileBrowserViewMode.List, "added.txt")]
    [TestCase(FileBrowserViewMode.Tree, "added.txt")]
    [TestCase(FileBrowserViewMode.Icon, "added.belm")]
    [TestCase(FileBrowserViewMode.Tree, "added.belm")]
    public async Task Watcher_notifications_reconcile_visible_entries(FileBrowserViewMode mode, string addedName)
    {
        string root = Directory.CreateTempSubdirectory("beutl-browser-reconcile-").FullName;
        bool tree = mode == FileBrowserViewMode.Tree;
        string directory = tree ? Directory.CreateDirectory(Path.Combine(root, "assets")).FullName : root;
        string kept = Path.Combine(directory, "keep.png");
        string removed = Path.Combine(directory, "removed.txt");
        string added = Path.Combine(directory, addedName);
        WriteImage(kept, SKColors.Red);
        File.WriteAllText(removed, "remove me");
        using var startup = new PausedWatcher(enableNativeWatcher: false);
        using var browser = new FileBrowserTabViewModel(TestShell.CreateEditorContextMock().Object, null, startup.Service);
        try
        {
            browser.ViewMode.Value = mode;
            browser.RootPath.Value = root;
            await startup.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var folder = tree ? browser.TreeRootItems.Single() : null;
            if (folder is not null) folder.IsExpanded.Value = true;
            var items = folder?.Children ?? browser.Items;
            var keptItem = items.Single(item => item.FullPath == kept);
            await HeadlessTestHelpers.WaitUntilAsync(() => keptItem.Thumbnail.Value is not null
                && keptItem.MediaInfoText.Value is not null);
            var thumbnail = keptItem.Thumbnail.Value;
            var details = keptItem.MediaInfoText.Value;
            browser.SelectedItems.Add(keptItem);
            browser.SelectedItems.Add(items.Single(item => item.FullPath == removed));

            File.Delete(removed);
            File.WriteAllText(added, "new entry before the selection");
            // Deliver a watcher notification while startup catch-up and native events are paused.
            startup.Service.NotifyPathChanged(added);
            HeadlessTestHelpers.Settle();

            Assert.That(items.Select(item => item.FullPath), Is.EqualTo(new[] { added, kept }));
            Assert.That(items[1], Is.SameAs(keptItem));
            Assert.That(keptItem.Thumbnail.Value, Is.SameAs(thumbnail));
            Assert.That(keptItem.MediaInfoText.Value, Is.EqualTo(details));
            Assert.That(browser.SelectedItems, Is.EqualTo(new[] { keptItem }));
            if (folder is not null)
            {
                Assert.That(browser.TreeRootItems.Single(), Is.SameAs(folder));
                Assert.That(folder.IsExpanded.Value, Is.True);
            }
        }
        finally { browser.Dispose(); Directory.Delete(root, true); }
    }
