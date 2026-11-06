using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Language;
using Beutl.Testing.Headless;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AgentTabPhase4Tests
{
    [AvaloniaTest]
    public async Task MeterShowsLiveUsageAndCommandsResetOrCompactContext()
    {
        using var ui = new JapaneseDock();
        await using var workspace = new AgentTabTestWorkspace();
        using var model = workspace.CreateWorkspace(workspace.Editor);
        workspace.Bridge.SuggestionCatalog = _ =>
            [new("compact", "Provider variant", AgentComposerSuggestionKind.Command), new("clear", "Provider variant", AgentComposerSuggestionKind.Command)];
        workspace.Bridge.Script = (request, _) =>
        {
            var (thread, turn, text, _) = request;
            var now = DateTimeOffset.UtcNow;
            workspace.Bridge.Emit(new AgentSessionStateChanged(thread, turn, now, AgentSessionState.Open, "meter-session"));
            var usage = text.Contains("次の", StringComparison.Ordinal) ? new AgentContextUsage(96_000, 100_000, 90_000, 6_000, 40_000)
                : new AgentContextUsage(84_000, 100_000, 80_000, 4_000, 32_000);
            workspace.Bridge.Emit(new AgentContextUsageUpdated(thread, turn, now, usage));
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(thread, turn, now, "冒頭のカットを確認しました。"));
            return Task.CompletedTask;
        };
        var compacting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishCompaction = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Compact = async (thread, turn, ct) =>
        {
            compacting.TrySetResult();
            await finishCompaction.Task.WaitAsync(ct);
            workspace.Bridge.Emit(new AgentContextUsageUpdated(thread, turn, DateTimeOffset.UtcNow, new(12_000, 100_000, 10_000, 2_000, 5_000)));
            return new(AgentCompactionStatus.Completed);
        };

        await model.InitializeAsync();
        var view = new AgentTabView { DataContext = model };
        var window = Open(view);
        try
        {
            var composer = view.GetVisualDescendants().OfType<AgentComposerView>().Single();
            double permissionWidth = Find<AgentPermissionModePicker>(composer, "PermissionPicker").Bounds.Width;
            model.Prompt = "冒頭のカットを確認して";
            await model.SendAsync();
            var bar = view.GetVisualDescendants().OfType<AgentThreadBar>().Single();
            var meter = Find<Border>(bar, "ContextMeter");
            var ring = meter.GetVisualDescendants().OfType<AgentContextRing>().Single();
            Assert.That(meter.IsEffectivelyVisible, Is.True);
            Assert.That(ring.Progress, Is.EqualTo(.84));
            Assert.That(ring.Classes, Does.Contain("warning"));
            model.DiscoverComposerSuggestions('/');
            var suggestions = model.GetComposerSuggestions(new AgentComposerToken(0, 1, '/', ""));
            Assert.That(suggestions.Select(row => row.Token).Where(token => token is "/clear" or "/compact"),
                Is.EqualTo(new[] { "/clear", "/compact" }));
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanSend || !model.IsRunning);

            model.Prompt = "/compact";
            Click(Find<Button>(view, "SendButton"));
            await compacting.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await HeadlessTestHelpers.WaitUntilAsync(() => Visible<AgentShimmerTextBlock>(view, "LiveTurnStatus")?.Text == AgentStrings.CompactingContext);
            finishCompaction.SetResult();
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanManageContext && ring.Progress == .12);
            // Its text is made in work posted to the UI thread, in the language of whoever runs that, so the icon tells it here.
            Assert.That(model.Timeline.OfType<AgentTimelineDividerItem>().Single().Icon, Is.EqualTo(Icon.ArrowMinimize));

            ClickMenu(bar, AgentStrings.ClearContext);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanManageContext && ring.Progress == 0
                && model.Timeline.OfType<AgentTimelineDividerItem>().Last().Text == AgentStrings.ContextCleared);
            var stored = new AgentThreadStore(workspace.Root);
            Assert.That((await stored.GetAsync(workspace.ProjectPath, model.SelectedThread!.Id))!.ExternalSessionId, Is.Null);

            model.Prompt = "次のカットを確認して";
            await model.SendAsync();
            Assert.That(ring.Classes, Does.Contain("critical"));
            window.MouseMove(meter.TranslatePoint(new Point(meter.Bounds.Width / 2, meter.Bounds.Height / 2), window)!.Value);
            ToolTip.SetIsOpen(meter, true);
            var tooltip = (StackPanel)ToolTip.GetTip(meter)!;
            await HeadlessTestHelpers.WaitUntilAsync(() => tooltip.Children.OfType<TextBlock>().All(text => !string.IsNullOrEmpty(text.Text)));
            var text = tooltip.Children.OfType<TextBlock>().Select(label => label.Text).ToArray();
            Assert.That(text[0], Does.Contain("96,000").And.Contain("100,000").And.Contain("96"));
            Assert.That(text.Skip(1), Is.EqualTo(new[] { model.ContextMeterInput, model.ContextMeterOutput, model.ContextMeterCache }));
            Assert.That(Find<Button>(composer, "ModelButton").Bounds.Width, Is.GreaterThan(40));
            Assert.That(Find<Button>(composer, "SceneContextChip").Bounds.Width, Is.GreaterThan(40));
            Assert.That(Find<AgentPermissionModePicker>(composer, "PermissionPicker").Bounds.Width, Is.EqualTo(permissionWidth));
            Capture(view, "phase4-context-meter");
            ToolTip.SetIsOpen(meter, false);

            model.Prompt = "/clear";
            Click(Find<Button>(view, "SendButton"));
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanManageContext && ring.Progress == 0);
            var timeline = new AgentThreadTimeline();
            timeline.Restore(await stored.ReadTimelineAsync(workspace.ProjectPath, model.SelectedThread!.Id));
            Assert.That(timeline.ContextUsage, Is.EqualTo(new AgentContextUsage(0, 100_000, 0, 0, 0)));
            Assert.That(timeline.Items.OfType<AgentTimelineDividerItem>().Count(item => item.Text == AgentStrings.ContextCleared), Is.EqualTo(2));
            timeline.Clear();
            ClickMenu(bar, AgentStrings.CompactContext);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanManageContext
                && model.Timeline.OfType<AgentTimelineDividerItem>().Last().Icon == Icon.ArrowMinimize);
        }
        finally
        {
            finishCompaction.TrySetResult();
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task ModelPickerSwitchesProviderInBothTabsAndActionsRegenerateAndFork()
    {
        using var ui = new JapaneseDock();
        var codex = AgentProviderDescriptor.Codex with { Command = Environment.ProcessPath! };
        var claude = AgentProviderDescriptor.ClaudeCode with { Command = Environment.ProcessPath!, DisplayName = "Claude" };
        await using var workspace = new AgentTabTestWorkspace { ProviderDescriptors = [codex, claude], DefaultProviderId = codex.Id };
        using var first = workspace.CreateWorkspace(workspace.Editor);
        using var other = workspace.CreateWorkspace(workspace.Editor);
        AgentTurnRequest? last = null;
        workspace.Bridge.Script = (request, _) =>
        {
            last = request;
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow,
                "冒頭のタイトルをセーフエリアに収めました。"));
            return Task.CompletedTask;
        };
        await first.InitializeAsync();
        first.Prompt = "# **冒頭のタイトルを調整する**";
        await first.SendAsync();
        Assert.That(first.ThreadTitle, Is.EqualTo("冒頭のタイトルを調整する"));
        var source = first.SelectedThread!;
        await first.RenameThreadAsync(source, "仮のタイトル");
        await other.InitializeAsync();
        var view = new AgentTabView { DataContext = first };
        var window = Open(view);
        try
        {
            var modelButton = Find<Button>(view, "ModelButton");
            Click(modelButton);
            var flyout = (Flyout)modelButton.Flyout!;
            var picker = (AgentModelPickerView)flyout.Content!;
            var option = picker.GetVisualDescendants().OfType<ToggleButton>()
                .Single(button => button.DataContext is AgentModelProviderRow row && row.Provider.Descriptor.Id == claude.Id);
            Click(option);
            var rows = Find<ListBox>(picker, "ModelRows");
            await HeadlessTestHelpers.WaitUntilAsync(() => Row(rows, "sonnet") is not null);
            Click(Row(rows, "sonnet")!);
            await HeadlessTestHelpers.WaitUntilAsync(() => first.CanManage && other.ProviderKind == AgentProviderKind.ClaudeCode);
            flyout.Hide();
            Assert.That(first.SelectedThread!.Model, Is.EqualTo("sonnet"));
            Assert.That(other.SelectedThread!.Model, Is.EqualTo("sonnet"));
            var expected = string.Format(AgentStrings.ProviderChangeNotice, codex.DisplayName, claude.DisplayName);
            Assert.That(first.Timeline.OfType<AgentTimelineDividerItem>().Single().Text, Is.EqualTo(expected));
            Assert.That(other.Timeline.OfType<AgentTimelineDividerItem>().Single().Text, Is.EqualTo(expected));
            Assert.That(modelButton.GetVisualDescendants().OfType<AgentProviderIcon>().Single().Brand, Is.EqualTo(AgentProviderBrand.ClaudeCode));
            Capture(view, "phase4-provider-switch");

            first.Prompt = "そのまま調整を続けて";
            await first.SendAsync();
            Assert.That(last!.PreviousMessages!.Select(message => message.Role), Is.EqualTo(new[] { "user", "assistant" }));
            var bar = view.GetVisualDescendants().OfType<AgentThreadBar>().Single();
            workspace.Bridge.Answer = _ => Task.FromResult("冒頭タイトルの調整");
            ClickMenu(bar, AgentStrings.RegenerateThreadTitle);
            await HeadlessTestHelpers.WaitUntilAsync(() => first.CanRegenerateTitle && first.ThreadTitle == "冒頭タイトルの調整");
            Assert.That(other.ThreadTitle, Is.EqualTo(first.ThreadTitle));
            ClickMenu(bar, AgentStrings.ForkThread);
            await HeadlessTestHelpers.WaitUntilAsync(() => first.CanManage && first.SelectedThread?.Id != source.Id);
            Assert.That(first.SelectedThread!.ProviderId, Is.EqualTo(claude.Id));
            Assert.That(first.Timeline.OfType<AgentUserItem>().Count(), Is.EqualTo(2));
            Assert.That(first.Timeline.OfType<AgentTimelineDividerItem>().Single().Text, Is.EqualTo(expected));
            Assert.That(first.DisplayTimeline.OfType<AgentTurnWorkItem>(), Is.Empty);
            Assert.That(other.SelectedThread!.Id, Is.EqualTo(source.Id));
        }
        finally
        {
            Close(window);
        }
    }

    // Browsing the models with the arrow keys moves only the highlight; Enter saves the one model it rests on.
    [AvaloniaTest]
    public async Task ModelPickerArrowKeysOnlyHighlightAndEnterSavesOneModel()
    {
        using var ui = new JapaneseDock();
        await using var workspace = CodexWorkspace();
        using var model = await StartThreadAsync(workspace);
        string? saved = model.SelectedThread!.Model;
        var view = new AgentTabView { DataContext = model };
        var window = Open(view);
        try
        {
            var modelButton = Find<Button>(view, "ModelButton");
            var flyout = (Flyout)modelButton.Flyout!;
            var picker = (AgentModelPickerView)flyout.Content!;
            Click(modelButton);
            var search = Find<TextBox>(picker, "ModelSearchBox");
            var rows = Find<ListBox>(picker, "ModelRows");
            await HeadlessTestHelpers.WaitUntilAsync(() => search.IsFocused && rows.ItemCount > 2);
            Press(window, PhysicalKey.ArrowDown);
            Press(window, PhysicalKey.ArrowDown);
            Assert.That(rows.SelectedIndex, Is.EqualTo(1));
            Press(window, PhysicalKey.Escape);
            Capture(view, "phase4-model-picker-arrow-keys");
            Assert.That(flyout.IsOpen, Is.False);
            Assert.That(model.SelectedThread!.Model, Is.EqualTo(saved));
            Assert.That(model.Timeline.OfType<AgentTimelineDividerItem>(), Is.Empty);

            Click(modelButton);
            await HeadlessTestHelpers.WaitUntilAsync(() => search.IsFocused && rows.ItemCount > 2);
            Press(window, PhysicalKey.ArrowDown);
            var highlighted = (AgentModelRow)rows.SelectedItem!;
            Press(window, PhysicalKey.Enter);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanManage && model.SelectedThread!.Model == highlighted.Model.Id);
            Assert.That(model.Timeline.OfType<AgentTimelineDividerItem>().Count(), Is.EqualTo(1));
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task EffortRowsSaveOnAClickOrEnterAndNotOnTheArrowKeys()
    {
        using var ui = new JapaneseDock();
        await using var workspace = CodexWorkspace("gpt-6.2-sol");
        using var model = await StartThreadAsync(workspace);
        var view = new AgentTabView { DataContext = model };
        // Wide enough for the efforts to stand beside the models, all in view.
        var window = AgentTabViewTests.CreateDockWindow(view, ThemeVariant.Dark, 560, 640);
        window.Show();
        HeadlessTestHelpers.Render(5);
        try
        {
            var modelButton = Find<Button>(view, "ModelButton");
            var picker = (AgentModelPickerView)((Flyout)modelButton.Flyout!).Content!;
            Click(modelButton);
            var efforts = Find<ListBox>(picker, "EffortRows");
            await HeadlessTestHelpers.WaitUntilAsync(() => efforts.ItemCount > 3);
            Click(efforts.GetVisualDescendants().OfType<ListBoxItem>()
                .Single(item => item.DataContext is AgentEffortRow { Value: "high" }));
            // Saving the effort can refresh the rows before the selected container is ready for keyboard input.
            ListBoxItem? selectedRow = null;
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                if (!model.CanManage || model.SelectedThread!.ReasoningEffort != "high"
                    || efforts.SelectedItem is not AgentEffortRow { Value: "high" } effort
                    || efforts.SelectedIndex < 0
                    || efforts.ContainerFromIndex(efforts.SelectedIndex) is not ListBoxItem { IsArrangeValid: true } row
                    || !ReferenceEquals(row.DataContext, effort))
                {
                    return false;
                }

                selectedRow = row;
                return true;
            }, message: "The saved high-effort row was not selected and laid out.");
            Assert.That(selectedRow!.Focus(), Is.True);
            Press(window, PhysicalKey.ArrowDown);
            Assert.That(((AgentEffortRow)efforts.SelectedItem!).Value, Is.EqualTo("xhigh"));
            Assert.That(model.SelectedThread!.ReasoningEffort, Is.EqualTo("high"));
            Press(window, PhysicalKey.Enter);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanManage && model.SelectedThread!.ReasoningEffort == "xhigh");
            Assert.That(model.Timeline.OfType<AgentTimelineDividerItem>().Count(), Is.EqualTo(2));
        }
        finally
        {
            Close(window);
        }
    }

    [AvaloniaTest]
    public async Task SwitcherPinsArchivesSearchesBodiesAndMarksBackgroundCompletionRead()
    {
        using var ui = new JapaneseDock();
        await using var workspace = new AgentTabTestWorkspace();
        var store = new AgentThreadStore(workspace.Root);
        var provider = workspace.ProviderDescriptors.Single();
        var pinned = await workspace.Runtime.CreateThreadAsync(workspace.ProjectPath, provider, "冒頭のメモ");
        var background = await workspace.Runtime.CreateThreadAsync(workspace.ProjectPath, provider, "カラー調整");
        var archived = await workspace.Runtime.CreateThreadAsync(workspace.ProjectPath, provider, "冒頭の旧案");
        using var model = workspace.CreateWorkspace(workspace.Editor);
        await model.InitializeAsync();
        await model.SelectThreadAsync(pinned);
        var view = new AgentTabView { DataContext = model };
        var window = Open(view);
        var started = new TaskCompletionSource<AgentTurnRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        workspace.Bridge.Script = async (request, ct) =>
        {
            started.TrySetResult(request);
            await end.Task.WaitAsync(ct);
            workspace.Bridge.Emit(new AgentAssistantMessageCompleted(request.ThreadId, request.TurnId,
                DateTimeOffset.UtcNow, "冒頭のカットの露出を少し上げました。"));
        };
        try
        {
            var bar = view.GetVisualDescendants().OfType<AgentThreadBar>().Single();
            ClickMenu(bar, AgentStrings.PinThread);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanManage && model.SelectedThread!.IsPinned);
            await model.SelectThreadAsync(archived);
            ClickMenu(bar, AgentStrings.ArchiveThread);
            await HeadlessTestHelpers.WaitUntilAsync(() => model.CanManage && model.SelectedThread!.IsArchived);
            Assert.That(model.RecentThreads.Select(row => row.Thread.Id), Does.Not.Contain(archived.Id));
            await model.SelectThreadAsync(background);
            model.Prompt = "カラーを調整して";
            var running = model.SendAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await model.SelectThreadAsync(pinned);
            end.SetResult();
            await running;
            Assert.That(model.FilteredThreads[0].Thread.Id, Is.EqualTo(pinned.Id));
            Assert.That(model.FilteredThreads.Single(row => row.Thread.Id == background.Id).IsUnread, Is.True);
            Assert.That(model.FilteredThreads.Select(row => row.Thread.Id), Does.Not.Contain(archived.Id));

            var switcher = Find<Button>(bar, "ThreadSwitcherButton");
            var switcherPresenter = switcher.GetVisualDescendants().OfType<ContentPresenter>()
                .Single(presenter => presenter.Name == "PART_ContentPresenter");
            window.MouseMove(switcher.TranslatePoint(new Point(switcher.Bounds.Width / 2, switcher.Bounds.Height / 2), window)!.Value);
            await HeadlessTestHelpers.WaitUntilAsync(() => switcher.IsPointerOver);
            Assert.That(switcher.Opacity, Is.EqualTo(0.8));
            Assert.That(switcherPresenter.Background, Is.EqualTo(Brushes.Transparent));
            Click(switcher);
            await HeadlessTestHelpers.WaitUntilAsync(() => switcher.Opacity == 0.5);
            Assert.That(switcherPresenter.Background, Is.EqualTo(Brushes.Transparent));
            var search = bar.FindControl<TextBox>("ThreadSearchBox")!;
            var archivedToggle = bar.FindControl<CheckBox>("ShowArchivedThreads")!;
