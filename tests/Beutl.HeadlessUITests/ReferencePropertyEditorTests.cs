using Avalonia.Controls;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using Beutl.Api.Services;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Language;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using static Beutl.HeadlessUITests.PropertyEditorTestHost;

namespace Beutl.HeadlessUITests;

[TestFixture]
public class ReferencePropertyEditorTests
{
    private static readonly Type[] s_owners = [typeof(DrawablePresenter), typeof(DrawableTimeController),
        typeof(FilterEffectPresenter), typeof(TransformPresenter), typeof(BrushPresenter), typeof(SceneDrawable), typeof(SceneSound)];

    private static readonly Type[] s_nonSceneOwners = s_owners.Where(type => type != typeof(SceneDrawable) && type != typeof(SceneSound)).ToArray();

    public static IEnumerable<TestCaseData> PropertiesAndSurfaces()
        => s_owners.SelectMany(type => Enum.GetValues<EditorSurface>().Select(surface => new TestCaseData(type, surface)));

    [AvaloniaTest]
    [TestCaseSource(nameof(PropertiesAndSurfaces))]
    public void EveryDeclaredReferenceHasAnEditableTargetPicker(Type ownerType, EditorSurface surface)
    {
        using var fixture = new Fixture(ownerType, surface);
        fixture.Show();
        fixture.Reference.SetTarget(fixture.Target);
        HeadlessTestHelpers.Render();

        ReferenceEditor picker = fixture.Window.GetVisualDescendants().OfType<ReferenceEditor>().Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Control, Is.TypeOf<ReferencePropertyEditor>().Or.TypeOf<ListItemEditorHost>());
            Assert.That(picker.IsEffectivelyEnabled, Is.True);
            Assert.That(picker.TargetName, Is.EqualTo(fixture.Target.Name.Value));
            Assert.That(fixture.Reference.GetAvailableTargets().Select(t => t.Object), Does.Contain(fixture.Target).And.Not.Contain(fixture.Owner));
            Assert.That(fixture.Reference.GetAvailableTargets().All(t => fixture.Property.ValueType.IsInstanceOfType(t.Object)), Is.True);
        }
    }

    [AvaloniaTest]
    [TestCaseSource(nameof(s_owners))]
    public void SelectingAndClearingTargetsCanBeUndoneAndRedone(Type ownerType)
    {
        using var fixture = new Fixture(ownerType);

        fixture.Reference.SetTarget(fixture.Target);
        Assert.That(((IReferenceExpression)fixture.Property.Expression!).ObjectId, Is.EqualTo(fixture.Target.Id.Value));
        Assert.That(fixture.Property.Value, Is.Null);
        Assert.That(fixture.History.History.UndoCount, Is.EqualTo(1));
        fixture.Reference.SetTarget(null);
        Assert.That(fixture.Property.Expression, Is.Null);
        Assert.That(fixture.Reference.CurrentTargetName.Value, Is.EqualTo(MessageStrings.PropertyUnset));

        Assert.That(fixture.History.History.Undo(), Is.True);
        Assert.That(fixture.Reference.CurrentTargetName.Value, Is.EqualTo(fixture.Target.Name.Value));
        Assert.That(fixture.History.History.Undo(), Is.True);
        Assert.That(fixture.Property.Expression, Is.Null);
        Assert.That(fixture.History.History.Redo(), Is.True);
        Assert.That(fixture.Reference.CurrentTargetName.Value, Is.EqualTo(fixture.Target.Name.Value));
    }

    [AvaloniaTest]
    [TestCase(typeof(DrawablePresenter))]
    [TestCase(typeof(SceneDrawable))]
    public void RetargetingAndRenamingUpdateTheLabelWithoutMovingThePlayhead(Type ownerType)
    {
        using var fixture = new Fixture(ownerType);
        fixture.Reference.SetTarget(fixture.Target);
        CoreObject replacement;
        if (fixture.Target is Scene)
        {
            var scene = new Scene { Name = { Value = "Second scene" } };
            fixture.Project.Items.Add(scene);
            replacement = scene;
        }
        else
        {
            var shape = new RectShape { Name = { Value = "Second rectangle" } };
            fixture.Element.Objects.Add(shape);
            replacement = shape;
        }

        fixture.Reference.SetTarget(replacement);
        Assert.That(fixture.Reference.CurrentTargetName.Value, Is.EqualTo(replacement.Name.Value));
        replacement.Name.Value = "Renamed target";
        Assert.That(fixture.Reference.CurrentTargetName.Value, Is.EqualTo("Renamed target"));
        fixture.RemoveTarget();
        fixture.Target.Name.Value = "Removed old target";
        Assert.That(fixture.Reference.CurrentTargetName.Value, Is.EqualTo("Renamed target"));
        fixture.Reference.SetTarget(new EngineObject());
        Assert.That(((IReferenceExpression)fixture.Property.Expression!).ObjectId, Is.EqualTo(replacement.Id.Value));
    }

    [AvaloniaTest]
    [TestCaseSource(nameof(s_owners))]
    public void RemovingTheTargetUpdatesTheLabelWithoutMovingThePlayhead(Type ownerType)
    {
        using var fixture = new Fixture(ownerType);
        fixture.Show();
        fixture.Reference.SetTarget(fixture.Target);
        HeadlessTestHelpers.Render();
        ReferenceEditor picker = fixture.Window.GetVisualDescendants().OfType<ReferenceEditor>().Single();
        Assert.That(picker.TargetName, Is.EqualTo(fixture.Target.Name.Value));

        fixture.RemoveTarget();
        HeadlessTestHelpers.Render();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Reference.CurrentTargetName.Value, Is.EqualTo(MessageStrings.PropertyUnset));
            Assert.That(picker.TargetName, Is.EqualTo(MessageStrings.PropertyUnset));
            Assert.That(((IReferenceExpression)fixture.Property.Expression!).ObjectId, Is.EqualTo(fixture.Target.Id.Value));
        }
    }

    [AvaloniaTest]
    public void UndoingTargetRemovalRestoresTheLabelWithoutMovingThePlayhead()
    {
        using var fixture = new Fixture(typeof(DrawablePresenter));
        fixture.Reference.SetTarget(fixture.Target);
        fixture.RemoveTarget();
        fixture.History.History.Commit("Remove target");
        Assert.That(fixture.Reference.CurrentTargetName.Value, Is.EqualTo(MessageStrings.PropertyUnset));
        fixture.Target.Name.Value = "Renamed while removed";
        Assert.That(fixture.Reference.CurrentTargetName.Value, Is.EqualTo(MessageStrings.PropertyUnset));

        Assert.That(fixture.History.History.Undo(), Is.True);
        Assert.That(fixture.Reference.CurrentTargetName.Value, Is.EqualTo(fixture.Target.Name.Value));
        Assert.That(fixture.History.History.Redo(), Is.True);
        Assert.That(fixture.Reference.CurrentTargetName.Value, Is.EqualTo(MessageStrings.PropertyUnset));
    }

    [AvaloniaTest]
    [TestCaseSource(nameof(s_owners))]
    public void UndoingTargetRemovalAfterMovingThePlayheadRestoresTheLabel(Type ownerType)
    {
        using var fixture = new Fixture(ownerType);
        fixture.Show();
        fixture.Reference.SetTarget(fixture.Target);
        HeadlessTestHelpers.Render();
        ReferenceEditor picker = fixture.Window.GetVisualDescendants().OfType<ReferenceEditor>().Single();
        Assert.That(picker.TargetName, Is.EqualTo(fixture.Target.Name.Value));

        fixture.RemoveTarget();
        fixture.History.History.Commit("Remove target");
        fixture.Clock.Seek(MediaTime.FromSeconds(1));
        HeadlessTestHelpers.Render();
        Assert.That(picker.TargetName, Is.EqualTo(MessageStrings.PropertyUnset));

        Assert.That(fixture.History.History.Undo(), Is.True);
        HeadlessTestHelpers.Render();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(((IExpression<CoreObject?>)fixture.Property.Expression!).Evaluate(
                new ExpressionContext(fixture.Clock.CurrentTime.Value, fixture.Property, new PropertyLookup(fixture.Project))),
                Is.SameAs(fixture.Target));
            Assert.That(fixture.Reference.CurrentTargetName.Value, Is.EqualTo(fixture.Target.Name.Value));
            Assert.That(picker.TargetName, Is.EqualTo(fixture.Target.Name.Value));
            Assert.That(fixture.Clock.CurrentTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
        }
    }

    [AvaloniaTest]
    public void RemovingTheTargetsElementUpdatesTheLabelWithoutMovingThePlayhead()
    {
        using var fixture = new Fixture(typeof(BrushPresenter));
        var scene = (Scene)fixture.Element.HierarchicalParent!;
        var targetElement = new Element();
        var shape = fixture.Element.Objects.OfType<RectShape>().Single();
        fixture.Element.Objects.Remove(shape);
        targetElement.Objects.Add(shape);
        scene.Children.Add(targetElement);
        fixture.Reference.SetTarget(fixture.Target);
        Assert.That(fixture.Reference.CurrentTargetName.Value, Is.EqualTo(fixture.Target.Name.Value));

        scene.Children.Remove(targetElement);

        Assert.That(fixture.Reference.CurrentTargetName.Value, Is.EqualTo(MessageStrings.PropertyUnset));
    }

    [AvaloniaTest]
    public void PickingATargetClearsTheStoredValueAndUndoRestoresIt()
    {
        using var fixture = new Fixture(typeof(DrawablePresenter));
        fixture.Property.Value = fixture.Target;
        fixture.History.History.Commit("Stored target");

        fixture.Reference.SetTarget(fixture.Target);
        Assert.That(fixture.Property.Value, Is.Null);
        Assert.That(fixture.Property.Expression, Is.InstanceOf<IReferenceExpression>());
        fixture.History.History.Undo();
        Assert.That(fixture.Property.Value, Is.SameAs(fixture.Target));
        Assert.That(fixture.Property.Expression, Is.Null);
    }

    // A scene that shows itself draws one copy of itself, so its own scene is a target like any other.
    [AvaloniaTest]
    [TestCase(typeof(SceneDrawable))]
    [TestCase(typeof(SceneSound))]
    public void TheContainingSceneCanBePickedAndAssigned(Type ownerType)
    {
        using var fixture = new Fixture(ownerType);
        var scene = (Scene)fixture.Element.HierarchicalParent!;
        fixture.Property.Value = fixture.Target;
        fixture.History.History.Commit("Stored target");

        fixture.Reference.SetTarget(scene);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Reference.GetAvailableTargets().Select(t => t.Object), Does.Contain(scene));
            Assert.That(fixture.Property.Value, Is.Null);
            Assert.That(((IReferenceExpression)fixture.Property.Expression!).ObjectId, Is.EqualTo(scene.Id.Value));
            Assert.That(fixture.History.History.UndoCount, Is.EqualTo(2));
        }
    }

    // Scenes that show each other draw one copy of each, as a scene that shows itself does.
    [AvaloniaTest]
    [TestCase(typeof(SceneDrawable), false, false)]
    [TestCase(typeof(SceneSound), false, false)]
    [TestCase(typeof(SceneDrawable), true, false)]
    [TestCase(typeof(SceneSound), true, false)]
    [TestCase(typeof(SceneDrawable), false, true)]
    [TestCase(typeof(SceneSound), false, true)]
    [TestCase(typeof(SceneDrawable), true, true)]
    [TestCase(typeof(SceneSound), true, true)]
    public void ScenesReachingTheContainingSceneCanBePickedAndAssigned(Type ownerType, bool indirect, bool storedValue)
    {
        using var fixture = new Fixture(ownerType);
        var scene = (Scene)fixture.Element.HierarchicalParent!;
        var reaching = new Scene { Name = { Value = "Shows the containing scene" } };
        fixture.Project.Items.Add(reaching);
        Scene next = scene;
        if (indirect)
        {
            next = new Scene();
            fixture.Project.Items.Add(next);
            var sound = new SceneSound();
            sound.ReferencedScene.Expression = new ReferenceExpression<Scene?>(scene.Id.Value);
            next.Children.Add(new Element { Objects = { new Beutl.Audio.SoundGroup { Children = { sound } } } });
        }

        AddSceneReference(reaching, next, ownerType, storedValue);
        fixture.Reference.SetTarget(fixture.Target);
        int undoCount = fixture.History.History.UndoCount;

        fixture.Reference.SetTarget(reaching);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(fixture.Reference.GetAvailableTargets().Select(t => t.Object),
                Does.Contain(fixture.Target).And.Contain(reaching).And.Contain(scene));
            Assert.That(((IReferenceExpression)fixture.Property.Expression!).ObjectId, Is.EqualTo(reaching.Id.Value));
            Assert.That(fixture.History.History.UndoCount, Is.EqualTo(undoCount + 1));
        }
    }

    [AvaloniaTest]
    [TestCase(typeof(SceneDrawable))]
    [TestCase(typeof(SceneSound))]
    public void SharedSceneReferencesRemainSelectableAndUnrelatedCyclesTerminate(Type ownerType)
    {
        using var fixture = new Fixture(ownerType);
        var target = (Scene)fixture.Target;
        var shared = new Scene();
        var other = new Scene();
        fixture.Project.Items.AddRange([shared, other]);
        AddSceneReference(target, shared, typeof(SceneDrawable));
        AddSceneReference(target, other, typeof(SceneSound));
        AddSceneReference(other, shared, typeof(SceneDrawable));

        fixture.Reference.SetTarget(target);
        Assert.That(((IReferenceExpression)fixture.Property.Expression!).ObjectId, Is.EqualTo(target.Id.Value));
        Assert.That(fixture.Reference.GetAvailableTargets().Select(t => t.Object), Does.Contain(target));

        AddSceneReference(shared, other, typeof(SceneSound));
        Assert.That(fixture.Reference.GetAvailableTargets().Select(t => t.Object), Does.Contain(target));
        fixture.Reference.SetTarget(null);
        Assert.That(fixture.Property.Expression, Is.Null);
    }

    [AvaloniaTest]
    [TestCase(typeof(SceneDrawable))]
    [TestCase(typeof(SceneSound))]
    public async Task ASceneBecomingRecursiveWhileThePickerIsOpenIsStillAssigned(Type ownerType)
    {
        using var fixture = new Fixture(ownerType);
        fixture.Show();
        ReferenceEditor editor = fixture.Window.GetVisualDescendants().OfType<ReferenceEditor>().Single();
        editor.RaiseEvent(new RoutedEventArgs(ReferenceEditor.SelectTargetRequestedEvent));
        HeadlessTestHelpers.Render();
        LibraryItemPickerFlyoutPresenter picker = fixture.Window.GetVisualDescendants().OfType<LibraryItemPickerFlyoutPresenter>().Single();
        picker.SelectedItem = picker.ReferenceItems!.Single(item => ((TargetObjectInfo)item.UserData).Object == fixture.Target);
        AddSceneReference((Scene)fixture.Target, (Scene)fixture.Element.HierarchicalParent!, ownerType);
        fixture.History.History.Commit("Add scene reference");
        int undoCount = fixture.History.History.UndoCount;

        HeadlessTestHelpers.Click(picker.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AcceptButton"));
        await Task.Yield();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(((IReferenceExpression?)fixture.Property.Expression)?.ObjectId, Is.EqualTo(fixture.Target.Id.Value));
            Assert.That(fixture.History.History.UndoCount, Is.EqualTo(undoCount + 1));
        }
    }

    // A drawable that shows the presenter's own scene draws one copy of the scene, so the presenter can show it.
    [AvaloniaTest]
    public void NonSceneTargetsThatShowTheContainingSceneCanBePickedAndAssigned()
    {
        using var fixture = new Fixture(typeof(DrawablePresenter));
        var scene = (Scene)fixture.Element.HierarchicalParent!;
        var showsScene = new SceneDrawable { Name = { Value = "Shows the containing scene" } };
        showsScene.ReferencedScene.Expression = new ReferenceExpression<Scene?>(scene.Id.Value);
        fixture.Element.Objects.Add(showsScene);

        fixture.Reference.SetTarget(showsScene);

