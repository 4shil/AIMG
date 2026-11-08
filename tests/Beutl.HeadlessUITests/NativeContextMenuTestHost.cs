using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls.NativeContextMenu;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Graphics.Shapes;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Dock.Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using static Beutl.HeadlessUITests.MacNative;
using FluentIconSource = FluentIcons.Avalonia.Fluent.FluentIconSource;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.HeadlessUITests;

// Runs native menus for real. AppKit tracks them on the process's main thread against a real window, so this runs
// outside the headless platform and the menus appear on the screen. The checks choose items through AppKit's
// performActionForItemAtIndex: and leave the real pointer alone.
[SupportedOSPlatform("macos")]
internal static partial class NativeContextMenuTestHost
{
    private static string s_output = "";
    private static int s_failures;

    public static int Run(string[] args)
    {
        s_output = args[1];
        Directory.CreateDirectory(s_output);
        BeutlHomeIsolation.Begin("beutl-native-context-menu");
        OpenALPreload.EnsureLoaded();
        try
        {
            return AppBuilder.Configure<TestApp>()
                .UsePlatformDetect()
                .AfterSetup(_ => Dispatcher.UIThread.Post(RunAll, DispatcherPriority.Background))
                .StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        }
        finally
        {
            BeutlHomeIsolation.End();
        }
    }

    private static async void RunAll()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime lifetime)
            return;
        int exitCode = 1;
        try
        {
            NativeContextMenus.Install();
            await CheckBasicMenusAsync();
            await CheckEditorMenusAsync();
            Console.WriteLine($"Native context menus: {s_failures} failed.");
            exitCode = s_failures == 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
        }
        finally
        {
            lifetime.Shutdown(exitCode);
        }
    }

    private sealed class Model
    {
        public string Name { get; set; } = "From the data context";
    }

    private sealed class Command(Action action) : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => action();
    }

    private static async Task CheckBasicMenusAsync()
    {
        var log = new List<string>();
        int commands = 0;
        var host = new Border { Background = Brushes.SlateGray, Margin = new Thickness(16), Height = 90, DataContext = new Model() };
        var inner = new Border { Background = Brushes.DarkSlateGray, Margin = new Thickness(40, 16), Height = 40 };
        var liveHost = new Border { Background = Brushes.DimGray, Margin = new Thickness(16), Height = 40 };
        var contextMenuHost = new Border { Background = Brushes.Gray, Margin = new Thickness(16), Height = 40, DataContext = new Model() };
        var customHost = new Border { Background = Brushes.DarkGray, Margin = new Thickness(16), Height = 40 };
        var button = new Button { Content = "Button", Margin = new Thickness(16) };
        var textBox = new TextBox { Text = "Some selected text", Margin = new Thickness(16) };
        host.Child = inner;
        var window = new Window
        {
            Title = "Native context menu check",
            Width = 520,
            Height = 480,
            ShowActivated = false,
            Content = new StackPanel { Children = { host, liveHost, contextMenuHost, customHost, button, textBox } }
        };
        window.Position = PlaceOnLastScreen(window);
        Beutl.Controls.ControlConfiguration.SetConfiguration(window, TestShell.Configuration);
        Beutl.Controls.ControlFonts.SetFonts(window, TestShell.FontManager);
        Beutl.Controls.ControlNotifications.SetNotifications(window, TestShell.Notifications);
        window.Show();
        await WaitAsync(500);

        // Every kind of item, in the order an Avalonia menu runs its events.
        var plain = new FAMenuFlyoutItem
        {
            Text = "Copy",
            InputGesture = new KeyGesture(Key.C, KeyModifiers.Meta),
            IconSource = new FluentIconSource { Icon = Icon.Copy },
            Command = new Command(() => commands++)
        };
        plain.Click += (_, _) => log.Add("Click");
        var boundChild = new FAMenuFlyoutItem { InputGesture = new KeyGesture(Key.Delete) };
        boundChild.Bind(FAMenuFlyoutItem.TextProperty, new Binding(nameof(Model.Name)));
        var toggle = new FAToggleMenuFlyoutItem { Text = "Toggle", IsChecked = true };
        var flyout = new FAMenuFlyout
        {
            Items =
            {
                plain,
                new FAMenuFlyoutItem { Text = "Disabled", IsEnabled = false, IconSource = new FluentIconSource { Icon = Icon.Delete } },
                new FAMenuFlyoutItem { Text = "Hidden", IsVisible = false },
                new FAMenuFlyoutSeparator(),
                toggle,
                new FARadioMenuFlyoutItem { Text = "Radio A", GroupName = "NativeCheck", IsChecked = true },
                new FARadioMenuFlyoutItem { Text = "Radio B", GroupName = "NativeCheck" },
                new FAMenuFlyoutSeparator(),
                new FAMenuFlyoutSubItem
                {
                    Text = "Sub menu",
                    IconSource = new FluentIconSource { Icon = Icon.Add },
                    Items =
                    {
                        boundChild,
                        new FAMenuFlyoutSubItem { Text = "Nested", Items = { new FAMenuFlyoutItem { Text = "Deep" } } }
                    }
                },
                new FAMenuFlyoutSubItem { Text = "Empty sub menu" }
            }
        };
        flyout.Opening += (_, _) => log.Add("Opening");
        flyout.Opened += (_, _) => log.Add("Opened");
        flyout.Closed += (_, _) => log.Add("Closed");
        host.ContextFlyout = flyout;

        MacOSContextMenu menu = await RightClickAsync(window, host, new Point(12, 12));
        await CaptureAsync(window, "01-every-kind");
        string dump = Dump(Open(menu));
        Console.WriteLine(dump);
        Check(flyout.IsOpen, "The flyout counts as open while the native menu is up.");
        Check(((Control)flyout.Popup.Child!).Opacity == 0, "The Avalonia presenter is unseen.");
        Check(flyout.Popup.IsUsingOverlayLayer, "The unseen popup has no window of its own.");
        Check(dump.Contains("From the data context"), "An item in a sub menu has its data context.");
        Check(log.SequenceEqual(["Opening", "Opened"]), $"Opening and Opened ran: {string.Join(", ", log)}");
        await ChooseAsync(menu, 0);
        Check(log.SequenceEqual(["Opening", "Opened", "Click", "Closed"]), $"The events ran in order: {string.Join(", ", log)}");
        Check(commands == 1, "The command ran once.");
        Check(!flyout.IsOpen, "The flyout closed with the native menu.");
        Check(flyout.Popup.Child is { Opacity: 1 }, "The presenter is restored.");

        await CheckPointerAsync(window, host, boundChild);

        // A toggle.
        menu = await RightClickAsync(window, host, new Point(12, 12));
        await ChooseAsync(menu, 4);
        Check(!toggle.IsChecked, "Choosing the toggle unchecks it.");

        // Dismissing.
        log.Clear();
        menu = await RightClickAsync(window, host, new Point(12, 12));
        await DismissAsync(menu);
        Check(log.SequenceEqual(["Opening", "Opened", "Closed"]), $"Dismissing raises no click: {string.Join(", ", log)}");

        // The setting takes effect on the next menu.
        ViewConfig view = TestShell.Configuration.ViewConfig;
        view.UseNativeContextMenus.Value = false;
        await WaitForHitAsync(window, host, new Point(12, 12));
        RightClick(window, host, new Point(12, 12));
        await WaitAsync(300);
        Check(MacOSContextMenu.Current is null && flyout.IsOpen, "With the setting off, the Avalonia menu opens instead.");
        Check(flyout.Popup.Child is { Opacity: 1 } && !flyout.Popup.IsUsingOverlayLayer, "It is visible, in a window of its own.");
        await CaptureAsync(window, "00-setting-off");
        flyout.Hide();
        view.UseNativeContextMenus.Value = true;
        await WaitAsync(100);
        menu = await RightClickAsync(window, host, new Point(12, 12));
        Check(flyout.Popup.Child is { Opacity: 0 }, "With the setting on again, the native menu is back.");
        await DismissAsync(menu);

        // The deepest flyout wins, as the event stops at the first that shows.
        var innerFlyout = new FAMenuFlyout { Items = { new FAMenuFlyoutItem { Text = "Inner" } } };
        inner.ContextFlyout = innerFlyout;
        log.Clear();
        menu = await RightClickAsync(window, inner, new Point(8, 8));
        Check(Dump(Open(menu)).Contains("Inner") && log.Count == 0, "The inner flyout shows and the outer does not.");
        await DismissAsync(menu);
        inner.ContextFlyout = null;

        // A handler that cancels the opening.
        var canceling = new FAMenuFlyout { Items = { new FAMenuFlyoutItem { Text = "Never" } } };
        canceling.Opening += (_, e) => ((System.ComponentModel.CancelEventArgs)e).Cancel = true;
        liveHost.ContextFlyout = canceling;
        await WaitForHitAsync(window, liveHost, new Point(8, 8));
        RightClick(window, liveHost, new Point(8, 8));
        await WaitAsync(300);
        Check(MacOSContextMenu.Current is null, "A canceled opening shows no native menu.");

        // Changes reach the native menu while it is open, and the dispatcher, timers and async handlers keep running.
        var asyncItem = new FAMenuFlyoutItem { Text = "Before", IsEnabled = false };
        bool? onUiThreadAfterAwait = null;
        asyncItem.Click += async (_, _) =>
        {
            await Task.Delay(10);
            onUiThreadAfterAwait = Dispatcher.UIThread.CheckAccess();
        };
        var live = new FAMenuFlyout { Items = { asyncItem } };
        liveHost.ContextFlyout = live;
        int ticks = 0;
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Background, (_, _) => ticks++);
        timer.Start();
        menu = await RightClickAsync(window, liveHost, new Point(8, 8));
        nint nativeItem = Send(Open(menu), Selector("itemAtIndex:"), 0);
        Check(!SendBool(nativeItem, Selector("isEnabled")), "The item starts disabled.");
        asyncItem.IsEnabled = true;
        asyncItem.Text = "After";
        Check(SendBool(nativeItem, Selector("isEnabled")), "Enabling the item reaches the open native menu.");
        Check(ToManagedString(Send(nativeItem, Selector("title"))) == "After", "Changing the text reaches the open native menu.");
        int before = ticks;
        await WaitAsync(200);
        Check(ticks > before + 2, $"A background timer keeps ticking while the menu tracks ({ticks - before} in 200 ms).");
        timer.Stop();
        int frames = 0;
        bool counting = true;
        void CountFrame(TimeSpan _)
        {
            frames++;
            if (counting) window.RequestAnimationFrame(CountFrame);
        }
        window.RequestAnimationFrame(CountFrame);
        await WaitAsync(200);
        counting = false;
        Check(frames > 2, $"Avalonia keeps rendering while the menu tracks ({frames} frames in 200 ms).");
        await ChooseAsync(menu, 0);
        await WaitAsync(100);
        Check(onUiThreadAfterAwait == true, "An async click handler continues on the UI thread.");

        // Closing the flyout from code closes the native menu.
        menu = await RightClickAsync(window, liveHost, new Point(8, 8));
        live.Hide();
        await WaitUntilAsync(() => MacOSContextMenu.Current is null, "The native menu closes with the flyout.");
        Check(!live.IsOpen, "Hiding the flyout from code closes the native menu.");

        // A handler that opens its own flyout again keeps the new menu.
        var reopening = new FAMenuFlyout();
        var again = new FAMenuFlyoutItem { Text = "Again" };
        again.Click += (_, _) =>
        {
            reopening.Hide();
            reopening.ShowAt(liveHost, true);
        };
        reopening.Items.Add(again);
        liveHost.ContextFlyout = reopening;
        menu = await RightClickAsync(window, liveHost, new Point(8, 8));
        await ChooseAndAwaitNextAsync(menu, 0);
        Check(reopening.IsOpen && reopening.Popup.Child is { Opacity: 0 }, "A handler can open its own flyout again.");
        await WaitAsync(PostClickWaitMs);
        await DismissAsync(MacOSContextMenu.Current!);
        Check(!reopening.IsOpen, "The menu it opened closes as usual.");

        // ContextMenu, with an item that toggles through a binding.
        var checkItem = new MenuItem { ToggleType = MenuItemToggleType.CheckBox, Header = "_Check me", IsChecked = true };
        var boundItem = new MenuItem();
        boundItem.Bind(HeaderedSelectingItemsControl.HeaderProperty, new Binding(nameof(Model.Name)));
        var contextMenu = new ContextMenu
        {
            Items =
            {
                checkItem,
                new Separator(),
                boundItem,
                new MenuItem { Header = "Sub", Items = { new MenuItem { Header = "Child" } } }
            }
        };
        contextMenuHost.ContextMenu = contextMenu;
        menu = await RightClickAsync(window, contextMenuHost, new Point(8, 8));
        await CaptureAsync(window, "02-context-menu");
        dump = Dump(Open(menu));
        Console.WriteLine(dump);
        Check(contextMenu.IsOpen, "The context menu counts as open.");
        Check(dump.Contains("From the data context"), "A context menu's item has its data context.");
        Check(dump.Contains("Check me"), "The access key marker is gone.");
        await ChooseAsync(menu, 0);
        Check(!checkItem.IsChecked, "Choosing the item toggles it.");
        Check(!contextMenu.IsOpen, "The context menu closed with the native menu.");

        // A menu a native menu cannot show stays an Avalonia one.
        var custom = new MenuFlyout { Items = { new MenuItem { Header = new StackPanel() } } };
        customHost.ContextFlyout = custom;
        await WaitForHitAsync(window, customHost, new Point(8, 8));
        RightClick(window, customHost, new Point(8, 8));
        await WaitAsync(300);
        Check(MacOSContextMenu.Current is null && custom.IsOpen, "The Avalonia menu stays.");
        Check(custom.Popup.Child is { Opacity: 1 }, "It is visible.");
        custom.Hide();

        // Placement, from a flyout shown at a button.
        var buttonFlyout = new FAMenuFlyout
        {
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            Items = { new FAMenuFlyoutItem { Text = "Under the button" }, new FAMenuFlyoutItem { Text = "A second item" } }
        };
        button.ContextFlyout = buttonFlyout;
        buttonFlyout.ShowAt(button);
        menu = await WaitForMenuAsync();
        await CaptureAsync(window, "03-placement");
        await DismissAsync(menu);

        // The text box menu, a command bar that fills itself as it opens.
        textBox.Focus();
        textBox.SelectAll();
        await WaitAsync(50);
        string selected = textBox.SelectedText;
        menu = await RightClickAsync(window, textBox, new Point(8, 8));
        await CaptureAsync(window, "04-text-box");
        dump = Dump(Open(menu));
        Console.WriteLine(dump);
        Check(ToManagedString(Send(Send(Open(menu), Selector("itemAtIndex:"), 1), Selector("title"))) == "Copy", "Copy is the second item.");
        Check(SendBool(Send(Open(menu), Selector("itemAtIndex:"), 1), Selector("isEnabled")), "Copy is enabled for a selection.");
        Check(textBox.SelectedText == selected, "The selection is still there while the menu is open.");
        await ChooseAsync(menu, 1);
        await WaitAsync(100);
        string? copied = await TopLevel.GetTopLevel(textBox)!.Clipboard!.TryGetTextAsync();
        Check(copied == selected, $"Copy put the selection on the clipboard: '{copied}'");
        Check(textBox.IsFocused, "The text box has the focus back.");
        Check(textBox.SelectedText == selected, "The selection survived the menu.");

        // A text box in a flyout, whose menu's top level is the flyout's own window.
        var nestedBox = new TextBox { Text = "In a flyout", Width = 200 };
        var parentFlyout = new Flyout { Content = nestedBox };
        parentFlyout.ShowAt(button);
        await WaitAsync(300);
        nestedBox.Focus();
        nestedBox.SelectAll();
        await WaitAsync(50);
        TopLevel popupTop = TopLevel.GetTopLevel(nestedBox)!;
        Console.WriteLine($"The nested text box is in a {popupTop.GetType().Name}.");
        menu = await RightClickAsync(popupTop, nestedBox, new Point(8, 8));
        await CaptureAsync(window, "05-nested");
        Console.WriteLine(Dump(Open(menu)));
        Check(parentFlyout.IsOpen, "The flyout holding the text box stays open under the menu.");
        await ChooseAsync(menu, 1);
        await WaitAsync(100);
        Check(parentFlyout.IsOpen, "The flyout holding the text box stays open after the menu.");
        copied = await TopLevel.GetTopLevel(textBox)!.Clipboard!.TryGetTextAsync();
        Check(copied == "In a flyout", $"Copy works from a flyout: '{copied}'");
        parentFlyout.Hide();
        await WaitAsync(100);

        // The light theme.
        ThemeVariant? theme = Application.Current!.RequestedThemeVariant;
        Application.Current.RequestedThemeVariant = ThemeVariant.Light;
        await WaitAsync(200);
        menu = await RightClickAsync(window, host, new Point(12, 12));
        await CaptureAsync(window, "06-light");
        await DismissAsync(menu);
        Application.Current.RequestedThemeVariant = theme;
        await WaitAsync(100);

        window.Close();
        await WaitAsync(100);
    }

    // Mouse events posted to this process alone, so that the real cursor stays where it is.
    private static async Task CheckPointerAsync(Window window, Control host, FAMenuFlyoutItem subItemChild)
    {
        int clicks = 0;
        subItemChild.Click += (_, _) => clicks++;
