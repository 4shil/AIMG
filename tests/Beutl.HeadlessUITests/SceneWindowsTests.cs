using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.Views;
using Beutl.Views.Dialogs;
using Dock.Model.Core;
using FluentAvalonia.UI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Beutl.HeadlessUITests;

// A scene in a window of its own (#5306), with the main windows made as App makes them.
[TestFixture, NonParallelizable]
public sealed class SceneWindowsTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(30);

    [AvaloniaTest]
    public async Task A_scene_opens_in_its_own_window_from_the_scene_list()
    {
        await using Setup setup = await Setup.StartAsync(3);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        HeadlessTestHelpers.Settle();

        Button button = await setup.OpenSceneListAsync(second);
        Assert.That(button.IsEffectivelyEnabled, Is.True);
        HeadlessTestHelpers.Click(button);
        HeadlessTestHelpers.Settle();

        SceneWindow window = setup.WindowOf(second);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(window.IsVisible, Is.True);
            Assert.That(window.View.EditorArea.DataContext, Is.SameAs(setup.EditorOf(second)));
            Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(first)), "The main window shows what it showed.");
            Assert.That(setup.MainView.EditorHost.DataContext, Is.SameAs(setup.EditorOf(first)));
            Assert.That(IEditorWindowHost.Find(setup.EditorOf(second)), Is.SameAs(window));
            Assert.That(window.Owner, Is.Null, "It is independent on the desktop.");
        }
    }

    // The main window then shows the scene it showed before, and not merely another one it has.
    [AvaloniaTest]
    public async Task The_Scene_menu_opens_the_scene_on_screen_and_the_main_window_shows_the_one_before()
    {
        await using Setup setup = await Setup.StartAsync(4);
        Scene first = setup.Scenes[0], last = setup.Scenes[3];
        setup.Editors.ActivateTabItem(last);
        setup.Editors.ActivateTabItem(first);
        HeadlessTestHelpers.Settle();

        await RunAsync(Entry(setup.Main.Commands, Strings.Scene, Strings.OpenInOwnWindow));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.WindowOf(first).View.EditorArea.DataContext, Is.SameAs(setup.EditorOf(first)));
            Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(last)));
        }
    }

    [AvaloniaTest]
    public async Task The_command_is_off_for_the_last_scene_of_the_main_window()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        setup.Detach(second);

        HeadlessTestHelpers.Settle();
        Button button = await setup.OpenSceneListAsync(first);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.Main.MenuBar.OpenSceneInWindow.CanExecute(), Is.False);
            Assert.That(button.IsEffectivelyEnabled, Is.False);
            Assert.That(IsListedAsEnabled(setup.Main, MainViewExtension.OpenSceneInWindowCommandId), Is.False);
            // The window of a scene keeps to it and has no such entry.
            Assert.That(setup.ViewModelOf(second).Commands.MenuBar.OpenSceneInWindow.CanExecute(), Is.False);
        }
    }

    [AvaloniaTest]
    public async Task Undo_and_save_act_on_the_scene_of_their_own_window()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        setup.Detach(second);
        MenuBarViewModel own = setup.ViewModelOf(second).Commands.MenuBar;
        Edit(setup.EditorOf(first), 7);
        Edit(setup.EditorOf(second), 9);

        await own.Undo.ExecuteAsync();
        Assert.That((first.Duration.Value, second.Duration.Value), Is.EqualTo((MediaTime.FromSeconds(7), MediaTime.FromSeconds(30))));
        await setup.Main.MenuBar.Undo.ExecuteAsync();
        Assert.That(first.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(30)));

        Edit(setup.EditorOf(first), 7);
        Edit(setup.EditorOf(second), 9);
        await own.Save.ExecuteAsync();
        HeadlessTestHelpers.Settle();
        string saved = string.Format(MessageStrings.ItemSaved, setup.TabOf(second).FileName.Value);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((ReadDuration(first), ReadDuration(second)), Is.EqualTo((MediaTime.FromSeconds(30), MediaTime.FromSeconds(9))));
            Assert.That(MessagesIn(setup.WindowOf(second).View), Does.Contain(saved));
            Assert.That(MessagesIn(setup.MainView), Does.Not.Contain(saved));
        }
    }

    // While the save waits for its turn the user goes to the main window, and shows another project there.
    [AvaloniaTest]
    public async Task A_save_that_waits_saves_the_scene_of_its_window([Values] bool switchProject)
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        setup.Detach(second);
        Edit(setup.EditorOf(first), 7);
        Edit(setup.EditorOf(second), 9);
        string other = TwoMainWindows.WriteProject("other-project");

        Task save;
        using (await setup.Editors.WorkspaceFor(setup.Project).BeginProjectFileWriteAsync(CancellationToken.None))
        {
            save = setup.ViewModelOf(second).Commands.MenuBar.Save.ExecuteAsync();
            HeadlessTestHelpers.Settle();
            setup.Windows.GoTo(setup.Main);
            if (switchProject)
            {
                await TwoMainWindows.OpenProjectAsync(setup.Main, other);
                Assert.That(setup.WindowOf(second).IsVisible, Is.False, "It hides with its project.");
            }
        }

        await save.WaitAsync(s_timeout);
        Assert.That((ReadDuration(first), ReadDuration(second)), Is.EqualTo((MediaTime.FromSeconds(30), MediaTime.FromSeconds(9))));
    }

    // The dialogs and pickers of the commands used in the window show there and act on its scene. Removing the scene closes it.
    [AvaloniaTest]
    public async Task Import_Media_and_the_dialogs_of_the_Scene_menu_show_in_the_scene_window()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        var storage = new Mock<IStorageProvider>(MockBehavior.Strict);
        setup.CreatingSceneWindow = window => TestStorageProviderFactory.SetProvider(window, storage.Object);
        setup.Detach(second);
        SceneWindow window = setup.WindowOf(second);
        WindowCommands commands = setup.ViewModelOf(second).Commands;
        string picture = CreatePicture(setup.Project);
        storage.Setup(provider => provider.OpenFilePickerAsync(It.IsAny<FilePickerOpenOptions>())).ReturnsAsync([PickedFile(picture)]);

        await RunAsync(Entry(commands, Strings.File, Strings.ImportMedia));
        HeadlessTestHelpers.Settle();
        Assert.That((first.Children.Count, second.Children.Count), Is.EqualTo((0, 1)));

        Task creation = RunAsync(Entry(commands, Strings.Scene, Strings.CreateNewSceneMenu));
        CreateNewScene newScene = await DialogOnAsync<CreateNewScene>(window);
        Assert.That(DialogsOn(setup.MainWindow), Is.Empty);
        newScene.Hide();
        await creation;

        Task renaming = RunAsync(Entry(commands, Strings.Scene, Strings.RenameSceneMenu));
        FAContentDialog rename = await DialogOnAsync<FAContentDialog>(window);
        Assert.That(DialogsOn(setup.MainWindow), Is.Empty);
        rename.Hide();
        await renaming;
        await HeadlessTestHelpers.WaitUntilAsync(() => DialogsOn(window).Length == 0, s_timeout);

        // A scene with unsaved changes is not removed.
        await commands.MenuBar.Save.ExecuteAsync();
        Task removal = RunAsync(Entry(commands, Strings.Scene, Strings.RemoveFromProjectMenu));
        FAContentDialog confirmation = await DialogOnAsync<FAContentDialog>(window);
        Assert.That(DialogsOn(setup.MainWindow), Is.Empty);
        Confirm(confirmation);
        await removal;
        await HeadlessTestHelpers.WaitUntilAsync(() => !window.IsVisible, s_timeout, "The window of a removed scene stays.");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.Project.Items, Is.EqualTo(new[] { first }));
            Assert.That(setup.Editors.DetachedScenes, Is.Empty);
            Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(first)));
        }
    }

    // The main window always keeps a scene: when the last one of its own goes, the scene of the other window comes back.
    [AvaloniaTest]
    public async Task Removing_the_last_scene_of_the_main_window_gives_back_the_scene_of_its_own_window()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        setup.Detach(second);
        SceneWindow window = setup.WindowOf(second);

        SceneRemovalResult result = await setup.Editors.RemoveSceneFromProjectAsync(
            setup.Main.ProjectService, setup.Project, first, CancellationToken.None);
        Assert.That(result, Is.EqualTo(SceneRemovalResult.Removed));
        await HeadlessTestHelpers.WaitUntilAsync(() => !window.IsVisible, s_timeout, "The scene stays in its own window.");
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.Editors.DetachedScenes, Is.Empty);
            Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(second)));
            Assert.That(setup.MainView.EditorHost.DataContext, Is.SameAs(setup.EditorOf(second)));
        }
    }

    // The keys of the window reach its commands, which act on its scene.
    [AvaloniaTest]
    public async Task Keys_in_the_scene_window_run_its_commands()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        setup.Detach(second);
        SceneWindow window = setup.WindowOf(second);
        WindowCommands commands = setup.ViewModelOf(second).Commands;
        Edit(setup.EditorOf(first), 7);
        Edit(setup.EditorOf(second), 9);
        setup.Windows.GoTo(window);
        Assert.That(window.View.Focus(), Is.True);

        Press(window, "main.undo");
        // The undo goes on after the key.
        await HeadlessTestHelpers.WaitUntilAsync(
            () => second.Duration.Value == MediaTime.FromSeconds(30), s_timeout, "The key did not undo in the scene window.");
        Assert.That(first.Duration.Value, Is.EqualTo(MediaTime.FromSeconds(7)));

        Press(window, MainViewExtension.ShowCommandPaletteCommandId);
        Assert.That((commands.CommandPalette.IsOpen.Value, setup.Main.CommandPalette.IsOpen.Value), Is.EqualTo((true, false)));
        commands.CommandPalette.Close();
        HeadlessTestHelpers.Settle();
    }

    [AvaloniaTest]
    public async Task Picking_the_scene_in_the_list_or_with_the_tab_switcher_brings_its_window_to_the_front()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        setup.Detach(second);
        SceneWindow window = setup.WindowOf(second);

        setup.Windows.GoTo(setup.MainWindow);
        await setup.OpenSceneListAsync(second);
        ListBox list = setup.SceneList();
        list.SelectedItem = setup.TabOf(second);
        HeadlessTestHelpers.Settle();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(window.IsActive, Is.True, "The list did not bring the window to the front.");
            Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(first)));
            Assert.That(list.SelectedItem, Is.SameAs(setup.TabOf(first)), "The list marks the scene of the main window.");
        }

        setup.Windows.GoTo(setup.MainWindow);
        Assert.That(setup.MainView.Focus(), Is.True);
        TabSwitcherViewModel switcher = setup.Main.TabSwitcher;
        setup.MainWindow.KeyPress(Key.Tab, RawInputModifiers.Control, PhysicalKey.None, null);
        HeadlessTestHelpers.Settle();
        Assert.That(switcher.IsOpen.Value, Is.True);
        TabSwitcherItem picked = switcher.Documents.Single(item => item.Document == setup.TabOf(second));
        switcher.Select(TabSwitcherGroup.Documents, switcher.Documents.IndexOf(picked));
        setup.MainWindow.KeyRelease(Key.LeftCtrl, RawInputModifiers.None, PhysicalKey.None, null);
        HeadlessTestHelpers.Settle();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(window.IsActive, Is.True, "The tab switcher did not bring the window to the front.");
            Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(first)));
            Assert.That(TopLevel.GetTopLevel(window.FocusManager?.GetFocusedElement() as Visual), Is.SameAs(window), "The focus stays behind.");
        }
    }

    [AvaloniaTest]
    public async Task Closing_the_scene_window_gives_the_scene_back_with_its_history()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        EditViewModel editor = setup.EditorOf(second);
        setup.Detach(second);
        Edit(editor, 9);

        setup.WindowOf(second).Close();
        HeadlessTestHelpers.Settle();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(setup.Editors.DetachedScenes, Is.Empty);
            Assert.That(setup.Editors.SelectedTabItem.Value, Is.SameAs(setup.TabOf(second)));
            Assert.That(setup.EditorOf(second), Is.SameAs(editor), "The scene stays open.");
            Assert.That(editor.HistoryManager.CanUndo, Is.True);
            Assert.That(setup.MainView.EditorHost.DataContext, Is.SameAs(editor));
            Assert.That(IEditorWindowHost.Find(editor), Is.SameAs(setup.MainWindow));
        }
    }

    [AvaloniaTest]
    public async Task Closing_the_main_window_closes_its_scene_windows()
    {
        await using Setup setup = await Setup.StartAsync(2, windows: 2);
        Scene second = setup.Scenes[1];
        setup.Detach(second);
        SceneWindow window = setup.WindowOf(second);

        await setup.Windows.CloseAsync(setup.Main);
        setup.Windows.Forget(setup.Main);

        Assert.That(window.IsVisible, Is.False);
        Assert.That(window.PlatformImpl, Is.Null, "It has closed, and not only hidden.");
    }

    [AvaloniaTest]
    public async Task Switching_projects_hides_the_scene_window_and_brings_it_back()
    {
        await using Setup setup = await Setup.StartAsync(2);
        Scene first = setup.Scenes[0], second = setup.Scenes[1];
        setup.Editors.ActivateTabItem(first);
        EditViewModel editor = setup.EditorOf(second);
        setup.Detach(second);
        SceneWindow window = setup.WindowOf(second);
        string otherProject = TwoMainWindows.WriteProject("other-project");
        bool? shown = null;
        using IDisposable following = setup.Editors.IsSelectedEditor(editor).Subscribe(value => shown = value);

        await TwoMainWindows.OpenProjectAsync(setup.Main, otherProject);
        Assert.That((window.IsVisible, shown), Is.EqualTo((false, (bool?)false)));

        await TwoMainWindows.OpenProjectAsync(setup.Main, setup.ProjectFile);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((window.IsVisible, shown), Is.EqualTo((true, (bool?)true)));
            Assert.That(window.View.EditorArea.DataContext, Is.SameAs(editor));
