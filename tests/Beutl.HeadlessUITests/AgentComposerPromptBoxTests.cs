using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Language;
using Beutl.Testing.Headless;
using LiveMarkdown.Avalonia;
using Moq;
using CodeBlock = LiveMarkdown.Avalonia.CodeBlock;

namespace Beutl.HeadlessUITests;

// The composer edits raw Markdown in a TextBox and shows it formatted. These drive the real Agent tab
// with the keyboard, mouse and IME, and check what the prompt shows, where the caret goes, and what is
// sent.
[TestFixture]
[NonParallelizable]
public sealed class AgentComposerPromptBoxTests
{
    private const string RichPrompt =
        "# Trim the opening\n" +
        "Keep **the title** inside the *safe area* and check `render_preview` with ~~old~~ new [docs](https://example.com).\n" +
        "- first item with **a long phrase that wraps onto the next visual line** in the composer\n" +
        "  - nested item\n" +
        "- [ ] open task\n" +
        "- [x] done task\n" +
        "1. ordered item\n" +
        "> quoted **note** that is long enough to wrap onto a second visual line here\n" +
        "> > nested quote\n" +
        "\n" +
        "---\n" +
        "| Setting | Value | Notes |\n" +
        "| :--- | :---: | ---: |\n" +
        "| Fade in | 2 s | The title fades in over the wide shot |\n" +
        "\n" +
        "```csharp\n" +
        "var x = 1; // comment\n" +
        "Console.WriteLine(\"hi\");\n" +
        "```\n";

    [AvaloniaTest]
    public async Task An_unfocused_prompt_shows_its_markdown_formatted_and_keeps_it_raw()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt(RichPrompt, focus: false);

        AgentComposerDisplay display = host.Display;
        Assert.That(display.Revealed, Is.All.False, "nothing shows its syntax while the prompt is not being edited");
        Assert.That(display.Hidden, Is.Not.Empty);
        Assert.That(host.Prompt.Text, Is.EqualTo(RichPrompt));
        Assert.That(host.Model.Prompt, Is.EqualTo(RichPrompt), "the agent receives the raw Markdown");

        IReadOnlyList<TextRun> runs = host.Runs();
        Assert.That(runs.OfType<AgentComposerTableRun>(), Has.Exactly(1).Items, "the table is a grid");
        Assert.That(runs.OfType<AgentComposerBulletRun>(), Has.Exactly(2).Items, "a task item draws its box in place of a bullet");
        Assert.That(runs.OfType<AgentComposerTaskRun>().Select(run => run.IsChecked), Is.EqualTo(new[] { false, true }));
        Assert.That(TextRun(host, "Trim").Properties!.FontRenderingEmSize, Is.EqualTo(24).Within(0.01),
            "a level 1 heading takes the timeline's size");
        Assert.That(TextRun(host, "the title").Properties!.Typeface.Weight, Is.EqualTo(FontWeight.Bold));
        Assert.That(TextRun(host, "render_preview").Properties!.Typeface.GlyphTypeface.Metrics.IsFixedPitch, Is.True);
        Assert.That(runs.OfType<ShapedTextRun>().Any(run => run.Text.Span.IndexOf("**".AsSpan()) >= 0), Is.False,
            "no emphasis syntax is drawn");
        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "unfocused-dark");
    }

    // The bitmap read from another application's clipboard is a new one that only the composer holds.
    [AvaloniaTest]
    public async Task A_pasted_image_from_another_application_is_released_once_it_is_attached()
    {
        await using var host = await Host.ShowAsync();
        Bitmap bitmap = new RenderTargetBitmap(new PixelSize(4, 4));
        using var data = new DataTransfer();
        data.Add(DataTransferItem.Create(DataFormat.Bitmap, bitmap));
        var clipboard = new Mock<IClipboard>();
        clipboard.Setup(x => x.TryGetDataAsync()).ReturnsAsync(data);

        host.Prompt.RaiseEvent(new PastingFromClipboardEventArgs(TextBox.PastingFromClipboardEvent, clipboard.Object));
        await HeadlessTestHelpers.WaitUntilAsync(() => host.Model.Attachments.Count == 1);
        HeadlessTestHelpers.Settle();

        Assert.That(() => _ = bitmap.PixelSize, Throws.InstanceOf<ObjectDisposedException>());
    }

    [AvaloniaTest]
    public async Task Syntax_shows_where_the_caret_is_and_nowhere_else()
    {
        await using var host = await Host.ShowAsync();
        const string text = "# Heading\n- item **bold** end";
        host.SetPrompt(text, caret: text.IndexOf("bold", StringComparison.Ordinal) + 2);
        Assert.That(host.ShownSyntax(), Is.EqualTo(new[] { "**", "**" }), "the bold span the caret is in shows its delimiters");

        host.MoveCaret(text.IndexOf("item", StringComparison.Ordinal));
        Assert.That(host.ShownSyntax(), Is.Empty, "a bullet stays drawn while the caret is at its item's text");

        host.MoveCaret(text.IndexOf('-'));
        Assert.That(host.ShownSyntax(), Is.EqualTo(new[] { "- " }), "the bullet's source shows once the caret is on it");

        host.MoveCaret(3);
        Assert.That(host.ShownSyntax(), Is.EqualTo(new[] { "# " }), "a heading shows its prefix while its line is edited");

        Assert.That(host.Composer.FindControl<Button>("AddButton")!.Focus(), Is.True);
        HeadlessTestHelpers.Render(3);
        Assert.That(host.Prompt.IsEditing, Is.False);
        Assert.That(host.ShownSyntax(), Is.Empty, "leaving the prompt hides all syntax");
    }

    // What is hidden is not laid out, but what has changed in it is still rendered, which makes the text's layout then.
    [AvaloniaTest]
    public async Task A_prompt_that_loses_the_focus_as_it_is_hidden_can_be_rendered()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt("- a **cut**", caret: 6);
        Assert.That(host.ShownSyntax(), Is.Not.Empty);
        host.Composer.IsVisible = false;
        HeadlessTestHelpers.Render(3);
        host.Composer.IsVisible = true;
        HeadlessTestHelpers.Render(3);
        Assert.That(host.ShownSyntax(), Is.Empty);
    }

    [AvaloniaTest]
    public async Task Arrow_keys_step_over_hidden_syntax_and_every_press_moves_something()
    {
        await using var host = await Host.ShowAsync();
        const string text = "Use **bold**, `code` and [a link](https://example.com) here";
        host.SetPrompt(text, caret: text.Length);

        foreach (PhysicalKey key in new[] { PhysicalKey.ArrowLeft, PhysicalKey.ArrowRight })
        {
            for (int press = 0; press < text.Length; press++)
            {
                int caret = host.Prompt.CaretIndex;
                if ((key == PhysicalKey.ArrowLeft && caret == 0) || (key == PhysicalKey.ArrowRight && caret == text.Length))
                    break;

                Point before = host.CaretPoint();
                string[] shown = host.ShownSyntax();
                host.Window.KeyPressQwerty(key, RawInputModifiers.None);
                HeadlessTestHelpers.Render(2);

                Assert.That(host.Prompt.CaretIndex, Is.Not.EqualTo(caret), $"{key} from {caret} moved the caret");
                Assert.That(host.CaretIsInsideHiddenSyntax(), Is.False, $"{key} from {caret} stopped inside hidden syntax");
                Assert.That(host.CaretPoint() != before || !host.ShownSyntax().SequenceEqual(shown), Is.True,
                    $"{key} from {caret} changed neither the caret's place nor what shows");
            }
        }

        Assert.That(host.Prompt.CaretIndex, Is.EqualTo(text.Length));
    }

    [AvaloniaTest]
    public async Task Up_and_down_keep_the_caret_out_of_hidden_syntax()
    {
        await using var host = await Host.ShowAsync();
        const string text = "# Heading text\n**bold** words and more\n- item **x** here\n> quoted line\nplain line";
        host.SetPrompt(text, caret: text.Length);
        int lines = text.Count(c => c == '\n') + 1;

        var visited = new List<int>();
        foreach (PhysicalKey key in new[] { PhysicalKey.ArrowUp, PhysicalKey.ArrowDown })
        {
            for (int press = 0; press < lines; press++)
            {
                host.Window.KeyPressQwerty(key, RawInputModifiers.None);
                HeadlessTestHelpers.Render(2);
                visited.Add(host.Prompt.CaretIndex);
                Assert.That(host.CaretIsInsideHiddenSyntax(), Is.False,
                    $"{key} put the caret at {host.Prompt.CaretIndex}, inside hidden syntax");
            }
        }

        Assert.That(visited.Select(caret => text[..caret].Count(c => c == '\n')).Distinct().Count(), Is.EqualTo(lines),
            "the caret visited every line");
    }

    [AvaloniaTest]
    public async Task A_click_lands_where_it_points_and_shows_syntax_once_released()
    {
        await using var host = await Host.ShowAsync();
        const string text = "Keep **the title** inside the safe area";
        host.SetPrompt(text, focus: false);
        int target = text.IndexOf("title", StringComparison.Ordinal) + 2;
        Point point = host.WindowPointOf(target);
        host.WaitForHitTest(point);
        AgentComposerDisplay before = host.Display;

        host.Window.MouseDown(point, MouseButton.Left);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.IsFocused, Is.True);
        Assert.That(host.Prompt.CaretIndex, Is.EqualTo(target), "the caret lands on the character under the pointer");
        Assert.That(host.ShownSyntax(), Is.Empty, "the text does not move while the button is down");
        Assert.That(host.Display.Hidden.Count, Is.EqualTo(before.Hidden.Count));

        host.Window.MouseUp(point, MouseButton.Left);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.CaretIndex, Is.EqualTo(target));
        Assert.That(host.ShownSyntax(), Is.EqualTo(new[] { "**", "**" }), "the clicked span shows its syntax after the click");
    }

    [AvaloniaTest]
    public async Task Dragging_a_selection_keeps_the_text_still_until_release()
    {
        await using var host = await Host.ShowAsync();
        const string text = "one two **three** four five";
        host.SetPrompt(text, caret: text.Length);
        int from = text.IndexOf("two", StringComparison.Ordinal) + 1;
        int to = text.IndexOf("four", StringComparison.Ordinal) + 2;
        Point start = host.WindowPointOf(from);
        Point end = host.WindowPointOf(to);
        host.WaitForHitTest(start);

        host.Window.MouseDown(start, MouseButton.Left);
        foreach (double step in new[] { 0.25, 0.5, 0.75, 1 })
        {
            host.Window.MouseMove(new Point(start.X + (end.X - start.X) * step, start.Y), RawInputModifiers.LeftMouseButton);
            HeadlessTestHelpers.Render(2);
            Assert.That(host.ShownSyntax(), Is.Empty, "crossing the bold span does not show its syntax mid-drag");
        }

        Assert.That((host.Prompt.SelectionStart, host.Prompt.SelectionEnd), Is.EqualTo((from, to)));
        host.Window.MouseUp(end, MouseButton.Left);
        HeadlessTestHelpers.Render(2);
        Assert.That((host.Prompt.SelectionStart, host.Prompt.SelectionEnd), Is.EqualTo((from, to)),
            "releasing keeps the selection");
    }

    [AvaloniaTest]
    public async Task An_ime_composition_keeps_the_formatting_and_the_syntax_that_shows()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt("**bold** and\nsecond ", caret: "**bold** and\nsecond ".Length);
        string[] shown = host.ShownSyntax();

        host.Presenter.PreeditText = "確認";
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.Text, Is.EqualTo("**bold** and\nsecond "), "the composition is not committed yet");
        Assert.That(host.ShownSyntax(), Is.EqualTo(shown));
        Assert.That(TextRun(host, "bold").Properties!.Typeface.Weight, Is.EqualTo(FontWeight.Bold),
            "the rest of the prompt stays formatted while composing");
        Assert.That(TextRun(host, "確認").Properties!.TextDecorations, Is.Not.Null, "the composition is underlined");

        host.Presenter.PreeditText = null;
        host.Window.KeyTextInput("確認");
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Model.Prompt, Is.EqualTo("**bold** and\nsecond 確認"));
    }

    [AvaloniaTest]
    public async Task A_wrapping_composition_at_an_items_text_hangs_under_the_text()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt("- x", caret: 2);
        double contentX = host.Presenter.TextLayout.TextLines[0].GetDistanceFromCharacterHit(new CharacterHit(2));

        host.Presenter.PreeditText = string.Concat(Enumerable.Repeat("確認する", 20));
        HeadlessTestHelpers.Render(2);
        IReadOnlyList<TextLine> lines = host.Presenter.TextLayout.TextLines;
        Assert.That(lines, Has.Count.GreaterThan(1), "the composition wraps");
        Assert.That(lines[1].Start, Is.EqualTo(contentX).Within(0.5),
            "the wrapped composition hangs under the item's text, where the composition starts");
        host.Presenter.PreeditText = null;
    }

    [AvaloniaTest]
    public async Task Backspace_at_an_items_text_removes_its_whole_bullet()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt("- item", caret: 2);
        Assert.That(host.ShownSyntax(), Is.Empty);

        host.Window.KeyPressQwerty(PhysicalKey.Backspace, RawInputModifiers.None);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.Text, Is.EqualTo("item"), "the bullet goes in one keystroke, as it was drawn");
        Assert.That(host.Prompt.CaretIndex, Is.EqualTo(0));

        host.Prompt.Undo();
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Prompt.Text, Is.EqualTo("- item"));
    }

    [AvaloniaTest]
    public async Task Clicking_a_task_box_toggles_it_as_one_undoable_edit()
    {
        await using var host = await Host.ShowAsync();
        host.SetPrompt("- [ ] open task\nmore", caret: "- [ ] open task\nmore".Length);
        AgentComposerHiddenSyntax task = host.Display.Hidden.Single(hidden => hidden.Run is AgentComposerTaskRun);
        Point point = host.WindowPoint(host.Presenter.TextLayout.HitTestTextRange(task.Start, task.Run.Length).First().Center);
        host.WaitForHitTest(point);

        host.Window.MouseDown(point, MouseButton.Left);
        host.Window.MouseUp(point, MouseButton.Left);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Model.Prompt, Is.EqualTo("- [x] open task\nmore"));
        Assert.That(host.Prompt.CaretIndex, Is.EqualTo("- [ ] open task\nmore".Length), "the caret stays where it was");
        Assert.That(host.Runs().OfType<AgentComposerTaskRun>().Single().IsChecked, Is.True);

        host.Prompt.Undo();
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Model.Prompt, Is.EqualTo("- [ ] open task\nmore"));
    }

    [AvaloniaTest]
    public async Task Clicking_a_task_box_keeps_the_selection()
    {
        await using var host = await Host.ShowAsync();
        const string prompt = "- [ ] open task\nmore";
        int more = prompt.IndexOf("more", StringComparison.Ordinal);
        host.SetPrompt(prompt);
        host.Prompt.SelectionStart = more;
        host.Prompt.SelectionEnd = prompt.Length;
        HeadlessTestHelpers.Render(2);
        AgentComposerHiddenSyntax task = host.Display.Hidden.Single(hidden => hidden.Run is AgentComposerTaskRun);
        Point point = host.WindowPoint(host.Presenter.TextLayout.HitTestTextRange(task.Start, task.Run.Length).First().Center);
        host.WaitForHitTest(point);

        host.Window.MouseDown(point, MouseButton.Left);
        host.Window.MouseUp(point, MouseButton.Left);
        HeadlessTestHelpers.Render(2);
        Assert.That(host.Model.Prompt, Is.EqualTo("- [x] open task\nmore"));
        Assert.That((host.Prompt.SelectionStart, host.Prompt.SelectionEnd), Is.EqualTo((more, prompt.Length)),
            "the selected text stays selected");
    }

    [AvaloniaTest]
    public async Task A_task_box_takes_its_bullets_place_in_the_composer_and_the_sent_bubble()
    {
        await using var host = await Host.ShowAsync();
        const string prompt = "- plain item\n- [ ] open task\n- [x] done task";
        host.SetPrompt(prompt, focus: false);

        TextLayout layout = host.Presenter.TextLayout;
        double X(int index) => layout.HitTestTextPosition(host.Display.ToDisplay(index)).X;
        Assert.That(host.Runs().OfType<AgentComposerBulletRun>(), Has.Exactly(1).Items, "only the plain item draws a bullet");
        AgentComposerHiddenSyntax[] tasks = host.Display.Hidden.Where(hidden => hidden.Run is AgentComposerTaskRun).ToArray();
        Assert.That(tasks, Has.Length.EqualTo(2));
        foreach (AgentComposerHiddenSyntax task in tasks)
        {
            Assert.That(X(task.Marker.Start), Is.EqualTo(X(0)).Within(0.5), "the box is in the bullet's column");
            Assert.That(X(task.Marker.End), Is.EqualTo(X(prompt.IndexOf("plain", StringComparison.Ordinal))).Within(0.5),
                "the box fills that column, so the task's text column is the plain item's");
        }

        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "task-bullets-composer");

        await host.Model.SendAsync();
        AgentMarkdownRenderer bubble = await host.WaitForRendererAsync<AgentUserItem>();
        MarkdownListMarker[] bullets = bubble.GetVisualDescendants().OfType<MarkdownListMarker>()
            .Where(marker => marker.Classes.Contains("ListBlockBullet")).ToArray();
        CheckBox[] boxes = bubble.GetVisualDescendants().OfType<CheckBox>()
            .Where(box => box.Classes.Contains("TaskList")).ToArray();
        Assert.That(bullets.Select(bullet => bullet.Opacity), Is.EqualTo(new[] { 1.0, 0.0, 0.0 }),
            "the bubble draws no bullet for a task item either");
        Assert.That(boxes.Select(box => box.IsChecked), Is.EqualTo(new bool?[] { false, true }));
        Assert.That(boxes.Select(box => box.CornerRadius), Is.All.EqualTo(new CornerRadius(3)),
            "boxes are rounded squares like the composer's, not circles that read as bullets");
        foreach ((CheckBox box, MarkdownListMarker bullet) in boxes.Zip(bullets.Skip(1)))
        {
            MarkdownTextBlock paragraph = box.FindAncestorOfType<MarkdownTextBlock>()!;
            TextBlock glyph = Glyphs(bullet);
            double boxLeft = box.TranslatePoint(default, bubble)!.Value.X;
            double bulletCenter = glyph.TranslatePoint(default, bubble)!.Value.X + glyph.Bounds.Width / 2;
            double textLeft = paragraph.TranslatePoint(default, bubble)!.Value.X;
            Assert.That(bulletCenter, Is.InRange(boxLeft, boxLeft + box.Bounds.Width), "the box is drawn where its bullet would be");
            Assert.That(boxLeft + box.Bounds.Width, Is.LessThanOrEqualTo(textLeft), "the box takes no width from the item's text");
            Assert.That(paragraph.ClipToBounds, Is.False, "the paragraph does not cut off the box it holds outside itself");
        }

        // Laid out is not drawn: the checked box's fill has to reach the frame, once the timeline has faded in in place
        // of the empty state.
        AgentTimelineView timeline = host.View.GetVisualDescendants().OfType<AgentTimelineView>().Single();
        await HeadlessTestHelpers.WaitUntilAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return timeline.Opacity == 1;
        }, message: "The timeline did not fade in.");
        Point fill = boxes[1].TranslatePoint(new Point(boxes[1].Bounds.Width / 2, 3), host.Window)!.Value;
        using (var frame = host.Window.CaptureRenderedFrame()!)
        {
            Assert.That(HeadlessTestHelpers.ReadPixel(frame, new PixelPoint((int)fill.X, (int)fill.Y)), Is.EqualTo((30, 144, 255)),
                "the checked box shows its DodgerBlue fill");
        }

        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "task-bullets-bubble");
    }

    [AvaloniaTest]
    public async Task Bullets_and_numbers_in_the_sent_bubble_sit_on_their_items_text()
    {
        await using var host = await Host.ShowAsync();
        host.Model.Prompt = "- one\n  - nested\n- [ ] task\n\n1. first\n2. second";
        await host.Model.SendAsync();
        AgentMarkdownRenderer bubble = await host.WaitForRendererAsync<AgentUserItem>();

        MarkdownListMarker[] markers = bubble.GetVisualDescendants().OfType<MarkdownListMarker>().ToArray();
        Assert.That(markers.Select(marker => Glyphs(marker).Text), Is.EquivalentTo(new[] { "●", "○", "●", "1.", "2." }));
        var shifts = new List<double>();
        foreach (MarkdownListMarker marker in markers)
        {
            AssertOnItsItemsBaseline(marker, bubble);
            TextBlock glyph = Glyphs(marker);
            Assert.That(glyph.RenderTransform, Is.TypeOf<TranslateTransform>(), $"'{glyph.Text}' is lined up with its item's text");
            shifts.Add(((TranslateTransform)glyph.RenderTransform!).Y);
        }

        // How far LiveMarkdown sets the markers above their items' text depends on the fonts: more than 1 px on
        // macOS, about 0.7 px for a bullet on Linux. Some marker still misses its baseline by more than the
        // tolerance above without the shift, so the baselines line up because of it.
        Assert.That(shifts.Max(), Is.GreaterThan(0.5), "LiveMarkdown sets a marker higher than its item's text");

        HeadlessCapture.SaveIfRequested(host.View, "agent-composer-markdown", "list-markers-bubble");
    }

    [AvaloniaTest]
    public async Task An_ordered_task_item_keeps_its_number_and_a_bullet_task_item_its_bullet_column()
    {
        await using var host = await Host.ShowAsync();
        // The task list is on its own, so no other item's bullet gives it its column.
        host.Model.Prompt = "1. [ ] first\n2. [x] second\n\nPlain:\n\n- plain item\n\nTasks:\n\n- [ ] task item";
        await host.Model.SendAsync();
        AgentMarkdownRenderer bubble = await host.WaitForRendererAsync<AgentUserItem>();

        MarkdownListMarker[] markers = bubble.GetVisualDescendants().OfType<MarkdownListMarker>().ToArray();
        CheckBox[] boxes = bubble.GetVisualDescendants().OfType<CheckBox>().ToArray();
        Assert.That(markers.Select(marker => Glyphs(marker).Text), Is.EqualTo(new[] { "1.", "2.", "●", "●" }));
        Assert.That(boxes, Has.Length.EqualTo(3));
        foreach ((MarkdownListMarker marker, CheckBox box) in markers.Take(2).Zip(boxes))
        {
            TextBlock number = Glyphs(marker);
            Assert.That(number.IsEffectivelyVisible, Is.True, $"'{number.Text}' is shown");
            Assert.That(marker.Opacity, Is.EqualTo(1), $"'{number.Text}' is drawn");
            double numberRight = number.TranslatePoint(new Point(number.Bounds.Width, 0), bubble)!.Value.X;
            Assert.That(number.Bounds.Width, Is.GreaterThan(0));
            Assert.That(box.TranslatePoint(default, bubble)!.Value.X, Is.GreaterThanOrEqualTo(numberRight),
                "the box is not moved into the number's column");
        }

        MarkdownListMarker plain = markers[2];
        MarkdownListMarker task = markers[3];
        double TextLeft(MarkdownListMarker marker)
        {
            var grid = (Panel)marker.GetVisualParent()!;
            Control item = grid.Children.Single(child => Grid.GetRow(child) == Grid.GetRow(marker) && Grid.GetColumn(child) == 1);
            return item.GetVisualDescendants().OfType<MarkdownTextBlock>().First().TranslatePoint(default, bubble)!.Value.X;
        }

        Assert.That(task.Opacity, Is.Zero, "the box takes the bullet's place");
        Assert.That(task.Bounds.Width, Is.EqualTo(plain.Bounds.Width).Within(0.5), "the bullet keeps its column");
        Assert.That(TextLeft(task), Is.EqualTo(TextLeft(plain)).Within(0.5), "a task's text starts where an item's does");
    }

    [AvaloniaTest]
    public async Task Bullets_show_a_glyph_for_their_level_and_numbers_stay_numbers()
    {
        await using var host = await Host.ShowAsync();
        host.Model.Prompt = "- zero\n  - one\n    - two\n      - three\n        - four\n\nBetween:\n\n"
            + "1. first\n   - bullet in a number\n2. second\n\nBetween:\n\n- bullet\n  1. number in a bullet\n\n"
            + "Between:\n\n3. third\n4. [ ] fourth";
        await host.Model.SendAsync();
        AgentMarkdownRenderer bubble = await host.WaitForRendererAsync<AgentUserItem>();

        MarkdownListMarker[] markers = bubble.GetVisualDescendants().OfType<MarkdownListMarker>().ToArray();
        Assert.That(markers.Select(marker => Glyphs(marker).Text),
            Is.EqualTo(new[] { "●", "○", "■", "□", "●", "1.", "○", "2.", "●", "1.", "3.", "4." }));
        Assert.That(markers.Select(marker => Glyphs(marker).IsEffectivelyVisible), Is.All.True);
    }

    [AvaloniaTest]
    public async Task A_streamed_list_ends_with_the_markers_of_the_same_text_shown_at_once()
    {
        await using var host = await Host.ShowAsync();
        // The first item is a plain bullet until its box has arrived, and "title" is a paragraph until it is
        // underlined into a heading.
        string[] chunks = ["- [", " ] open task", "\n- plain item", "\n- [x] done task", "\n- title", "\n  ---",
            "\n\n1. first\n2. [ ] second"];
        var shown = new TaskCompletionSource[chunks.Length];
        for (int index = 0; index < chunks.Length; index++)
            shown[index] = new TaskCompletionSource();
        host.Workspace.Bridge.Script = async (request, ct) =>
        {
            var (thread, turn, _, _) = request;
            for (int index = 0; index < chunks.Length; index++)
            {
                host.Workspace.Bridge.Emit(new AgentAssistantTextDelta(thread, turn, DateTimeOffset.UtcNow, chunks[index]));
                await shown[index].Task.WaitAsync(ct);
            }
        };
        host.Model.Prompt = string.Concat(chunks);
        Task send = host.Model.SendAsync();
        AgentMarkdownRenderer reply = await host.WaitForRendererAsync<AgentAssistantItem>();

        static MarkdownListMarker[] Markers(Visual visual) => visual.GetVisualDescendants().OfType<MarkdownListMarker>().ToArray();
        Func<bool>[] arrived =
        [
            () => Markers(reply).Length == 1,
            () => reply.GetVisualDescendants().OfType<CheckBox>().Any(),
            () => Markers(reply).Length == 2,
            () => Markers(reply).Length == 3,
            () => Markers(reply).Length == 4,
            () => reply.GetVisualDescendants().OfType<MarkdownHeading>().Any(),
            () => Markers(reply).Length == 6,
        ];
        AgentMarkdownRenderer? bubble = null;
        for (int index = 0; index < chunks.Length; index++)
        {
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return arrived[index]();
            }, message: $"'{chunks[index]}' did not arrive.");
            if (index == 0)
                Assert.That(Markers(reply).Single().Opacity, Is.EqualTo(1), "the item is a plain bullet before its box arrives");

            if (index == chunks.Length - 1)
            {
                // Compared before the turn ends, while the reply is still the renderer that the chunks went to.
                bubble = await host.WaitForRendererAsync<AgentUserItem>();
                HeadlessTestHelpers.Render(3);
                Assert.That(ListState(reply), Is.EqualTo(ListState(bubble)));
            }

            shown[index].SetResult();
        }

        await send;
        Assert.That(Markers(bubble!).Select(marker => marker.Opacity), Is.EqualTo(new[] { 0.0, 1.0, 0.0, 1.0, 1.0, 1.0 }));
        Assert.That(Markers(bubble!).Select(marker => Glyphs(marker).Text), Is.EqualTo(new[] { "●", "●", "●", "●", "1.", "2." }));
        Assert.That(Glyphs(Markers(bubble!)[1]).RenderTransform, Is.TypeOf<TranslateTransform>(), "an item's bullet is lined up");
        Assert.That(Glyphs(Markers(bubble!)[3]).RenderTransform, Is.Null, "a heading's bullet is left where it is");

        // What a list draws of its markers and task boxes.
        static string[] ListState(AgentMarkdownRenderer renderer) =>
        [
            .. Markers(renderer).Select(marker => FormattableString.Invariant(
                $"{Classes(marker)} {marker.Opacity} {Glyphs(marker).Text} {(Glyphs(marker).RenderTransform as TranslateTransform)?.Y:0.###}")),
            .. renderer.GetVisualDescendants().OfType<CheckBox>().Select(box => $"box {Classes(box)} {box.Margin}"),
            .. renderer.GetVisualDescendants().OfType<MarkdownTextBlock>().Select(text => $"text {Classes(text)}"),
        ];

        static string Classes(Control control) => string.Join('.', control.Classes.Where(name => !name.StartsWith(':')).Order());
    }

    [AvaloniaTest]
    public void A_bullet_or_number_moved_past_its_marker_is_drawn_whole()
    {
        var renderer = new AgentMarkdownRenderer { StaticMarkdown = "- one\n\n1. first" };
        var window = new Window { Width = 390, Height = 300 };
        window.Styles.Add(new StyleInclude((Uri?)null)
        {
            Source = new Uri("avares://Beutl.Editor.Components/AgentTab/Views/AgentMarkdownStyles.axaml"),
        });
        // Tall lines move the glyphs far down, whatever the fonts of the machine.
        window.Styles.Add(new Style(selector => selector.OfType<MarkdownTextBlock>())
        {
            Setters = { new Setter(TextBlock.LineHeightProperty, 60d) },
        });
        window.Content = renderer;
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(2);
            MarkdownListMarker[] markers = renderer.GetVisualDescendants().OfType<MarkdownListMarker>().ToArray();
            Assert.That(markers.Select(marker => Glyphs(marker).Text), Is.EqualTo(new[] { "●", "1." }));
            foreach (MarkdownListMarker marker in markers)
            {
                TextBlock glyph = Glyphs(marker);
                Rect DrawnIn(Visual visual) => new(glyph.TranslatePoint(default, visual)!.Value, glyph.Bounds.Size);
                Assert.That(DrawnIn(marker).Bottom, Is.GreaterThan(marker.Bounds.Height), "the glyph is moved past its marker");
                foreach (Visual ancestor in glyph.GetVisualAncestors().TakeWhile(visual => visual != renderer).Append(renderer))
                {
                    if (ancestor.ClipToBounds)
                    {
                        Assert.That(new Rect(ancestor.Bounds.Size).Contains(DrawnIn(ancestor)), Is.True,
                            $"'{glyph.Text}' is not cut off by its {ancestor.GetType().Name}");
                    }
                }
            }
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public void A_list_is_lined_up_on_its_first_layout()
    {
        var renderer = new AgentMarkdownRenderer { StaticMarkdown = "- one\n\n1. first" };
        Window window = MarkdownWindow(renderer);
        try
        {
            // Show lays the window out, as for the first frame. What that queued, such as Loaded, has not run.
            window.Show();
            MarkdownListMarker[] markers = renderer.GetVisualDescendants().OfType<MarkdownListMarker>().ToArray();
            Assert.That(markers.Select(marker => Glyphs(marker).Text), Is.EqualTo(new[] { "●", "1." }));
            Assert.That(markers.Select(marker => Glyphs(marker).RenderTransform), Is.All.TypeOf<TranslateTransform>());
            foreach (MarkdownListMarker marker in markers)
                AssertOnItsItemsBaseline(marker, renderer);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    // A floating Agent tab's window is hidden while another scene is shown, and its reply goes on growing.
    [AvaloniaTest]
    public async Task A_marker_added_while_the_window_is_hidden_is_lined_up_when_it_shows()
    {
        var markdown = new ObservableStringBuilder();
        var renderer = new AgentMarkdownRenderer { MarkdownBuilder = markdown };
        Window window = MarkdownWindow(renderer);
        MarkdownListMarker[] Markers() => renderer.GetVisualDescendants().OfType<MarkdownListMarker>().ToArray();
        try
        {
            window.Show();
            markdown.Append("1. first\n   - one\n");
            await HeadlessTestHelpers.WaitUntilAsync(() =>
            {
                HeadlessTestHelpers.Render();
                return Markers().Length == 2;
            });
            window.Hide();
            markdown.Append("   - two\n2. second\n");
            // Without a render tick, so the new markers are loaded before anything lays them out.
            await HeadlessTestHelpers.WaitUntilAsync(() => Markers().Length == 4);
            window.Show();
            HeadlessTestHelpers.Render(2);

            Assert.That(Markers().Select(marker => Glyphs(marker).Text), Is.EquivalentTo(new[] { "1.", "○", "○", "2." }));
            foreach (MarkdownListMarker marker in Markers())
                AssertOnItsItemsBaseline(marker, renderer);
        }
        finally
        {
            window.Close();
            HeadlessTestHelpers.Settle();
        }
    }

    [AvaloniaTest]
    public async Task A_sent_tables_cells_start_at_the_top_of_their_row()
    {
        await using var host = await Host.ShowAsync();
        host.Model.Prompt = "+------+---------+-------+\n"
            + "| Name | Notes   | Value |\n"
            + "+======+=========+=======+\n"
            + "| Fade | First.  | 2 s   |\n"
            + "|      |         |       |\n"
            + "|      | Second. |       |\n"
            + "+------+---------+-------+";
        await host.Model.SendAsync();
        AgentMarkdownRenderer bubble = await host.WaitForRendererAsync<AgentUserItem>();

        double Top(string text) => bubble.GetVisualDescendants().OfType<MarkdownTextBlock>()
            .Single(block => block.Inlines?.Text == text).TranslatePoint(default, bubble)!.Value.Y;
        Assert.That(Top("Second."), Is.GreaterThan(Top("First.")), "the row is as tall as two paragraphs");
