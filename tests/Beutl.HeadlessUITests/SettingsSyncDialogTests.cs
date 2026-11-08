using System.Reactive.Subjects;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Headless.NUnit;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Api.Services.SettingsSync;
using Beutl.Configuration;
using Beutl.Controls;
using Beutl.Language;
using Beutl.Pages;
using Beutl.Pages.SettingsPages;
using Beutl.Testing.Headless;
using Beutl.UnitTests.Api.SettingsSync;
using Beutl.ViewModels;
using Beutl.ViewModels.SettingsPages;
using FluentAvalonia.UI.Controls;
using FluentAvalonia.UI.Media.Animation;
using Microsoft.Extensions.Time.Testing;
using OverlayLayer = Avalonia.Controls.Primitives.OverlayLayer;

namespace Beutl.HeadlessUITests;

// The Settings dialog with settings sync on (#5089): the scope selector, the rows' badges and marks, and the mark's
// flyout, driven with real clicks against the real service and the in-memory server.
[TestFixture, NonParallelizable]
public sealed partial class SettingsSyncDialogTests
{
    private const string Account = "user-1";
    private const string Settings = SettingsSyncSettingsDocument.DocumentName;
    private const string SeekKey = "Editor.SeekOnTimelineClick";
    private const string SwapKey = "Editor.SwapTimelineScrollDirection";

    // Every row of the Settings dialog that edits a synced setting, by page.
    private static readonly (Type Page, string[] Keys)[] s_rows =
    [
        (typeof(ViewSettingsPage),
        [
            "View.Theme", "View.AppIcon", "View.UICulture", "View.UseCustomAccentColor", "View.CustomAccentColor",
            "View.UseNativeContextMenus", "View.ReduceMotion",
        ]),
        (typeof(EditorSettingsPage),
        [
            "Editor.AutoAdjustSceneDuration", "Editor.SwapTimelineScrollDirection", "Editor.SeekOnTimelineClick",
            "Editor.TimelineAutoScrollMode", "Editor.TimeDisplayFormat", "Editor.ClampResizeToOriginalLength",
            "Editor.ShowTimelineThumbnailsByDefault", "Editor.TimelineLayerSize", "Editor.EnablePointerLockInProperty",
            "Editor.AutoUnloadIdleProject", "Editor.IdleUnloadTimeoutMinutes",
        ]),
        (typeof(PreviewSettingsPage),
        [
            "Editor.PreviewSourceMode", "Editor.UseHdrPreview", "Editor.ToneMappingMode", "Editor.ToneMappingExposure",
            "Editor.DisplayPeakLuminance", "Editor.IsPreviewGuideEnabled", "Editor.PreviewGuideKinds",
            "Editor.PreviewGuideColor", "Editor.PreviewGuideOpacity", "Editor.PreviewGuideGridColumns",
            "Editor.PreviewGuideGridRows", "Editor.PreviewGuideAspectRatios",
        ]),
        (typeof(PerformanceSettingsPage),
        [
            "Graphics.SelectedGpuName", "Editor.IsFrameCacheEnabled", "Editor.FrameCacheMaxSize", "Editor.FrameCacheScale",
            "Editor.FrameCacheColorType", "Editor.IsNodeCacheEnabled", "Editor.NodeCacheMaxPixels",
            "Editor.NodeCacheMinPixels", "ProxyStore.MaxTotalBytes", "ProxyStore.DefaultPreset",
        ]),
        (typeof(VersionControlSettingsPage),
        [
            "VersionControl.EnableForNewProjects", "VersionControl.AutoCommitOnSave", "VersionControl.AutoCommitOnClose",
            "VersionControl.UseLfsWhenAvailable", "VersionControl.LargeMediaWarningThresholdMb",
        ]),
        (typeof(TerminalSettingsPage),
            ["Terminal.ColorScheme", "Terminal.FontFamily", "Terminal.FontSize", "Terminal.ScrollbackLines"]),
        (typeof(AiAgentSettingsPage),
        [
            "AiAgent.DefaultRuntimeProviderId", "AiAgent.DefaultModel", "AiAgent.DefaultReasoningEffort",
            "AiAgent.DefaultPermissionMode", "AiAgent.ComposerSendKey", "AiAgent.SteerOnSend",
            "AiAgent.SuggestNextMessage", "AiAgent.EnableNotifications", "AiAgent.EnableNotificationSound", "AiAgent.FollowLiveMcpEdits",
        ]),
        (typeof(ExtensionsSettingsPage), ["Update.ExtensionUpdates"]),
        (typeof(InformationPage), ["Update.AutoDownload"]),
    ];

    private readonly List<IDisposable> _disposables = [];
    private readonly List<string> _homes = [];
    private FakeSettingsSyncServer _server = null!;

    [SetUp]
    public void SetUp() => _server = new FakeSettingsSyncServer();

    [TearDown]
    public void TearDown()
    {
        for (int i = _disposables.Count - 1; i >= 0; i--)
            _disposables[i].Dispose();
        _disposables.Clear();

        foreach (string home in _homes)
        {
            if (Directory.Exists(home))
                Directory.Delete(home, recursive: true);
        }

        _homes.Clear();
    }

    // A mistyped key shows nothing, so each page's keys are pinned here and checked against the settings' scopes. A page
    // with synced settings has one scope selector: without it, its edits would follow a choice the page does not show.
    [AvaloniaTest]
    public void Every_row_key_names_a_synced_setting_and_its_page_has_one_scope_selector()
    {
        foreach ((Type pageType, string[] expected) in s_rows)
        {
            var page = (Control)Activator.CreateInstance(pageType)!;
            string[] keys = Keys(page);
            Assert.Multiple(() =>
            {
                Assert.That(keys, Is.EqualTo(expected), pageType.Name);
                Assert.That(
                    page.GetLogicalDescendants().OfType<SettingsSyncScopeSelector>().Count(), Is.EqualTo(1),
                    $"{pageType.Name} needs one scope selector.");
                foreach (string key in keys)
                {
                    Assert.That(
                        SettingsSyncScopes.All.TryGetValue(key, out SettingSyncScope scope) && scope != SettingSyncScope.NotSynced,
                        Is.True, $"{key} on {pageType.Name} is not a synced setting.");
                }
            });
        }

        // A page without synced settings has neither.
        foreach (Type pageType in new[] { typeof(PrivacySettingsPage), typeof(KeyMapSettingsPage), typeof(FontSettingsPage) })
        {
            var page = (Control)Activator.CreateInstance(pageType)!;
            Assert.Multiple(() =>
            {
                Assert.That(Keys(page), Is.Empty, pageType.Name);
                Assert.That(page.GetLogicalDescendants().OfType<SettingsSyncScopeSelector>(), Is.Empty, pageType.Name);
            });
        }

        static string[] Keys(Control page) =>
        [
            .. page.GetLogicalDescendants().OfType<OptionsDisplayItem>()
                .SelectMany(row => SettingsSyncRow.SplitKeys(SettingsSyncRow.GetKeys(row)))
        ];
    }

    [AvaloniaTest]
    public async Task The_dialog_splits_joins_and_unifies_a_setting_in_the_issue_s_click_counts()
    {
        await TestReset.ResetShellAsync();
        DialogEnvironment here = await LaunchTwoEnvironmentsAsync();
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = viewModel;
        dialog.Width = 1080;
        dialog.Height = 800;
        dialog.RequestedThemeVariant = ThemeVariant.Dark;
        try
        {
            // The dialog opens on its Account page otherwise, which this test has no account for.
            viewModel.GoToSettingsPage();
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            FANavigationView nav = dialog.FindControl<FANavigationView>("nav")!;
            FAFrame frame = dialog.FindControl<FAFrame>("frame")!;
            nav.PaneDisplayMode = FANavigationViewPaneDisplayMode.Left;
            nav.IsPaneOpen = true;
            await WaitForEntranceAsync(frame);
            Control page = Navigate(frame, typeof(EditorSettingsPage), viewModel.Editor);

            // The selector is at the right end of the title's row, and takes no room of its own: the page starts where
            // the frame does.
            ComboBox scopeBox = ScopeBox(page);
            Assert.Multiple(() =>
            {
                Assert.That(scopeBox.IsEffectivelyVisible, Is.True);
                Assert.That(Offset(page, frame), Is.LessThan(0.5), "The page starts where the frame does.");
                Assert.That(((SettingsSyncScopeOption)scopeBox.SelectedItem!).Scope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
                Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
            });
            AssertOnTitleRow(dialog, page);

            // The other environment's own value marks its row; a per-environment row has the badge, and the mark too
            // when the environments differ. A row whose values agree shows nothing.
            Assert.Multiple(() =>
            {
                Assert.That(Part(Row(page, SwapKey), "Mark").IsEffectivelyVisible, Is.True);
                Assert.That(Part(Row(page, SwapKey), "Badge").IsEffectivelyVisible, Is.False);
                Assert.That(Part(Row(page, SeekKey), "Mark").IsEffectivelyVisible, Is.False);
                Assert.That(Part(Row(page, SeekKey), "Badge").IsEffectivelyVisible, Is.False);
                Assert.That(Part(Row(page, "Editor.AutoUnloadIdleProject"), "Badge").IsEffectivelyVisible, Is.True);
                Assert.That(Part(Row(page, "Editor.AutoUnloadIdleProject"), "Mark").IsEffectivelyVisible, Is.True);
                Assert.That(Part(Row(page, "Editor.IdleUnloadTimeoutMinutes"), "Badge").IsEffectivelyVisible, Is.True);
                Assert.That(Part(Row(page, "Editor.IdleUnloadTimeoutMinutes"), "Mark").IsEffectivelyVisible, Is.False);
            });
            await CaptureAsync(dialog, "rows-with-mark");

            // Split a setting on this environment: the selector, "This environment", the value.
            int clicks = 0;
            Rect seekRow = Row(page, SeekKey).Bounds;
            Click(scopeBox);
            Assert.That(scopeBox.IsDropDownOpen, Is.True);
            await CaptureAsync(dialog, "scope-selector-open");
            Click((Control)scopeBox.ContainerFromIndex(1)!);
            Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.ThisEnvironment));
            Click((Control)Row(page, SeekKey).ActionButton!);
            Assert.Multiple(() =>
            {
                Assert.That(clicks, Is.EqualTo(3));
                Assert.That(here.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.False);
            });
            await here.PushEditsAsync();
            await HeadlessTestHelpers.WaitUntilAsync(() => Part(Row(page, SeekKey), "Mark").IsEffectivelyVisible);
            HeadlessTestHelpers.Render(3);
            Assert.That(Row(page, SeekKey).Bounds, Is.EqualTo(seekRow), "A mark that appears must not move its row.");
            Assert.Multiple(() =>
            {
                Assert.That(CloudSlots(SeekKey)["default"]!.GetValue<bool>(), Is.True);
                Assert.That(CloudOwnValue(SeekKey, here.Service.EnvironmentId)!.GetValue<bool>(), Is.False);
            });

            // Use the default again: the mark, the item.
            clicks = 0;
            Click(Part(Row(page, SeekKey), "Mark"));
            ItemsControl list = Part<ItemsControl>(Row(page, SeekKey), "SectionList");
            await WaitForFlyoutAsync(list);
            await CaptureAsync(dialog, "mark-flyout");
            Button useDefault = list.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("use-default"));
            Assert.That(useDefault.IsEffectivelyVisible, Is.True);
            Click(useDefault);
            Assert.That(clicks, Is.EqualTo(2));
            await HeadlessTestHelpers.WaitUntilAsync(() => CloudOwnValue(SeekKey, here.Service.EnvironmentId) is null);
            await HeadlessTestHelpers.WaitUntilAsync(() => !Part(Row(page, SeekKey), "Mark").IsEffectivelyVisible);
            Assert.Multiple(() =>
            {
                Assert.That(here.Configuration.EditorConfig.SeekOnTimelineClick.Value, Is.True);
                Assert.That(((ToggleSwitch)Row(page, SeekKey).ActionButton!).IsChecked, Is.True);
                Assert.That(MarkFlyout(Row(page, SeekKey)).IsOpen, Is.False, "The flyout closes with its mark.");
            });

            // Set every environment to one value: the mark, the group's chevron, the item.
            clicks = 0;
            Click(Part(Row(page, SwapKey), "Mark"));
            list = Part<ItemsControl>(Row(page, SwapKey), "SectionList");
            await WaitForFlyoutAsync(list);
            Button[] groups = [.. list.GetVisualDescendants().OfType<Button>().Where(button => button.Classes.Contains("group") && button.IsEffectivelyVisible)];
            Assert.Multiple(() =>
            {
                Assert.That(groups.Select(group => ((SettingsSyncValueGroup)group.DataContext!).ValueText), Is.EqualTo(new[] { Strings.Off, Strings.On }));
                Assert.That(list.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("use-default")).IsEffectivelyVisible,
                    Is.False, "This environment uses the default already.");
            });
            Click(groups[1]);
            MenuItem setEvery = null!;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                setEvery = dialog.GetVisualDescendants().OfType<MenuItem>().FirstOrDefault(item => item.IsEffectivelyVisible)!;
                return setEvery is not null;
            });
            Assert.That(setEvery.Header, Is.EqualTo(SettingsStrings.SettingsScope_SetEveryEnvironment));
            await CaptureAsync(dialog, "mark-flyout-set-every");
            Click(setEvery);
            Assert.That(clicks, Is.EqualTo(3));
            await HeadlessTestHelpers.WaitUntilAsync(() => !CloudSlots(SwapKey).ContainsKey("environments"));
            await HeadlessTestHelpers.WaitUntilAsync(() => !Part(Row(page, SwapKey), "Mark").IsEffectivelyVisible);
            Assert.Multiple(() =>
            {
                Assert.That(CloudSlots(SwapKey)["default"]!.GetValue<bool>(), Is.True);
                Assert.That(here.Configuration.EditorConfig.SwapTimelineScrollDirection.Value, Is.True);
                Assert.That(((ToggleSwitch)Row(page, SwapKey).ActionButton!).IsChecked, Is.True);
            });

            // A per-environment setting's flyout only shows who uses which value.
            OptionsDisplayItem unload = Row(page, "Editor.AutoUnloadIdleProject");
            page.GetVisualDescendants().OfType<ScrollViewer>().First().ScrollToEnd();
            HeadlessTestHelpers.Render(3);

            // A per-environment row has an icon where it had words, which the tooltip and assistive technology still get.
            // Its header fills its line in Japanese; the header wraps there, and the icon stays on the header's first line.
            OptionsDisplayItem timeout = Row(page, "Editor.IdleUnloadTimeoutMinutes");
            Control icon = Part(timeout, "Badge");
            Control header = timeout.GetVisualDescendants().OfType<OptionsDisplayItemHeaderPanel>().Single().Children[0];
            Rect iconBounds = BoundsIn(icon, timeout);
            Rect headerBounds = BoundsIn(header, timeout);
            AutomationPeer peer = ControlAutomationPeer.CreatePeerForElement(icon);
            Assert.Multiple(() =>
            {
                Assert.That(
                    icon.GetVisualDescendants().OfType<FluentIcons.Avalonia.Fluent.FluentIcon>().Single().Icon,
                    Is.EqualTo(FluentIcons.Common.Icon.Laptop));
                Assert.That(icon.GetVisualDescendants().OfType<TextBlock>(), Is.Empty, "No words on the row.");
                Assert.That(ToolTip.GetTip(icon), Is.EqualTo(SettingsStrings.SettingsScope_PerEnvironment_Tip));
                Assert.That(peer.GetName(), Is.EqualTo(SettingsStrings.SettingsScope_PerEnvironment));
                Assert.That(peer.IsContentElement(), Is.True);
                Assert.That(iconBounds.Left, Is.GreaterThanOrEqualTo(headerBounds.Right - 0.5), "Right of the header.");
                Assert.That(iconBounds.Top, Is.GreaterThanOrEqualTo(headerBounds.Top - 1), "On the header's first line.");
                Assert.That(iconBounds.Bottom, Is.LessThanOrEqualTo(headerBounds.Top + 22), "On the header's first line.");
                Assert.That(iconBounds.Right, Is.LessThanOrEqualTo(BoundsIn((Control)timeout.ActionButton!, timeout).Left));
            });
            await CaptureAsync(dialog, "per-environment-rows");
            Click(Part(unload, "Mark"));
            list = Part<ItemsControl>(unload, "SectionList");
            await WaitForFlyoutAsync(list);
            Assert.That(list.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible), Is.Empty);
            await CaptureAsync(dialog, "per-environment-flyout");
            MarkFlyout(unload).Hide();
            HeadlessTestHelpers.Render(3);

            // The mark of a row that expands opens its flyout and leaves the row as it is.
            page = Navigate(frame, typeof(ViewSettingsPage), viewModel.View);
            OptionsDisplayItem accent = Row(page, "View.UseCustomAccentColor View.CustomAccentColor");
            Assert.That(accent.Expands && !accent.IsExpanded, Is.True);
            Click(Part(accent, "Mark"));
            list = Part<ItemsControl>(accent, "SectionList");
            await WaitForFlyoutAsync(list);
            Assert.That(accent.IsExpanded, Is.False);
            await CaptureAsync(dialog, "row-of-two-settings-flyout");
            MarkFlyout(accent).Hide();

            void Click(Control control)
            {
                clicks++;
                HeadlessTestHelpers.Click(control, move: true, ticks: 3);
            }
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }

        // The view model is disposed as the dialog's owner does, which puts the edit scope back.
        viewModel.Dispose();
        Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));
    }

    [AvaloniaTest]
    public async Task Without_sync_the_dialog_has_no_selector_and_its_rows_show_nothing()
    {
        await TestReset.ResetShellAsync();
        DialogEnvironment here = Launch("PC-1");
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = viewModel;
        dialog.Width = 1080;
        dialog.Height = 800;
        try
        {
            viewModel.GoToSettingsPage();
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            FAFrame frame = dialog.FindControl<FAFrame>("frame")!;
            await WaitForEntranceAsync(frame);
            Control page = Navigate(frame, typeof(EditorSettingsPage), viewModel.Editor);
            // The box inside a selector that was never shown is not in the tree, so the selector itself is asked.
            SettingsSyncScopeSelector selector = Selector(page);
            TextBlock title = Title(page)!;
            Rect titleBounds = BoundsIn(title, dialog);
            Rect firstRow = BoundsIn(Row(page, "Editor.AutoAdjustSceneDuration"), dialog);
            Rect perEnvironmentRow = BoundsIn(Row(page, "Editor.AutoUnloadIdleProject"), dialog);
            Assert.Multiple(() =>
            {
                Assert.That(selector.IsEffectivelyVisible, Is.False);
                Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.Auto));
                Assert.That(page.GetVisualDescendants().OfType<SettingsSyncRowIndicator>().Where(indicator => indicator.IsVisible), Is.Empty);
            });

            // Turning sync on from the dialog shows the selector and the rows' indicators at once, and moves nothing.
            await here.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return selector.IsEffectivelyVisible;
            });
            HeadlessTestHelpers.Render(3);
            Assert.Multiple(() =>
            {
                Assert.That(here.Service.EditScope, Is.EqualTo(SettingsSyncEditScope.AllEnvironments));
                Assert.That(Part(Row(page, "Editor.AutoUnloadIdleProject"), "Badge").IsEffectivelyVisible, Is.True);
                Assert.That(BoundsIn(title, dialog), Is.EqualTo(titleBounds), "The selector takes no room from the title.");
                Assert.That(BoundsIn(Row(page, "Editor.AutoAdjustSceneDuration"), dialog), Is.EqualTo(firstRow), "The page does not move.");
                Assert.That(
                    BoundsIn(Row(page, "Editor.AutoUnloadIdleProject"), dialog), Is.EqualTo(perEnvironmentRow),
                    "The icon is on the header's line and leaves the row's height as it is.");
            });
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The user asked for the selector at the right end of the page title's row. Titles are each page's own, so each page
    // with synced settings has the selector in its row; the About page has no title and has it on the same line.
    [AvaloniaTest]
    public async Task The_selector_is_at_the_right_end_of_the_title_row_on_every_page_with_synced_settings()
    {
        await TestReset.ResetShellAsync();
        DialogEnvironment here = Launch("PC-1");
        await here.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = viewModel;
        dialog.Width = 1080;
        dialog.Height = 800;
        dialog.RequestedThemeVariant = ThemeVariant.Dark;
        try
        {
            viewModel.GoToSettingsPage();
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            FANavigationView nav = dialog.FindControl<FANavigationView>("nav")!;
            FAFrame frame = dialog.FindControl<FAFrame>("frame")!;
            nav.PaneDisplayMode = FANavigationViewPaneDisplayMode.Left;
            nav.IsPaneOpen = true;
            await WaitForEntranceAsync(frame);
            (Type Page, object Context)[] pages = PagesWithSyncedSettings(viewModel);
            Assert.That(pages.Select(page => page.Page), Is.EquivalentTo(s_rows.Select(rows => rows.Page)));

            // As on Windows, with its caption buttons over the top right corner, and as on macOS and Linux.
            foreach (bool windows in new[] { true, false })
            {
                ShowAsOnWindows(dialog, windows);
                var tops = new List<double>();
                foreach ((Type pageType, object context) in pages)
                {
                    Control page = Navigate(frame, pageType, context);
                    tops.Add(AssertOnTitleRow(dialog, page));
                    string suffix = windows ? "-windows" : "";
                    if (pageType == typeof(PreviewSettingsPage))
                        await CaptureAsync(dialog, "scope-selector-title-row" + suffix);
                    else if (pageType == typeof(InformationPage))
                        await CaptureAsync(dialog, "scope-selector-about" + suffix);
                }

                Assert.That(tops.Max() - tops.Min(), Is.LessThanOrEqualTo(0.5), "The selector is on the same line on every page.");
            }
        }
        finally
        {
            dialog.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // The dialog sets no minimum width. 480 is the narrowest the settings pages' layout tests go, and there the navigation
    // pane is closed.
    [AvaloniaTest]
    public async Task In_a_narrow_dialog_the_selector_gives_way_and_does_not_cover_the_title()
    {
        await TestReset.ResetShellAsync();
        DialogEnvironment here = Launch("PC-1");
        await here.Service.EnableAsync(SettingsSyncEnableChoice.ReplaceCloud);
        using SettingsDialogViewModel viewModel = CreateDialogViewModel(here);
        SettingsDialog dialog = HeadlessAppWindow.Create(() => new SettingsDialog());
        dialog.DataContext = viewModel;
        dialog.Width = 480;
        dialog.Height = 800;
        dialog.RequestedThemeVariant = ThemeVariant.Dark;
        try
        {
            viewModel.GoToSettingsPage();
            dialog.Show();
            HeadlessTestHelpers.Render(3);
            FANavigationView nav = dialog.FindControl<FANavigationView>("nav")!;
            FAFrame frame = dialog.FindControl<FAFrame>("frame")!;
            nav.IsPaneOpen = false;
            await WaitForEntranceAsync(frame);
            (Type Page, object Context)[] pages = PagesWithSyncedSettings(viewModel);

            foreach (bool windows in new[] { true, false })
            {
                ShowAsOnWindows(dialog, windows);
                foreach ((Type pageType, object context) in pages)
