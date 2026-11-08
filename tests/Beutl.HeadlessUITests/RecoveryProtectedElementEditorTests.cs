using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Serialization;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using SizeRow = Beutl.Editor.Components.PropertyEditors.ViewModels.CombinedEditorViewModel<float, Beutl.Graphics.Size, (float, float)>;

namespace Beutl.HeadlessUITests;

// An element whose file holds a value that could not be loaded and that saving would not write back (here a
// keyframe easing from a plugin that is not installed) keeps that file until it is repaired, so its edits would
// not be saved. The editor says so once when the scene opens, shows the clip as read-only, refuses ordinary
// edits, and still lets the user remove or replace what could not be loaded, or delete the clip.
//
// An object whose type could not be loaded does not protect its element: it saves the JSON it was read from,
// so the clip stays editable, the object itself is read-only, and the project shows once that it keeps data it
// cannot show.
[TestFixture]
public sealed class RecoveryProtectedElementEditorTests
{
    private const string ElementName = "Protected clip";

    private const string MissingEasingType = "[Missing.Plugin]Missing.Namespace:MissingEasing";

    [AvaloniaTest]
    public async Task Opening_the_scene_shows_one_notice_that_names_the_element()
    {
        (string projectPath, _) = await CreateProjectWithUnreadableEasing("recovery-notice");
        using var notifications = new NotificationCapture(TestShell.Notifications);
        try
        {
            EditViewModel editor = await OpenProjectAsync(projectPath);
            Notification[] notices = notifications.All
                .Where(n => n.Title == MessageStrings.RecoveryProtectedElementsTitle)
                .ToArray();

            Assert.That(notices, Has.Length.EqualTo(1));
            Assert.Multiple(() =>
            {
                Assert.That(notices[0].Type, Is.EqualTo(NotificationType.Warning));
                Assert.That(notices[0].Expiration, Is.EqualTo(Timeout.InfiniteTimeSpan));
                Assert.That(notices[0].Message, Does.Contain(ElementName));
                Assert.That(notices[0].Message, Does.Contain(editor.Scene.Name.Value));
                Assert.That(notices[0].CancellationToken.IsCancellationRequested, Is.False);
            });

            await TestReset.ResetShellAsync();
            Assert.That(notices[0].CancellationToken.IsCancellationRequested, Is.True,
                "Closing the editor must dismiss its notice.");
        }
        finally
        {
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    public async Task Timeline_shows_the_clip_as_read_only_and_still_deletes_it()
    {
        (string projectPath, string elementPath) = await CreateProjectWithUnreadableEasing("recovery-timeline");
        byte[] original = File.ReadAllBytes(elementPath);
        EditViewModel editor = await OpenProjectAsync(projectPath);
        var window = new Window { Content = new EditView { DataContext = editor }, Width = 1200, Height = 800 };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(5);
            ElementView view = window.GetVisualDescendants().OfType<ElementView>().Single();
            var viewModel = (ElementViewModel)view.DataContext!;
            Control border = Named(view, "border");
            Control lockIcon = Named(view, "lockIcon");
            Control recoveryIcon = Named(view, "recoveryIcon");
            Control dataIcon = Named(view, "undisplayableDataIcon");
            Control label = Named(view, "textBlock");

            Assert.Multiple(() =>
            {
                Assert.That(viewModel.IsRecoveryProtected.Value, Is.True);
                Assert.That(viewModel.IsEditable.Value, Is.False);
                Assert.That(viewModel.IsLockedByUser.Value, Is.False);
                Assert.That(viewModel.CanToggleLock.Value, Is.False, "A lock on this clip would not be saved.");
                Assert.That(recoveryIcon.IsVisible, Is.True);
                Assert.That(dataIcon.IsVisible, Is.True);
                Assert.That(lockIcon.IsVisible, Is.False, "The clip is not locked by the user.");
                Assert.That(ToolTip.GetTip(border), Does.StartWith(MessageStrings.RecoveryProtectedElementToolTip)
                    .And.Contain(UndisplayableDataStrings.LossyEasing));
                double glyphRight = dataIcon.TranslatePoint(new Point(dataIcon.Bounds.Width, 0), view)!.Value.X;
                double labelLeft = label.TranslatePoint(new Point(0, 0), view)!.Value.X;
                Assert.That(labelLeft, Is.GreaterThanOrEqualTo(glyphRight), "The name must clear the glyph.");
            });

            var menu = (FAMenuFlyout)border.ContextFlyout!;
            FAToggleMenuFlyoutItem lockItem = menu.Items.OfType<FAToggleMenuFlyoutItem>().Single(item => item.Name == "lockElement");
            // The menu updates its items each time it opens, so check a later opening as well.
            var lockOffered = new List<bool>();
            for (int i = 0; i < 2; i++)
            {
                menu.ShowAt(border);
                HeadlessTestHelpers.Render();
                lockOffered.Add(lockItem.IsEnabled);
                menu.Hide();
                HeadlessTestHelpers.Settle();
            }

            Assert.That(lockOffered, Is.EqualTo(new[] { false, false }), "Locking this clip would not be saved.");

            viewModel.Timeline.SelectElement(viewModel);
            viewModel.Delete.Execute();
            HeadlessTestHelpers.Settle();
            Assert.Multiple(() =>
            {
                Assert.That(editor.Scene.Children, Is.Empty);
                Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(original),
                    "Deleting a protected clip leaves its retained file alone.");
            });
        }
        finally
        {
            window.Close();
            await TestReset.ResetShellAsync();
        }
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public async Task Property_editors_refuse_edits_but_allow_removing_and_replacing_what_could_not_be_loaded(bool replaceByAdding)
    {
        (string projectPath, string elementPath) = await CreateProjectWithUnreadableEasings($"recovery-properties-{replaceByAdding}");
        EditViewModel editor = await OpenProjectAsync(projectPath);
        Element element = editor.Scene.Children.Single();
        var shape = (RectShape)element.Objects[0];
        EngineObject healthy = element.Objects[1];
        EngineObject unavailable = element.Objects[2];
        Assert.That(element.SuppressedStorageSource, Is.Not.Null);
        ((IEditorSelection)editor.GetService(typeof(IEditorSelection))!).Select(element);
        HeadlessTestHelpers.Settle();
        using var tab = new ElementPropertyTabViewModel(editor);
        tab.Element.Value = element;
        HeadlessTestHelpers.Settle();
        editor.HistoryManager.Commit("test setup");
        int before = editor.HistoryManager.UndoCount;

        NumberEditorViewModel<float> width = PropertyEditorTestHost.FindNumberEditor(tab.Items[0].Properties, shape.Width);
        TransformEditorViewModel transform = PropertyEditorTestHost.Flatten(tab.Items[0].Properties, includeGroups: false)
            .OfType<TransformEditorViewModel>().Single();
        float oldWidth = shape.Width.Value;
        width.SetValue(oldWidth, oldWidth + 10);
        transform.IsEnabled.Value = !transform.IsEnabled.Value;
        var objectView = new EngineObjectPropertyView { DataContext = tab.Items[1] };
        objectView.Remove_Click(null, new RoutedEventArgs());

        Assert.Multiple(() =>
        {
            Assert.That(tab.CanEdit.Value, Is.False);
            Assert.That(width.CanEdit.Value, Is.False);
            Assert.That(shape.Width.Value, Is.EqualTo(oldWidth));
            Assert.That(shape.Transform.Value!.IsEnabled.Value, Is.True, "Toggling the transform would not be saved.");
            Assert.That(transform.NeedsRepair, Is.True, "Its right-click menu offers replacing it.");
            Assert.That(tab.Items[0].CanReplace.Value, Is.True, "The shape holds the transform with the unreadable easing.");
            Assert.That(tab.Items[1].CanReplace.Value, Is.False);
            Assert.That(element.Objects, Does.Contain(healthy));
            Assert.That(tab.Items[2].CanReplace.Value, Is.True);
            Assert.That(editor.HistoryManager.UndoCount, Is.EqualTo(before));
        });

        // Replacing the transform is a repair, whether it is cleared or something is added in its place. Another
        // unreadable easing remains, so the element stays protected until the object that holds it is removed too.
        if (replaceByAdding)
        {
            transform.AddItem(new ScaleTransform(150, 150));
        }
        else
        {
            transform.SetNull();
        }

        Type? replacement = replaceByAdding ? typeof(ScaleTransform) : null;
        HeadlessTestHelpers.Settle();
        objectView.DataContext = tab.Items[0];
        objectView.Remove_Click(null, new RoutedEventArgs());
        Assert.Multiple(() =>
        {
            Assert.That(shape.Transform.Value?.GetType(), Is.EqualTo(replacement));
            Assert.That(element.SuppressedStorageSource, Is.Not.Null);
            Assert.That(tab.CanEdit.Value, Is.False);
            Assert.That(element.Objects, Does.Contain(shape), "The shape no longer holds anything to repair.");
        });

        objectView.DataContext = tab.Items.Single(item => item.Model == unavailable);
        objectView.Remove_Click(null, new RoutedEventArgs());
        HeadlessTestHelpers.Settle();
        Assert.Multiple(() =>
        {
            Assert.That(element.Objects, Does.Not.Contain(unavailable));
            Assert.That(element.SuppressedStorageSource, Is.Null, "Removing the last unreadable easing completes the repair.");
            Assert.That(tab.CanEdit.Value, Is.True);
            Assert.That(width.CanEdit.Value, Is.True);
        });

        width.SetValue(oldWidth, oldWidth + 10);
        await editor.SaveAsync();
        Element saved = CoreSerializer.RestoreFromUri<Element>(new Uri(elementPath));
        Assert.Multiple(() =>
        {
            Assert.That(((RectShape)saved.Objects[0]).Width.Value, Is.EqualTo(oldWidth + 10));
            Assert.That(((RectShape)saved.Objects[0]).Transform.Value?.GetType(), Is.EqualTo(replacement));
            Assert.That(saved.Objects, Has.Count.EqualTo(2));
            Assert.That(saved.SuppressedStorageSource, Is.Null);
        });
        await TestReset.ResetShellAsync();
    }

    // A clip whose effect and one of whose objects have types that could not be loaded stays editable, and so do
    // the fallbacks' known members: turning them off is saved, and the rest of them is saved as it was read.
    [AvaloniaTest]
    public async Task Property_editors_keep_a_clip_with_missing_types_editable_and_save_turning_its_fallbacks_off()
    {
        (string projectPath, string elementPath) = await CreateProjectWithMissingTypes("missing-types-properties");
        JsonObject written = JsonNode.Parse(File.ReadAllText(elementPath))!.AsObject();
        EditViewModel editor = await OpenProjectAsync(projectPath);
        Element element = editor.Scene.Children.Single();
        var shape = (RectShape)element.Objects[0];
        EngineObject healthy = element.Objects[1];
        EngineObject unavailable = element.Objects[2];
        Assert.That(shape.FilterEffect.Value, Is.InstanceOf<IFallback>());
        Assert.That(unavailable, Is.InstanceOf<IFallback>());
        ((IEditorSelection)editor.GetService(typeof(IEditorSelection))!).Select(element);
        HeadlessTestHelpers.Settle();
        using var tab = new ElementPropertyTabViewModel(editor);
        tab.Element.Value = element;
        HeadlessTestHelpers.Settle();
        EngineObjectPropertyViewModel unavailableItem = tab.Items.Single(item => item.Model == unavailable);

        NumberEditorViewModel<float> width = PropertyEditorTestHost.FindNumberEditor(tab.Items[0].Properties, shape.Width);
        FilterEffectEditorViewModel filter = PropertyEditorTestHost.Flatten(tab.Items[0].Properties, includeGroups: false)
            .OfType<FilterEffectEditorViewModel>().Single();
        float oldWidth = shape.Width.Value;
        width.SetValue(oldWidth, oldWidth + 10);
        filter.IsEnabled.Value = false;
        unavailableItem.IsEnabled.Value = false;
        var objectView = new EngineObjectPropertyView { DataContext = tab.Items[1] };
        objectView.Remove_Click(null, new RoutedEventArgs());
        HeadlessTestHelpers.Settle();

        Assert.Multiple(() =>
        {
            Assert.That(element.SuppressedStorageSource, Is.Null);
            Assert.That(tab.CanEdit.Value, Is.True);
            Assert.That(shape.Width.Value, Is.EqualTo(oldWidth + 10));
            Assert.That(shape.FilterEffect.Value!.IsEnabled.Value, Is.False);
            Assert.That(unavailable.IsEnabled.Value, Is.False);
            Assert.That(unavailableItem.CanToggleEnabled.Value, Is.True);
            Assert.That(element.Objects, Does.Not.Contain(healthy));
        });

        var window = new Window
        {
            Width = 360,
            Height = 220,
            Content = new EngineObjectPropertyView { DataContext = unavailableItem },
        };
        try
        {
            window.Show();
            HeadlessTestHelpers.Render(5);
            ToggleButton visibility = window.GetVisualDescendants().OfType<ToggleButton>()
                .Single(button => button.Name == "VisibilityButton");
            Assert.That(visibility.IsEnabled, Is.True);
        }
        finally
        {
            window.Close();
        }

        await editor.SaveAsync();
        JsonObject saved = JsonNode.Parse(File.ReadAllText(elementPath))!.AsObject();
        JsonArray writtenObjects = written[nameof(Element.Objects)]!.AsArray();
        JsonArray savedObjects = saved[nameof(Element.Objects)]!.AsArray();
        JsonNode effect = writtenObjects[0]![nameof(RectShape.FilterEffect)]!.DeepClone();
        effect[nameof(EngineObject.IsEnabled)] = false;
