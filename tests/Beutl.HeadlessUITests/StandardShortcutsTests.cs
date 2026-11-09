using System.Runtime.InteropServices;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.TerminalTab.ViewModels;
using Beutl.Editor.Components.TerminalTab.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Helpers;
using Beutl.Pages;
using Beutl.Pages.SettingsPages;
using Beutl.ProjectSystem;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Beutl.ViewModels.SettingsPages;
using Beutl.Views;
using Dock.Model.Core;
using FluentAvalonia.UI.Controls;
using RoyalTerminal.Avalonia.Controls;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class StandardShortcutsTests
{
    [AvaloniaTest]
    [TestCase("main.showSettings", "Cmd+OemComma")]
    [TestCase("main.closeTab", "Cmd+W")]
    [TestCase("main.closeProject", "Cmd+Shift+W")]
    [TestCase("main.showTutorials", "Cmd+Shift+OemQuestion")]
    [TestCase("main.minimizeWindow", "Cmd+M")]
    [TestCase("main.toggleFullScreen", "Cmd+Ctrl+F")]
    [TestCase("timeline.zoomIn", "Cmd+OemPlus")]
    [TestCase("timeline.zoomIn", "Cmd+Shift+OemPlus")]
    [TestCase("timeline.zoomOut", "Cmd+OemMinus")]
    [TestCase("timeline.resetZoom", "Cmd+D0")]
    public void A_standard_macOS_key_belongs_to_its_command_alone(string id, string gesture)
        => Assert.That(GetMacOSShortcutOwners(gesture), Is.EqualTo(new[] { id }));

    [AvaloniaTest]
    [TestCase("Cmd+A", "timeline.selectAll", "graphEditor.selectAll", "pathEditor.selectAll")]
    [TestCase("Cmd+Shift+A", "timeline.deselectAll", "graphEditor.deselectAll")]
    public void A_macOS_selection_shortcut_is_shared_by_its_editor_contexts(string gesture, params string[] ids)
        => Assert.That(GetMacOSShortcutOwners(gesture), Is.EquivalentTo(ids));

    private static string[] GetMacOSShortcutOwners(string gesture)
    {
        KeyGesture expected = KeyGesture.Parse(gesture);
        return [.. TestShell.MainViewModel.ContextCommandManager.GetDefinitions()
            .Where(entry => entry.KeyGestures.Any(g => g.Platform == OSPlatform.OSX && expected.Equals(g.KeyGesture)))
            .Select(entry => entry.Definition.Id)];
    }

    // Undo in a text box: the regression that key equivalents caused, since the menu takes the key before the box.
    [AvaloniaTest]
    public void An_edit_entry_undoes_the_focused_text_box_and_not_the_editor()
    {
        using var fixture = new TextBoxFixture();
        fixture.Window.KeyTextInput("hello");
        HeadlessTestHelpers.Settle();
        var fallback = new RecordingCommand();

        new FocusedEditCommand(StandardEditAction.Undo, fallback, fixture.Window).Execute(null);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(fixture.Box.Text ?? "", Is.Empty);
            Assert.That(fallback.Runs, Is.Zero);
        });

        new FocusedEditCommand(StandardEditAction.Redo, fallback, fixture.Window).Execute(null);
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(fixture.Box.Text, Is.EqualTo("hello"));
            Assert.That(fallback.Runs, Is.Zero);
        });
    }

    [AvaloniaTest]
    public void The_other_edit_entries_reach_the_focused_text_box()
    {
        using var fixture = new TextBoxFixture();
        fixture.Window.KeyTextInput("hello");
        HeadlessTestHelpers.Settle();
        var fallback = new RecordingCommand();
        void Run(StandardEditAction action)
        {
            new FocusedEditCommand(action, fallback, fixture.Window).Execute(null);
            HeadlessTestHelpers.Settle();
        }

        Run(StandardEditAction.SelectAll);
        Assert.That(fixture.Box.SelectedText, Is.EqualTo("hello"));

        Run(StandardEditAction.Copy);
        Run(StandardEditAction.Cut);
        Assert.That(fixture.Box.Text ?? "", Is.Empty);

        Run(StandardEditAction.Paste);
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Box.Text, Is.EqualTo("hello"));
            Assert.That(fallback.Runs, Is.Zero);
        });
    }

    [AvaloniaTest]
    public void A_panel_that_handles_the_key_gets_it_with_the_modifier_of_the_platform()
    {
        var fallback = new RecordingCommand();
        var panel = new Border { Focusable = true };
        KeyEventArgs? seen = null;
        panel.KeyDown += (_, e) =>
        {
            seen = e;
            e.Handled = true;
        };
        var window = new Window { Content = panel };
        window.Show();
        try
        {
            panel.Focus();
            new FocusedEditCommand(StandardEditAction.Copy, fallback, window).Execute(null);

            Assert.Multiple(() =>
            {
                Assert.That(FocusedEditCommand.GetKeyGesture(StandardEditAction.Copy).Matches(seen), Is.True);
                Assert.That(seen!.Source, Is.SameAs(panel));
                Assert.That(fallback.Runs, Is.Zero);
            });
        }
        finally
        {
            window.Close();
        }
    }

    // A key map can give the entry another key, and the standard one to another command.
    [AvaloniaTest]
    public void An_entry_hands_over_the_key_it_shows()
    {
        var shown = new KeyGesture(Key.U, KeyModifiers.Meta | KeyModifiers.Alt);
        var panel = new Border { Focusable = true };
        KeyEventArgs? seen = null;
        panel.KeyDown += (_, e) =>
        {
            seen = e;
            e.Handled = true;
        };
        var window = new Window { Content = panel };
        window.Show();
        try
        {
            panel.Focus();
            new FocusedEditCommand(StandardEditAction.Undo, new RecordingCommand(), window, shown).Execute(null);

            Assert.That(shown.Matches(seen), Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    // A text box knows only the standard keys, and what it leaves would bubble to the command with that key.
    [AvaloniaTest]
    public void A_text_box_gets_the_standard_key_whichever_the_entry_shows()
    {
        using var fixture = new TextBoxFixture();
        fixture.Window.KeyTextInput("hello");
        HeadlessTestHelpers.Settle();
        var shown = new KeyGesture(Key.U, KeyModifiers.Meta | KeyModifiers.Alt);

        new FocusedEditCommand(StandardEditAction.Undo, new RecordingCommand(), fixture.Window, shown).Execute(null);
        HeadlessTestHelpers.Settle();

        Assert.That(fixture.Box.Text ?? "", Is.Empty);
    }

    // Without a scene the fallbacks are off, as in the dialog that creates one, and the menu must not be.
    [AvaloniaTest]
    public void A_focused_text_input_enables_an_entry_whose_fallback_is_off()
    {
        var fallback = new RecordingCommand { CanRun = false };
        var box = new TextBox();
        var panel = new Border { Focusable = true };
        var window = new Window { Content = new StackPanel { Children = { box, panel } } };
        window.Show();
        var command = new FocusedEditCommand(StandardEditAction.Copy, fallback, window);
        int changes = 0;
        command.CanExecuteChanged += (_, _) => changes++;
        using IDisposable following = command.FollowFocus();
        try
        {
            panel.Focus();
            Assert.That(command.CanExecute(null), Is.False);

            int before = changes;
            box.Focus();
            Assert.Multiple(() =>
            {
                Assert.That(command.CanExecute(null), Is.True);
                Assert.That(changes, Is.GreaterThan(before));
            });

            before = changes;
            panel.Focus();
            Assert.Multiple(() =>
            {
                Assert.That(command.CanExecute(null), Is.False);
                Assert.That(changes, Is.GreaterThan(before));
            });
        }
        finally
        {
            window.Close();
        }
    }

    // A key does what it does without the menu: Cut only reaches a panel that handles it. Undo acted on the editor from
    // anywhere before the entries sent it to the focus, and choosing an entry with the mouse names the selected clip.
    [AvaloniaTest]
    [TestCase(StandardEditAction.Cut, true, 0)]
    [TestCase(StandardEditAction.Copy, true, 0)]
    [TestCase(StandardEditAction.Paste, true, 0)]
    [TestCase(StandardEditAction.SelectAll, true, 0)]
    [TestCase(StandardEditAction.Undo, true, 1)]
    [TestCase(StandardEditAction.Redo, true, 1)]
    [TestCase(StandardEditAction.Cut, false, 1)]
    [TestCase(StandardEditAction.SelectAll, false, 1)]
    [TestCase(StandardEditAction.Delete, false, 1)]
    [TestCase(StandardEditAction.Delete, true, 1)]
    public void What_no_control_takes_falls_back_unless_a_key_has_no_panel_for_it(StandardEditAction action, bool isKey, int runs)
    {
        var fallback = new RecordingCommand();
        var panel = new Border { Focusable = true };
        var window = new Window { Content = panel };
        window.Show();
        try
        {
            panel.Focus();
            new FocusedEditCommand(action, fallback, window) { IsKeyEquivalent = () => isKey }.Execute(null);

            Assert.That(fallback.Runs, Is.EqualTo(runs));
        }
        finally
        {
            window.Close();
        }
    }

    // The terminal is a text input that lets the key through; the clip behind it must stay out of it.
    [AvaloniaTest]
    public void A_text_input_that_leaves_the_key_gets_no_fallback()
    {
        var fallback = new RecordingCommand();
        var terminal = new Border { Focusable = true };
        ContextCommandInput.SetIsTextInput(terminal, true);
        var window = new Window { Content = terminal };
        window.Show();
        try
        {
            terminal.Focus();
            new FocusedEditCommand(StandardEditAction.Paste, fallback, window).Execute(null);

            Assert.That(fallback.Runs, Is.Zero);
        }
        finally
        {
            window.Close();
        }
    }

    // A text box leaves Right alone at its end and Left at its start, and the key bubbles to the editor around it.
    [AvaloniaTest]
    [TestCase(Key.Right, 3)]
    [TestCase(Key.Left, 0)]
    public async Task A_key_that_a_text_box_leaves_does_not_move_the_playhead(Key key, int caret)
    {
        (Window window, MainView view, EditViewModel editor) = await ShowEditorAsync($"shortcuts-caret-{key}");
        var clock = (IEditorClock)editor.GetService(typeof(IEditorClock))!;
        MediaTime start = MediaTime.FromSeconds(1);
        clock.Seek(start);
        Panel panel = view.GetVisualDescendants().OfType<EditorHostView>().Single().GetVisualDescendants().OfType<Panel>().First();
        var box = new TextBox { Text = "abc", CaretIndex = caret };
        var other = new Border { Focusable = true };
        panel.Children.Add(box);
        panel.Children.Add(other);
        try
        {
            HeadlessTestHelpers.Render();
            box.Focus();
            box.RaiseEvent(KeyDown(box, key, KeyModifiers.None));
            HeadlessTestHelpers.Settle();
            Assert.That(clock.CurrentTime.Value, Is.EqualTo(start));

            // The same key anywhere else in the editor still moves it.
            other.Focus();
            other.RaiseEvent(KeyDown(other, key, KeyModifiers.None));
            HeadlessTestHelpers.Settle();
            Assert.That(clock.CurrentTime.Value, Is.Not.EqualTo(start));
        }
        finally
        {
            panel.Children.Remove(box);
            panel.Children.Remove(other);
            await CloseAsync(window, view);
        }
    }

    // A dialog does not always take the focus: with no default button it can stay on what the dialog covers.
    [AvaloniaTest]
    [TestCase(true)]
    [TestCase(false)]
    public async Task A_dialog_keeps_the_entries_of_the_menu_bar_from_acting_behind_it(bool focusInDialog)
    {
        (Window window, MainView view, EditViewModel editor) = await ShowEditorAsync($"shortcuts-dialog-{focusInDialog}");
        var button = new Button { Content = "OK" };
        var dialog = new FAContentDialog { Content = button };
        var fallback = new RecordingCommand();
        BeutlDockFactory factory = editor.DockHost.Factory;
        BeutlToolDockable tool = FocusFirstTool(factory);
        int keys = 0;
        view.AddHandler(InputElement.KeyDownEvent, (_, _) => keys++, RoutingStrategies.Tunnel);
        try
        {
            _ = dialog.ShowAsync(window);
            HeadlessTestHelpers.Settle();
            if (focusInDialog)
                button.Focus();
            else
                view.Focus();

            new FocusedEditCommand(StandardEditAction.Paste, fallback, window).Execute(null);
            TestShell.MainViewModel.MenuBar.CloseTab.Execute();
            TestShell.MainViewModel.MenuBar.ShowTutorials.Execute();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(fallback.Runs, Is.Zero);
                Assert.That(keys, Is.Zero);
                Assert.That(factory.EnumerateTools(), Does.Contain(tool));
                Assert.That(FocusedEditCommand.IsDialogOpen(window), Is.True);
                Assert.That(
                    OverlayLayer.GetOverlayLayer(window)!.GetVisualDescendants().OfType<FAContentDialog>().Count(),
                    Is.EqualTo(1));
            });
        }
        finally
        {
            dialog.Hide();
            HeadlessTestHelpers.Settle();
            await CloseAsync(window, view);
        }
    }

    [AvaloniaTest]
    public void An_edit_entry_is_enabled_as_its_fallback_is()
    {
        var fallback = new RecordingCommand { CanRun = false };
        var window = new Window();
        var command = new FocusedEditCommand(StandardEditAction.Undo, fallback, window);
        int changes = 0;
        command.CanExecuteChanged += (_, _) => changes++;

        Assert.That(command.CanExecute(null), Is.False);

        fallback.CanRun = true;
        fallback.RaiseCanExecuteChanged();

        Assert.Multiple(() =>
        {
            Assert.That(command.CanExecute(null), Is.True);
            Assert.That(changes, Is.EqualTo(1));
        });
    }

    [AvaloniaTest]
    public async Task Close_tab_closes_the_focused_tool_tab_from_the_menu_and_the_key_and_keeps_the_focus_in_the_view()
    {
        (Window window, MainView view, EditViewModel editor) = await ShowEditorAsync("shortcuts-close-tab");
        BeutlDockFactory factory = editor.DockHost.Factory;
        try
        {
            BeutlToolDockable first = FocusFirstTool(factory);
            HeadlessTestHelpers.Render(2);
            var inside = (Control)view.GetVisualDescendants().OfType<ToolTabContent>()
                .First(content => ReferenceEquals(content.DataContext, first)).Content!;
            inside.Focusable = true;
            inside.Focus();
            TestShell.MainViewModel.MenuBar.CloseTab.Execute();
            HeadlessTestHelpers.Settle();
            Assert.That(factory.EnumerateTools(), Does.Not.Contain(first));
            Assert.That(window.FocusManager?.GetFocusedElement(), Is.Not.Null.And.Not.SameAs(inside));

            view.Focus();
            BeutlToolDockable second = FocusFirstTool(factory);
            Press(window, GetGesture(MainViewExtension.CloseTabCommandId));
            Assert.That(factory.EnumerateTools(), Does.Not.Contain(second));
        }
        finally
        {
            await CloseAsync(window, view);
        }
    }

    [AvaloniaTest]
    public async Task Close_tab_leaves_the_preview_which_cannot_close()
    {
        (Window window, MainView view, EditViewModel editor) = await ShowEditorAsync("shortcuts-close-preview");
        BeutlDockFactory factory = editor.DockHost.Factory;
        try
        {
            IDockable player = BeutlDockFactory.Traverse(editor.DockHost.Layout.Value).First(d => d is PlayerToolDockable);
            factory.SetActiveDockable(player);
            factory.SetFocusedDockable((IDock)player.Owner!, player);
            HeadlessTestHelpers.Settle();
            int tools = factory.EnumerateTools().Count();

            TestShell.MainViewModel.MenuBar.CloseTab.Execute();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(factory.EnumerateTools().Count(), Is.EqualTo(tools));
                Assert.That(BeutlDockFactory.Traverse(editor.DockHost.Layout.Value), Does.Contain(player));
                Assert.That(window.IsVisible, Is.True);
            });
        }
        finally
        {
            await CloseAsync(window, view);
        }
    }

    // With nothing left to close, a macOS window closes itself. On the other platforms the key would quit the app.
    [AvaloniaTest]
    public async Task Close_tab_with_no_editor_open_closes_only_a_macOS_window()
    {
        await TestReset.ResetShellAsync();
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view };
        window.Show();
        HeadlessTestHelpers.Render(2);
        try
        {
            TestShell.MainViewModel.MenuBar.CloseTab.Execute();
            HeadlessTestHelpers.Settle();

            Assert.That(window.IsVisible, Is.EqualTo(!OperatingSystem.IsMacOS()));
        }
        finally
        {
            await CloseAsync(window, view);
        }
    }

    [AvaloniaTest]
    public async Task The_window_entries_change_the_state_of_the_window()
    {
        (Window window, MainView view, _) = await ShowEditorAsync("shortcuts-window-state");
        MenuBarViewModel menu = TestShell.MainViewModel.MenuBar;
        try
        {
            menu.ZoomWindow.Execute();
            Assert.That(window.WindowState, Is.EqualTo(WindowState.Maximized));
            menu.ZoomWindow.Execute();
            Assert.That(window.WindowState, Is.EqualTo(WindowState.Normal));

            menu.ToggleFullScreen.Execute();
            Assert.That(window.WindowState, Is.EqualTo(WindowState.FullScreen));
            menu.ZoomWindow.Execute();
            Assert.That(window.WindowState, Is.EqualTo(WindowState.FullScreen), "Zoom has no meaning in full screen.");
            menu.ToggleFullScreen.Execute();
            Assert.That(window.WindowState, Is.EqualTo(WindowState.Normal));

            menu.MinimizeWindow.Execute();
            Assert.That(window.WindowState, Is.EqualTo(WindowState.Minimized));
        }
        finally
        {
            await CloseAsync(window, view);
        }
    }

    [AvaloniaTest]
    public async Task Settings_opens_once_and_keeps_its_page()
    {
        await TestReset.ResetShellAsync();
        MenuBarViewModel menu = TestShell.MainViewModel.MenuBar;
        var view = new MainView { DataContext = TestShell.MainViewModel };
        var window = new Window { Content = view, Width = 1000, Height = 720 };
        window.Show();
        HeadlessTestHelpers.Render(2);
        try
        {
            menu.ShowSettings.Execute();
            HeadlessTestHelpers.Settle();
            SettingsDialog? open = SettingsDialog.Current;
            Assert.That(open, Is.Not.Null);

            menu.ShowSettings.Execute();
            menu.ShowInformation.Execute();
            HeadlessTestHelpers.Settle();

            Assert.Multiple(() =>
            {
                Assert.That(SettingsDialog.Current, Is.SameAs(open));
                Assert.That(window.OwnedWindows.OfType<SettingsDialog>().Count(), Is.EqualTo(1));
            });

            open!.Close();
            HeadlessTestHelpers.Settle();
            Assert.That(SettingsDialog.Current, Is.Null);
        }
        finally
        {
            SettingsDialog.Current?.Close();
            await CloseAsync(window, view);
        }
    }

    // Only the main window has a menu bar on macOS, so the others take the same key themselves.
    [AvaloniaTest]
    public void The_close_tab_key_closes_a_secondary_window_and_not_the_main_one()
    {
        KeyGesture gesture = GetGesture(MainViewExtension.CloseTabCommandId);
        var secondary = new Window();
        var main = new Window { DataContext = TestShell.MainViewModel };
        secondary.Show();
        main.Show();
        try
        {
            KeyEventArgs other = KeyDown(secondary, Key.Q, KeyModifiers.None);
            MacOSKeyBindings.CloseSecondaryWindow(secondary, other);
            Assert.That((secondary.IsVisible, other.Handled), Is.EqualTo((true, false)));

            KeyEventArgs fromMain = KeyDown(main, gesture.Key, gesture.KeyModifiers);
            MacOSKeyBindings.CloseSecondaryWindow(main, fromMain);
            Assert.That((main.IsVisible, fromMain.Handled), Is.EqualTo((true, false)));

            KeyEventArgs close = KeyDown(secondary, gesture.Key, gesture.KeyModifiers);
            MacOSKeyBindings.CloseSecondaryWindow(secondary, close);
            Assert.That((secondary.IsVisible, close.Handled), Is.EqualTo((false, true)));
        }
        finally
        {
            secondary.Close();
            main.DataContext = null;
            main.Close();
        }
    }

    // A floating dock window can hold several tabs, and only the last one takes the window with it.
    [AvaloniaTest]
    public async Task The_close_tab_key_closes_the_focused_tab_of_a_floating_window()
    {
        (Window window, MainView view, EditViewModel editor) = await ShowEditorAsync("shortcuts-floating");
        BeutlDockFactory factory = editor.DockHost.Factory;
