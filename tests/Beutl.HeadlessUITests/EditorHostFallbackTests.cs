using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Collections;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Language;
using Beutl.Media;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.HeadlessUITests;

// Guards EditorHostFallback: its layout, its sync with RecentProjects, the pictures and the progress on the entry being
// opened. The width checks read layout bounds, not pixels: capturing the frame of an inflated shell view crashes the
// headless host on software Vulkan.
[TestFixture, NonParallelizable]
public class EditorHostFallbackTests
{
    private const double RailWidth = 256;
    private const double GridSideMargin = 16;

    private static ListBox RecentList(EditorHostFallback view) => view.FindControl<ListBox>("recentList")!;

    private static TabStrip LayoutTabs(EditorHostFallback view) => view.FindControl<TabStrip>("layoutTabs")!;

    private static string[] Shown(EditorHostFallback view)
        => [.. RecentList(view).Items.Cast<RecentProjectItem>().Select(x => x.FullName)];

    private static ListBoxItem Row(ListBox list, string path) => list.GetRealizedContainers().OfType<ListBoxItem>()
        .Single(item => ((RecentProjectItem)item.DataContext!).FullName == path);

    // Replaces the recent projects and the layout for the test, and puts them back when disposed.
    private sealed class RecentProjectsScope : IDisposable
    {
        private readonly ViewConfig _viewConfig = TestShell.Configuration.ViewConfig;
        private readonly string[] _files;
        private readonly RecentProjectsLayout _layout;

        public RecentProjectsScope(RecentProjectsLayout layout, params string[] files)
        {
            _files = [.. _viewConfig.RecentProjects];
            _layout = _viewConfig.RecentProjectsLayout.Value;
            _viewConfig.RecentProjectsLayout.Value = layout;
            _viewConfig.RecentProjects.Replace(files);
        }

        public void Dispose()
        {
            _viewConfig.RecentProjectsLayout.Value = _layout;
            _viewConfig.RecentProjects.Replace(_files);
        }
    }

    private static string[] CreateProjectFiles(string name, int count)
    {
        string directory = TestShell.NewWorkspace(name + "-" + Guid.NewGuid().ToString("N"));
        return Enumerable.Range(0, count)
            .Select(i =>
            {
                string folder = Path.Combine(directory, $"project{i}");
                Directory.CreateDirectory(folder);
                string file = Path.Combine(folder, $"project{i}.bep");
                File.WriteAllText(file, "{}");
                return file;
            })
            .ToArray();
    }

    private static async Task WaitForItemsAsync(EditorHostFallback view)
    {
        await HeadlessTestHelpers.WaitUntilAsync(
            () => RecentList(view).Items.Cast<RecentProjectItem>().All(item => item.Status.Value is not null));
        HeadlessTestHelpers.Render();
    }

    // The tiles after a project that goes move up to close the gap instead of jumping. A resize, which lays them out
    // in new lines, takes them straight there.
    [AvaloniaTest]
    public async Task Tiles_after_a_removed_project_move_up_and_a_resize_lays_them_out_at_once()
    {
        string[] files = CreateProjectFiles("recent-motion", 5);
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, files);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };
        try
        {
            window.Show();
            await WaitForItemsAsync(view);
            ListBox list = RecentList(view);
            ListBoxItem[] after = [.. files[1..].Select(file => Row(list, file))];
            await UntilMoving(after);
            Point[] before = [.. after.Select(tile => tile.Bounds.Position)];

            TestShell.Configuration.ViewConfig.RecentProjects.Remove(files[0]);
            await HeadlessTestHelpers.WaitUntilAsync(() => !Shown(view).Contains(files[0]));
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(after.Select(tile => tile.Bounds.Position), Is.Not.EqualTo(before));
                Assert.That(after.Where(ImplicitMotion.IsActive), Is.EquivalentTo(after), "A tile jumped to close the gap.");
            });

            await UntilMoving(after);
            before = [.. after.Select(tile => tile.Bounds.Position)];
            window.Width = 700;
            window.UpdateLayout();
            Assert.Multiple(() =>
            {
                Assert.That(after.Select(tile => tile.Bounds.Position), Is.Not.EqualTo(before));
                Assert.That(after.Where(ImplicitMotion.IsActive), Is.Empty, "A tile moved across on a resize.");
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }

        static Task UntilMoving(ListBoxItem[] tiles) => HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return tiles.All(ImplicitMotion.IsActive);
        }, message: "The tiles did not start moving with their layout.");
    }

    [AvaloniaTest]
    public void The_sheet_takes_the_room_beside_the_rail_on_a_wide_window()
    {
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            Control rail = view.FindControl<Control>("rail")!;
            ListBox list = RecentList(view);
            Assert.Multiple(() =>
            {
                Assert.That(rail.Bounds.Width, Is.EqualTo(RailWidth));
                Assert.That(list.TranslatePoint(default, view)!.Value.X, Is.EqualTo(RailWidth));
                Assert.That(list.Bounds.Width, Is.EqualTo(1200 - RailWidth));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    [TestCase(320)]
    [TestCase(480)]
    public void The_rail_moves_above_the_sheet_on_a_narrow_window(int width)
    {
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = width, Height = 600 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            Control rail = view.FindControl<Control>("rail")!;
            ListBox list = RecentList(view);
            Button createNew = view.FindControl<Button>("createNewButton")!;
            Assert.Multiple(() =>
            {
                Assert.That(rail.Bounds.Width, Is.EqualTo(width));
                Assert.That(list.Bounds.Width, Is.EqualTo(width));
                Assert.That(list.TranslatePoint(default, view)!.Value.Y, Is.GreaterThanOrEqualTo(rail.Bounds.Bottom));
                Assert.That(list.Bounds.Height, Is.GreaterThan(0), "The sheet must keep room to scroll.");
                Assert.That(createNew.TranslatePoint(new Point(createNew.Bounds.Width, 0), view)!.Value.X, Is.LessThanOrEqualTo(width));
                Assert.That(LayoutTabs(view).TranslatePoint(new Point(LayoutTabs(view).Bounds.Width, 0), view)!.Value.X, Is.LessThanOrEqualTo(width));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // A cell is at least 232 wide, and the cells of a row fill the list between its margins.
    [AvaloniaTest]
    [TestCase(1200, 3)]
    [TestCase(1600, 5)]
    [TestCase(480, 1)]
    public void The_grid_fills_each_row_with_frames_of_one_shape(int width, int columns)
    {
        string[] files = CreateProjectFiles("grid", 6);
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, files);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = width, Height = 900 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);

            ListBox list = RecentList(view);
            ListBoxItem[] rows = [.. files.Select(file => Row(list, file))];
            double cellWidth = Math.Floor((list.Bounds.Width - (GridSideMargin * 2)) / columns);
            WideFramePanel frame = rows[0].GetVisualDescendants().OfType<WideFramePanel>().Single();
            int firstRow = rows.Count(row => row.Bounds.Y == rows[0].Bounds.Y);
            Assert.Multiple(() =>
            {
                Assert.That(firstRow, Is.EqualTo(columns));
                Assert.That(rows.Select(row => row.Bounds.Width), Is.All.EqualTo(cellWidth));
                Assert.That(frame.Bounds.Height, Is.EqualTo(frame.Bounds.Width * 9 / 16).Within(1));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // Regression: replacing the whole list with a different item count must keep the view in sync.
    [AvaloniaTest]
    public void Recent_list_follows_whole_list_replacements()
    {
        IListProperty<string> recentProjects = TestShell.Configuration.ViewConfig.RecentProjects;
        string[] original = [.. recentProjects];
        string directory = Path.Combine(Path.GetTempPath(), "beutl-recent-projects");
        string a = Path.Combine(directory, "a.bep");
        string b = Path.Combine(directory, "b.bep");
        string c = Path.Combine(directory, "c.bep");
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();

            void AssertShows(params string[] expected)
            {
                HeadlessTestHelpers.Render();
                Assert.That(Shown(view), Is.EqualTo(expected));
            }

            recentProjects.Clear();
            recentProjects.AddRange(new[] { a, b });
            AssertShows(a, b);

            recentProjects.Replace(Array.Empty<string>());
            AssertShows();

            recentProjects.Replace([a, b, c]);
            AssertShows(a, b, c);

            recentProjects.Replace([c]);
            AssertShows(c);
        }
        finally
        {
            recentProjects.Replace(original);
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The file system's access times would not do: most Windows volumes do not update them.
    [AvaloniaTest]
    public void The_project_opened_last_comes_first()
    {
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        string[] files = CreateProjectFiles("order", 3);
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, files);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();
            Assert.That(Shown(view), Is.EqualTo(files));

            viewConfig.UpdateRecentProject(files[2]);
            HeadlessTestHelpers.Render();

            Assert.That(Shown(view), Is.EqualTo(new[] { files[2], files[0], files[1] }));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void Only_the_most_recent_projects_are_shown()
    {
        string directory = Path.Combine(Path.GetTempPath(), "beutl-recent-many");
        string[] files = [.. Enumerable.Range(0, RecentProjectsFeed.MaxShownProjects + 5)
            .Select(i => Path.Combine(directory, $"p{i}.bep"))];
        using var recent = new RecentProjectsScope(RecentProjectsLayout.List, files);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();
            HeadlessTestHelpers.Render();

            Assert.That(Shown(view), Is.EqualTo(files.Take(RecentProjectsFeed.MaxShownProjects)));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void Scenes_opened_on_their_own_are_not_listed()
    {
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        string[] savedFiles = [.. viewConfig.RecentFiles];
        string project = CreateProjectFiles("only-projects", 1)[0];
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, project);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            viewConfig.RecentFiles.Replace([Path.ChangeExtension(project, ".scene"), project]);
            window.Show();
            HeadlessTestHelpers.Render();

            Assert.That(Shown(view), Is.EqualTo(new[] { project }));
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
            viewConfig.RecentFiles.Replace(savedFiles);
        }
    }

    [AvaloniaTest]
    [TestCase(RecentProjectsLayout.Grid)]
    [TestCase(RecentProjectsLayout.List)]
    public async Task A_saved_picture_replaces_the_placeholder(RecentProjectsLayout layout)
    {
        string[] files = CreateProjectFiles("picture", 2);
        using (var picture = new Bitmap(320, 180))
        {
            ProjectThumbnailService.Save(picture, files[0]);
        }

        using var recent = new RecentProjectsScope(layout, files);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();
            await WaitForItemsAsync(view);

            ListBox list = RecentList(view);
            Image Picture(string file) => Row(list, file).GetVisualDescendants().OfType<Image>().Single();
            RecentProjectItem Item(string file) => (RecentProjectItem)Row(list, file).DataContext!;
            Assert.Multiple(() =>
            {
                Assert.That(Picture(files[0]).Source, Is.Not.Null);
                Assert.That(Item(files[0]).HasNoThumbnail.Value, Is.False);
                Assert.That(Picture(files[1]).Source, Is.Null);
                Assert.That(Item(files[1]).HasNoThumbnail.Value, Is.True);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task The_layout_choice_is_kept_and_keeps_the_entries()
    {
        ViewConfig viewConfig = TestShell.Configuration.ViewConfig;
        string[] files = CreateProjectFiles("layout", 2);
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, files);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();
            await WaitForItemsAsync(view);
            ListBox list = RecentList(view);
            Assert.Multiple(() =>
            {
                Assert.That(list.Classes.Contains("grid"), Is.True);
                Assert.That(Row(list, files[0]).GetVisualDescendants().OfType<WideFramePanel>(), Is.Not.Empty);
            });

            LayoutTabs(view).SelectedIndex = 1;
            HeadlessTestHelpers.Render(2);
            Assert.Multiple(() =>
            {
                Assert.That(viewConfig.RecentProjectsLayout.Value, Is.EqualTo(RecentProjectsLayout.List));
                Assert.That(list.Classes.Contains("grid"), Is.False);
                Assert.That(Shown(view), Is.EqualTo(files));
                Assert.That(Row(list, files[0]).GetVisualDescendants().OfType<WideFramePanel>(), Is.Empty);
                Assert.That(Row(list, files[0]).Bounds.Width, Is.EqualTo(list.Bounds.Width).Within(8));
                Assert.That(Row(list, files[0]).TranslatePoint(default, list)!.Value.Y, Is.LessThan(16));
            });

            var next = new EditorHostFallback { DataContext = TestShell.MainViewModel };
            Assert.Multiple(() =>
            {
                Assert.That(LayoutTabs(next).SelectedIndex, Is.EqualTo(1));
                Assert.That(RecentList(next).Classes.Contains("grid"), Is.False);
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // A project's close renews its picture behind the editor, so the next showing has to read it.
    [AvaloniaTest]
    public async Task The_pictures_are_let_go_while_hidden_and_read_again_when_shown()
    {
        string file = CreateProjectFiles("hidden", 1)[0];
        using (var picture = new Bitmap(320, 180))
        {
            ProjectThumbnailService.Save(picture, file);
        }

        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, file);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();
            await WaitForItemsAsync(view);
            RecentProjectItem shown = RecentList(view).Items.Cast<RecentProjectItem>().Single();
            Assert.That(shown.Thumbnail.Value, Is.Not.Null);

            view.IsVisible = false;
            HeadlessTestHelpers.Render();
            Assert.Multiple(() =>
            {
                Assert.That(RecentList(view).Items, Is.Empty);
                Assert.That(shown.Thumbnail.Value, Is.Null);
            });

            view.IsVisible = true;
            HeadlessTestHelpers.Render();
            await WaitForItemsAsync(view);
            Assert.That(RecentList(view).Items.Cast<RecentProjectItem>().Single().Thumbnail.Value, Is.Not.Null);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task An_entry_says_when_its_file_is_gone()
    {
        string file = CreateProjectFiles("gone", 1)[0];
        File.Delete(file);
        using var recent = new RecentProjectsScope(RecentProjectsLayout.Grid, file);
        var view = new EditorHostFallback { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1200, Height = 800 };

        try
        {
            window.Show();
            await WaitForItemsAsync(view);

            RecentProjectItem item = RecentList(view).Items.Cast<RecentProjectItem>().Single();
            Assert.Multiple(() =>
            {
                Assert.That(item.IsMissing.Value, Is.True);
                Assert.That(item.Status.Value, Is.EqualTo(MessageStrings.FileDoesNotExist));
            });
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void A_project_goes_by_its_name()
    {
        string folder = Path.Combine(Path.GetTempPath(), "Trailer");
        using var project = new RecentProjectItem(Path.Combine(folder, "Trailer.bep"));
        Assert.Multiple(() =>
