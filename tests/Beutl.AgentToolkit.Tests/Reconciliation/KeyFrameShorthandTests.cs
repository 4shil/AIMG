using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Documents;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

public sealed class KeyFrameShorthandTests
{
    [Test]
    public void Shorthand_tuples_expand_into_a_typed_keyframe_animation()
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(
                new JsonArray(0, 0, "CubicEaseOut"),
                new JsonArray(0.4, 100))),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);

        IKeyFrameAnimation animation = RequireOpacityAnimation(scene);
        var keyFrames = ((IKeyFrameAnimation)animation).KeyFrames;

        Assert.Multiple(() =>
        {
            Assert.That(animation.ValueType, Is.EqualTo(typeof(float)));
            Assert.That(keyFrames, Has.Count.EqualTo(2));
            Assert.That(keyFrames[0].KeyTime.Value, Is.EqualTo(MediaTime.Zero));
            Assert.That(keyFrames[0].Easing.Value, Is.TypeOf<CubicEaseOut>());
            Assert.That(keyFrames[1].KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.4)));
        });
    }

    [Test]
    public void Shorthand_objects_are_accepted_alongside_sibling_animation_properties()
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();

        JsonObject patch = OpacityPatch(element, new JsonArray(
            new JsonObject { ["t"] = 0, ["v"] = 0 },
            new JsonObject { ["t"] = "00:00:01", ["v"] = 100, ["easing"] = "BackEaseOut" }));
        patch["Elements"]![0]!["Objects"]![0]!["Animations"]!["Opacity"]!["UseGlobalClock"] = true;

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);

        var animation = (IKeyFrameAnimation)RequireOpacityAnimation(scene);

        Assert.Multiple(() =>
        {
            Assert.That(animation.UseGlobalClock.Value, Is.True);
            Assert.That(animation.KeyFrames, Has.Count.EqualTo(2));
            Assert.That(animation.KeyFrames[1].KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(1)));
            Assert.That(animation.KeyFrames[1].Easing.Value, Is.TypeOf<BackEaseOut>());
        });
    }

    [Test]
    public void Shorthand_expands_on_a_transform_nested_in_a_new_drawable()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> apply = session.CreateEditTools().ApplyEdit(
            patch: InsertElementWith(new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
                [nameof(RectShape.Transform)] = TranslateYShorthand()
            }),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        var rect = (RectShape)scene.Children.Single().Objects.Single();
        IKeyFrameAnimation animation = ((TranslateTransform)rect.Transform.Value!).Y.GetKeyFrameAnimation()!;
        Assert.Multiple(() =>
        {
            Assert.That(animation.KeyFrames, Has.Count.EqualTo(2));
            Assert.That(animation.KeyFrames[1].Easing.Value, Is.TypeOf<CubicEaseOut>());
            Assert.That(apply.Value!.AppliedChangeSet!.ToJsonString(), Does.Not.Contain(KeyFrameShorthand.PropertyName));
        });
    }

    [Test]
    public void Shorthand_expands_on_a_new_transform_given_to_an_existing_drawable()
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();
        var rect = (RectShape)element.Objects.Single();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                    ["Objects"] = new JsonArray(new JsonObject
                    {
                        [nameof(CoreObject.Id)] = rect.Id.Value.ToString(),
                        [nameof(RectShape.Transform)] = TranslateYShorthand()
                    })
                })
            },
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        Assert.That(scene.Children.Single().Objects.Single(), Is.SameAs(rect));
        Assert.That(((TranslateTransform)rect.Transform.Value!).Y.GetKeyFrameAnimation(), Is.Not.Null);
    }

    [Test]
    public void Shorthand_takes_the_value_type_of_a_nested_list_item()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        ToolResult<ApplyEditResponse> apply = session.CreateEditTools().ApplyEdit(
            patch: InsertElementWith(new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
                [nameof(RectShape.FilterEffect)] = new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(FilterEffectGroup)),
                    [nameof(FilterEffectGroup.Children)] = new JsonArray(new JsonObject
                    {
                        ["$type"] = IdentityHelper.WriteDiscriminator(typeof(ColorShift)),
                        ["Animations"] = new JsonObject
                        {
                            [nameof(ColorShift.RedOffset)] = new JsonObject
                            {
                                [KeyFrameShorthand.PropertyName] = new JsonArray(
                                    new JsonArray(0, "30, 0"),
                                    new JsonArray(0.4, "0, 0"))
                            }
                        }
                    })
                }
            }),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        var rect = (RectShape)scene.Children.Single().Objects.Single();
        var shift = (ColorShift)((FilterEffectGroup)rect.FilterEffect.Value!).Children.Single();
        IKeyFrameAnimation animation = shift.RedOffset.GetKeyFrameAnimation()!;
        Assert.Multiple(() =>
        {
            Assert.That(animation.ValueType, Is.EqualTo(typeof(PixelPoint)));
            Assert.That(animation.KeyFrames[0].Value, Is.EqualTo(new PixelPoint(30, 0)));
        });
    }

    [Test]
    public void Shorthand_expands_on_a_nested_object_written_without_a_type()
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);

        // Pen is sealed, so its nodes carry no $type and only the property holding it names the type.
        ToolResult<ApplyEditResponse> apply = session.CreateEditTools().ApplyEdit(
            patch: InsertElementWith(new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
                [nameof(RectShape.Pen)] = new JsonObject
                {
                    ["Animations"] = new JsonObject
                    {
                        [nameof(Pen.TrimEnd)] = new JsonObject
                        {
                            [KeyFrameShorthand.PropertyName] = new JsonArray(new JsonArray(0, 0), new JsonArray(0.5, 100))
                        }
                    }
                }
            }),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        var rect = (RectShape)scene.Children.Single().Objects.Single();
        Assert.That(rect.Pen.Value!.TrimEnd.GetKeyFrameAnimation()!.KeyFrames, Has.Count.EqualTo(2));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Out_of_range_values_on_a_nested_object_written_without_a_type_are_coerced(bool shorthand)
    {
        Scene scene = TestWorkspace.CreateScene();
        using var session = new AgentToolkitTestSession(scene);
        JsonObject animation = shorthand
            ? new JsonObject
            {
                [KeyFrameShorthand.PropertyName] = new JsonArray(new JsonArray(0, -25), new JsonArray(0.5, 4))
            }
            : new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(KeyFrameAnimation<float>)),
                [nameof(IKeyFrameAnimation.KeyFrames)] = new JsonArray(
                    CreateLongFormKeyFrame(0, -25),
                    CreateLongFormKeyFrame(0.5, 4))
            };

        ToolResult<ApplyEditResponse> apply = session.CreateEditTools().ApplyEdit(
            patch: InsertElementWith(new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(RectShape)),
                [nameof(RectShape.Pen)] = new JsonObject
                {
                    ["Animations"] = new JsonObject { [nameof(Pen.Thickness)] = animation }
                }
            }),
            schemaVersion: SchemaVersion.Current);

        Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
        var rect = (RectShape)scene.Children.Single().Objects.Single();
        Assert.Multiple(() =>
        {
            Assert.That(
                rect.Pen.Value!.Thickness.GetKeyFrameAnimation()!.KeyFrames.Select(keyFrame => keyFrame.Value),
                Is.EqualTo(new object[] { 0f, 4f }));
            Assert.That(apply.Value!.Validation!.Count(outcome => outcome.Status == ValidationStatus.Coerced), Is.EqualTo(1));
        });
    }

    [Test]
    public void An_unknown_easing_is_rejected_by_name_with_the_accepted_form()
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(new JsonArray(0, 0, "SwooshEaseOut"))),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.False);
            Assert.That(apply.Error!.Message, Does.Contain("SwooshEaseOut"));
            Assert.That(apply.Error.Hint, Does.Contain("no assembly prefix"));
        });
    }

    [Test]
    public void A_malformed_entry_is_rejected_with_its_index()
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(new JsonArray(0, 0), "nonsense")),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.False);
            Assert.That(apply.Error!.Message, Does.Contain("Keyframe 1"));
        });
    }

    [Test]
    public void Keyframes_do_not_inflate_createdIds()
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(
                new JsonArray(0, 0),
                new JsonArray(0.5, 50),
                new JsonArray(1.0, 100),
                new JsonArray(1.5, 0))),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            // Keyframes and their animation are not usable follow-up handles.
            Assert.That(apply.Value!.CreatedIds.Select(item => item.Path), Has.None.Contains("KeyFrames"));
            Assert.That(apply.Value.CreatedIds.Select(item => item.Path), Has.None.Contains("Animations"));
        });
    }

    [Test]
    public void Shorthand_replaces_an_existing_animation_rather_than_merging_into_it()
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();

        tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(new JsonArray(0, 0), new JsonArray(1.0, 100))),
            schemaVersion: SchemaVersion.Current);

        // A merge-patch over the existing animation retains its KeyFrames member next to $kf.
        // The expansion must win, or apply_edit reports success while keeping the old envelope.
        ToolResult<ApplyEditResponse> second = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(new JsonArray(0, 100), new JsonArray(0.5, 25))),
            schemaVersion: SchemaVersion.Current);

        var animation = (IKeyFrameAnimation)RequireOpacityAnimation(scene);
        IReadOnlyList<ChangeSetEntry> changes = second.Value!.Changes!;
        JsonArray appliedChangeSet = second.Value.AppliedChangeSet!;

        Assert.Multiple(() =>
        {
            Assert.That(second.IsSuccess, Is.True, second.Error?.Message);
            Assert.That(animation.KeyFrames, Has.Count.EqualTo(2));
            Assert.That(animation.KeyFrames[^1].KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(0.5)));
            Assert.That(changes.Select(change => change.Path), Has.Some.Contains("KeyFrames"));
            Assert.That(changes.Select(change => change.Path), Has.None.Contains(KeyFrameShorthand.PropertyName));
            Assert.That(appliedChangeSet.ToJsonString(), Does.Contain("KeyFrames"));
            Assert.That(appliedChangeSet.ToJsonString(), Does.Not.Contain(KeyFrameShorthand.PropertyName));
        });
    }

    [TestCase(1e20)]
    [TestCase(double.NaN)]
    public void An_unrepresentable_time_is_rejected_rather_than_thrown(double seconds)
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(new JsonArray(seconds, 0))),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.False);
            Assert.That(apply.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(apply.Error.Message, Does.Contain("Keyframe 0"));
        });
    }

    [Test]
    public void Maximum_timespan_string_is_preserved_without_double_rounding()
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(
                new JsonArray(TimeSpan.MaxValue.ToString("c", CultureInfo.InvariantCulture), 100))),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(
                ((IKeyFrameAnimation)RequireOpacityAnimation(scene)).KeyFrames.Single().KeyTime.Value,
                Is.EqualTo(MediaTime.MaxValue));
        });
    }

    [Test]
    public void Maximum_numeric_time_is_preserved_without_overflow()
    {
        (EditTools tools, Scene scene, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(
                new JsonArray(TimeSpan.MaxValue.TotalSeconds, 100))),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.True, apply.Error?.Message);
            Assert.That(
                ((IKeyFrameAnimation)RequireOpacityAnimation(scene)).KeyFrames.Single().KeyTime.Value,
                Is.EqualTo(MediaTime.MaxValue));
        });
    }

    [Test]
    public void A_non_string_easing_is_rejected_with_the_keyframe_index()
    {
        (EditTools tools, _, Element element) = CreateSceneWithRect();

        ToolResult<ApplyEditResponse> apply = tools.ApplyEdit(
            patch: OpacityPatch(element, new JsonArray(new JsonArray(0, 0), new JsonArray(1, 100, 3))),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(apply.IsSuccess, Is.False);
            Assert.That(apply.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(apply.Error.Message, Does.Contain("Keyframe 1"));
            Assert.That(apply.Error.Hint, Does.Contain("bare type name"));
        });
    }

    [Test]
