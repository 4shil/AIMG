using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio.Effects;
using Beutl.Composition;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shaders;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Graphics3D.Textures;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using SkiaSharp;
using MergePatchApplier = Beutl.AgentToolkit.MergePatch.MergePatch;

namespace Beutl.AgentToolkit.Tests.Schema;

public sealed class SchemaGenerationTests
{
    private Beutl.Services.LibraryService _library = null!;

    [SetUp]
    public void SetUpLibrary() => _library = TypeRegistration.CreateLibraryService();

    [TearDown]
    public void DisposeLibrary() => _library.Dispose();

    [Test]
    public void Schema_generators_read_only_their_own_library()
    {
        using var other = TypeRegistration.CreateLibraryService();
        _library.Register<FakeExtensionDrawable>("Fake.Extension.Drawable", "Fake Extension");

        Assert.Multiple(() =>
        {
            Assert.That(new SchemaGenerator(_library).Generate(typeFilter: nameof(FakeExtensionDrawable)).Types, Has.Count.EqualTo(1));
            Assert.That(new SchemaGenerator(other).Generate(typeFilter: nameof(FakeExtensionDrawable)).Types, Is.Empty);
        });
    }

    [Test]
    public void Spring_easing_schema_documents_its_parameters()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(typeFilter: nameof(SpringEasing));
        TypeDescriptor spring = schema.Types.Single(type => type.Type == typeof(SpringEasing).FullName);

        // Easings are not engine objects, so the schema carries no property list for them (a spline's
        // control points are likewise absent); the parameterized object form is documented in the description.
        Assert.Multiple(() =>
        {
            Assert.That(spring.Category, Is.EqualTo(KnownLibraryItemFormats.Easing));
            Assert.That(spring.Properties, Is.Empty);
            Assert.That(spring.Description,
                Does.Contain("\"Mass\"")
                .And.Contain("\"Stiffness\"")
                .And.Contain("\"Damping\"")
                .And.Contain("\"InitialVelocity\"")
                .And.Contain("$type"));
        });
    }

    // #2885 step 3: a time property names Beutl.MediaTime, and its default still writes as TimeSpan text.
    [Test]
    public void A_time_property_names_MediaTime_and_writes_its_default_as_text()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(typeFilter: nameof(SourceVideo));
        PropertyDescriptor offset = schema.Types.Single(type => type.Type == typeof(SourceVideo).FullName)
            .Properties.Single(property => property.Name == nameof(SourceVideo.OffsetPosition));

        Assert.Multiple(() =>
        {
            Assert.That(offset.ValueType, Is.EqualTo(typeof(MediaTime).FullName));
            Assert.That(System.Text.Json.JsonSerializer.Serialize(offset.Default), Is.EqualTo("\"00:00:00\""));
        });
    }

    [Test]
    public void A_property_declared_as_a_base_class_names_the_types_that_fit()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(typeFilter: nameof(Scene3D), includeExamples: false);
        IReadOnlyList<PropertyDescriptor> properties = schema.Types.Single().Properties;
        IReadOnlyList<string>? Fits(string name) => properties.Single(property => property.Name == name).ConcreteTypes;

        Assert.Multiple(() =>
        {
            Assert.That(Fits(nameof(Scene3D.Objects)), Does.Contain("Cube3D"));
            Assert.That(Fits(nameof(Scene3D.Lights)), Does.Contain("PointLight3D"));
            Assert.That(Fits(nameof(Scene3D.Camera)), Does.Contain("PerspectiveCamera"));
            Assert.That(Fits(nameof(Scene3D.Skybox)), Is.EquivalentTo(new[]
            {
                nameof(CubemapSkybox), nameof(EquirectangularSkybox), nameof(ProceduralSkybox)
            }));
            Assert.That(Fits(nameof(Scene3D.AmbientIntensity)), Is.Null, "not a base class");
            Assert.That(Fits(nameof(Drawable.FilterEffect)), Is.Null, "too many to repeat on every drawable");
        });
    }

    [Test]
    public void Schema_exposes_every_builtin_3d_type_a_document_can_create()
    {
        // Reflect over the engine to check that every authorable 3D type is registered.
        Type[] bases =
        [
            typeof(Object3D),
            typeof(Beutl.Graphics3D.Camera.Camera3D),
            typeof(Beutl.Graphics3D.Lighting.Light3D),
            typeof(Beutl.Graphics3D.Materials.Material3D),
            typeof(Skybox3D),
            typeof(TextureSource),
        ];
        string[] builtinTypes = typeof(Object3D).Assembly
            .GetExportedTypes()
            .Where(type => !type.IsAbstract
                           && bases.Any(type.IsSubclassOf)
                           // Only a loaded Model3D makes these.
                           && type != typeof(Beutl.Graphics3D.Models.MeshObject3D)
                           && !typeof(IFallback).IsAssignableFrom(type))
            .Select(type => type.FullName!)
            .ToArray();

        string[] listedTypes = new SchemaGenerator(_library)
            .Generate(includeProperties: false, includeExamples: false)
            .Types.Select(type => type.Type)
            .ToArray();

        Assert.That(listedTypes, Is.SupersetOf(builtinTypes));
    }

    [Test]
    public void A_visualizer_shape_property_names_every_builtin_shape()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(
            typeFilter: $"{nameof(AudioSpectrumDrawable)},{nameof(AudioWaveformDrawable)}",
            includeExamples: false);

        static string[] Builtin<TShape>() =>
        [
            .. typeof(TShape).Assembly.GetExportedTypes()
                .Where(type => !type.IsAbstract
                               && type.IsSubclassOf(typeof(TShape))
                               && !typeof(IFallback).IsAssignableFrom(type))
                .Select(type => type.Name)
        ];

        IReadOnlyList<string>? Fits<TDrawable>() => schema.Types.Single(type => type.Type == typeof(TDrawable).FullName)
            .Properties.Single(property => property.Name == nameof(AudioSpectrumDrawable.Shape)).ConcreteTypes;

        Assert.Multiple(() =>
        {
            Assert.That(Builtin<SpectrumShape>(), Is.Not.Empty);
            Assert.That(Fits<AudioSpectrumDrawable>(), Is.EquivalentTo(Builtin<SpectrumShape>()));
            Assert.That(Builtin<WaveformShape>(), Is.Not.Empty);
            Assert.That(Fits<AudioWaveformDrawable>(), Is.EquivalentTo(Builtin<WaveformShape>()));
        });
    }

    [Test]
    public void An_element_is_described_with_the_names_its_enum_fields_take()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(typeFilter: nameof(Element), includeExamples: false);
        TypeDescriptor element = schema.Types.Single();
        FieldDescriptor Field(string name) => element.BaseFields.Single(field => field.Name == name);

        Assert.Multiple(() =>
        {
            Assert.That(element.Discriminator, Is.EqualTo(IdentityHelper.WriteDiscriminator(typeof(Element))));
            Assert.That(Field(nameof(Element.MatteMode)).EnumValues, Is.EqualTo(Enum.GetNames<MatteMode>()));
            Assert.That(Field(nameof(Element.MatteSourceKind)).EnumValues, Is.EqualTo(Enum.GetNames<MatteSourceKind>()));
            Assert.That(Field(nameof(Element.IsVisibleInOutput)).ValueType, Is.EqualTo(typeof(bool).FullName));
            Assert.That(Field(nameof(Element.Start)).EnumValues, Is.Null);
        });
    }

    [Test]
    public void A_vector_default_is_written_the_way_documents_write_it()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(typeFilter: "Cube3D", includeExamples: false);
        PropertyDescriptor position = schema.Types.Single().Properties.Single(property => property.Name == "Position");

        Assert.That(position.Default, Is.EqualTo("0,0,0"));
    }

    [Test]
    public void DiagonalClipping_ExposesSignedWidthAndAnimatedParametersWithoutMode()
    {
        var generator = new SchemaGenerator(_library);
        CapabilitySchema schema = generator.Generate(typeFilter: nameof(DiagonalClipping));
        TypeDescriptor descriptor = schema.Types.Single(type => type.Type == typeof(DiagonalClipping).FullName);
        PropertyDescriptor width = descriptor.Properties.Single(property => property.Name == nameof(DiagonalClipping.Width));

        Assert.Multiple(() =>
        {
            Assert.That(generator.ListEffects().Select(effect => effect.Name), Does.Contain(nameof(DiagonalClipping)));
            Assert.That(descriptor.Properties.Select(property => property.Name), Does.Not.Contain("Mode"));
            Assert.That(width.Default, Is.EqualTo(0f));
            Assert.That(width.Range is null || width.Range.Minimum < 0, Is.True, "negative widths must be supported");
            foreach (string property in new[] { nameof(DiagonalClipping.Angle), nameof(DiagonalClipping.Position), nameof(DiagonalClipping.Width) })
            {
                Assert.That(descriptor.Properties.Single(value => value.Name == property).Animatable, Is.True, property);
            }
        });
    }

    [Test]
    public void PolarCoordinates_ListsBothDirectionsAndAnAnimatedPercentage()
    {
        var generator = new SchemaGenerator(_library);
        EffectSummary effect = generator.ListEffects(intent: "polar").Single(effect => effect.Name == nameof(PolarCoordinates));
        CapabilitySchema schema = generator.Generate(typeFilter: nameof(PolarCoordinates));
        TypeDescriptor descriptor = schema.Types.Single(type => type.Type == typeof(PolarCoordinates).FullName);
        PropertyDescriptor direction = descriptor.Properties.Single(property => property.Name == nameof(PolarCoordinates.Direction));
        PropertyDescriptor amount = descriptor.Properties.Single(property => property.Name == nameof(PolarCoordinates.Amount));
        PropertyDescriptor innerRadius = descriptor.Properties.Single(property => property.Name == nameof(PolarCoordinates.InnerRadius));
        PropertyDescriptor scale = descriptor.Properties.Single(property => property.Name == nameof(PolarCoordinates.Scale));
        PropertyDescriptor angle = descriptor.Properties.Single(property => property.Name == nameof(PolarCoordinates.Angle));
        PropertyDescriptor swirl = descriptor.Properties.Single(property => property.Name == nameof(PolarCoordinates.Swirl));
        PropertyDescriptor sweepAngle = descriptor.Properties.Single(property => property.Name == nameof(PolarCoordinates.SweepAngle));
        PropertyDescriptor center = descriptor.Properties.Single(property => property.Name == nameof(PolarCoordinates.Center));
        PropertyDescriptor invertRadius = descriptor.Properties.Single(property => property.Name == nameof(PolarCoordinates.InvertRadius));
        PropertyDescriptor reverseAngle = descriptor.Properties.Single(property => property.Name == nameof(PolarCoordinates.ReverseAngle));
        PropertyDescriptor repeat = descriptor.Properties.Single(property => property.Name == nameof(PolarCoordinates.Repeat));
        PropertyDescriptor mirror = descriptor.Properties.Single(property => property.Name == nameof(PolarCoordinates.Mirror));
        PropertyDescriptor edgeMode = descriptor.Properties.Single(property => property.Name == nameof(PolarCoordinates.EdgeMode));
        PropertyDescriptor clipToBounds = descriptor.Properties.Single(property => property.Name == nameof(PolarCoordinates.ClipToBounds));

        Assert.Multiple(() =>
        {
            Assert.That(effect.IntentTags, Does.Contain("warp"));
            Assert.That(effect.IntentTags, Does.Contain("swirl"));
            Assert.That(effect.PropertyNames, Is.EquivalentTo(new[]
            {
                nameof(PolarCoordinates.Direction),
                nameof(PolarCoordinates.Amount),
                nameof(PolarCoordinates.InnerRadius),
                nameof(PolarCoordinates.Scale),
                nameof(PolarCoordinates.Angle),
                nameof(PolarCoordinates.Swirl),
                nameof(PolarCoordinates.SweepAngle),
                nameof(PolarCoordinates.Center),
                nameof(PolarCoordinates.InvertRadius),
                nameof(PolarCoordinates.ReverseAngle),
                nameof(PolarCoordinates.Repeat),
                nameof(PolarCoordinates.Mirror),
                nameof(PolarCoordinates.EdgeMode),
                nameof(PolarCoordinates.ClipToBounds),
            }));
            Assert.That(effect.Notes, Does.Contain("Amount is a percentage; 0 is identity."));
            Assert.That(direction.EnumValues, Is.EqualTo(Enum.GetNames<PolarCoordinatesDirection>()));
            Assert.That(direction.Default, Is.EqualTo(PolarCoordinatesDirection.RectangularToPolar));
            Assert.That(amount.Default, Is.EqualTo(100f));
            Assert.That(amount.Range, Is.EqualTo(new RangeDescriptor(0, 100)));
            Assert.That(amount.Animatable, Is.True);
            Assert.That(amount.Unit, Is.EqualTo("percent"));
            Assert.That(innerRadius.Default, Is.EqualTo(0f));
            Assert.That(innerRadius.Animatable, Is.True);
            Assert.That(innerRadius.Unit, Is.Null);
            Assert.That(scale.Default, Is.EqualTo(100f));
            Assert.That(scale.Animatable, Is.True);
            Assert.That(scale.Unit, Is.EqualTo("percent"));
            Assert.That(angle.Default, Is.EqualTo(0f));
            Assert.That(angle.Range, Is.Null);
            Assert.That(angle.Animatable, Is.True);
            Assert.That(angle.Unit, Is.EqualTo("degrees"));
            Assert.That(swirl.Default, Is.EqualTo(0f));
            Assert.That(swirl.Range, Is.Null);
            Assert.That(swirl.Animatable, Is.True);
            Assert.That(swirl.Unit, Is.EqualTo("degrees"));
            Assert.That(sweepAngle.Default, Is.EqualTo(360f));
            Assert.That(sweepAngle.Range, Is.EqualTo(new RangeDescriptor(0, 360)));
            Assert.That(sweepAngle.Animatable, Is.True);
            Assert.That(sweepAngle.Unit, Is.EqualTo("degrees"));
            Assert.That(center.Default, Is.EqualTo(RelativePoint.Center));
            Assert.That(center.Animatable, Is.True);
            Assert.That(invertRadius.Default, Is.EqualTo(false));
            Assert.That(invertRadius.Animatable, Is.True);
            Assert.That(reverseAngle.Default, Is.EqualTo(false));
            Assert.That(reverseAngle.Animatable, Is.True);
            Assert.That(repeat.Default, Is.EqualTo(1f));
            Assert.That(repeat.Animatable, Is.True);
            Assert.That(mirror.Default, Is.EqualTo(false));
            Assert.That(mirror.Animatable, Is.True);
            Assert.That(edgeMode.EnumValues, Is.EqualTo(Enum.GetNames<PolarCoordinatesEdgeMode>()));
            Assert.That(edgeMode.Default, Is.EqualTo(PolarCoordinatesEdgeMode.Transparent));
            Assert.That(clipToBounds.Default, Is.EqualTo(false));
            Assert.That(clipToBounds.Animatable, Is.True);
        });
    }

    [Test]
    public void Vignette_IsListedWithItsFiveAnimatedProperties()
    {
        var generator = new SchemaGenerator(_library);
        CapabilitySchema schema = generator.Generate(typeFilter: nameof(Vignette));
        TypeDescriptor descriptor = schema.Types.Single(type => type.Type == typeof(Vignette).FullName);
        PropertyDescriptor amount = descriptor.Properties.Single(property => property.Name == nameof(Vignette.Amount));
        EffectSummary summary = generator.ListEffects().Single(effect => effect.Name == nameof(Vignette));
        string[] properties =
        [
            nameof(Vignette.Amount), nameof(Vignette.Midpoint), nameof(Vignette.Roundness),
            nameof(Vignette.Feather), nameof(Vignette.Center),
        ];

        Assert.Multiple(() =>
        {
            Assert.That(summary.PropertyNames, Is.EquivalentTo(properties));
            Assert.That(summary.IntentTags, Is.SupersetOf(new[] { "vignette", "darken", "edges", "grading" }));
            Assert.That(summary.Notes, Has.Some.Contains("Negative values lighten the edges"));
            Assert.That(descriptor.Properties.Select(property => property.Name), Is.EquivalentTo(properties));
            Assert.That(amount.Default, Is.EqualTo(50f));
            Assert.That(amount.Range, Is.EqualTo(new RangeDescriptor(-100, 100)));
            foreach (PropertyDescriptor property in descriptor.Properties)
            {
                Assert.That(property.Animatable, Is.True, property.Name);
                Assert.That(property.SupportsExpression, Is.True, property.Name);
            }
        });
    }

    [Test]
    public void FadeEffect_IsDiscoveredWithItsFadesAndCurve()
    {
        CapabilitySchema schema = new SchemaGenerator(_library).Generate(typeFilter: nameof(FadeEffect));
        TypeDescriptor descriptor = schema.Types.Single(type => type.Type == typeof(FadeEffect).FullName);
        PropertyDescriptor Property(string name) => descriptor.Properties.Single(property => property.Name == name);

        Assert.Multiple(() =>
        {
            Assert.That(descriptor.Category, Is.EqualTo(KnownLibraryItemFormats.AudioEffect));
            Assert.That(descriptor.Properties.Select(property => property.Name), Is.EquivalentTo(new[]
            {
                nameof(FadeEffect.FadeIn), nameof(FadeEffect.FadeOut), nameof(FadeEffect.Curve),
            }));
            Assert.That(Property(nameof(FadeEffect.FadeIn)).ValueType, Is.EqualTo(typeof(MediaTime).FullName));
            Assert.That(Property(nameof(FadeEffect.FadeIn)).Default, Is.EqualTo("00:00:00"));
            Assert.That(Property(nameof(FadeEffect.FadeOut)).ValueType, Is.EqualTo(typeof(MediaTime).FullName));
            Assert.That(Property(nameof(FadeEffect.FadeOut)).Default, Is.EqualTo("00:00:00"));
            Assert.That(Property(nameof(FadeEffect.Curve)).ValueType, Is.EqualTo(typeof(FadeCurve).FullName));
            Assert.That(Property(nameof(FadeEffect.Curve)).Default, Is.EqualTo(FadeCurve.Linear));
            Assert.That(Property(nameof(FadeEffect.Curve)).EnumValues, Is.EqualTo(Enum.GetNames<FadeCurve>()));
            Assert.That(descriptor.Properties, Has.All.Matches<PropertyDescriptor>(property => property.SupportsExpression));
        });
    }

    [Test]
    public void LensChromaticAberration_IsListedWithItsAnimatedProperties()
    {
        var generator = new SchemaGenerator(_library);
        CapabilitySchema schema = generator.Generate(typeFilter: nameof(LensChromaticAberration));
        TypeDescriptor descriptor = schema.Types.Single(type => type.Type == typeof(LensChromaticAberration).FullName);
        PropertyDescriptor amount = descriptor.Properties.Single(property => property.Name == nameof(LensChromaticAberration.Amount));
        PropertyDescriptor center = descriptor.Properties.Single(property => property.Name == nameof(LensChromaticAberration.Center));
        PropertyDescriptor repeatEdgePixels = descriptor.Properties.Single(
            property => property.Name == nameof(LensChromaticAberration.RepeatEdgePixels));
        EffectSummary summary = generator.ListEffects(intent: "lens").Single(effect => effect.Name == nameof(LensChromaticAberration));
        string[] properties =
        [
            nameof(LensChromaticAberration.Amount),
            nameof(LensChromaticAberration.Center),
            nameof(LensChromaticAberration.RepeatEdgePixels),
        ];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.PropertyNames, Is.EquivalentTo(properties));
            Assert.That(summary.IntentTags, Is.SupersetOf(new[] { "chromatic", "aberration", "lens", "stylize" }));
            Assert.That(summary.Notes, Has.Some.Contains("percentage change in scale"));
            Assert.That(summary.Notes, Has.Some.Contains("relative to the input bounds"));
            Assert.That(summary.Notes, Has.Some.Contains("RepeatEdgePixels (default true)"));
            Assert.That(descriptor.Properties.Select(property => property.Name), Is.EquivalentTo(properties));
            Assert.That(amount.Default, Is.EqualTo(1f));
            Assert.That(amount.Range, Is.EqualTo(new RangeDescriptor(-10, 10)));
            Assert.That(amount.Unit, Is.EqualTo("percent"));
            Assert.That(center.Default, Is.EqualTo(RelativePoint.Center));
            Assert.That(repeatEdgePixels.Default, Is.EqualTo(true));
            foreach (PropertyDescriptor property in descriptor.Properties)
            {
                Assert.That(property.Animatable, Is.True, property.Name);
                Assert.That(property.SupportsExpression, Is.True, property.Name);
            }
        }
    }

    [Test]
    public void Echo_IsListedWithItsTemporalSettings()
    {
        var generator = new SchemaGenerator(_library);
        CapabilitySchema schema = generator.Generate(typeFilter: nameof(Echo));
        TypeDescriptor descriptor = schema.Types.Single(type => type.Type == typeof(Echo).FullName);
        EffectSummary summary = generator.ListEffects(intent: "trail").Single(effect => effect.Name == nameof(Echo));
        string[] animatedProperties = [nameof(Echo.Interval), nameof(Echo.StartingIntensity), nameof(Echo.Decay)];
        string[] properties = [.. animatedProperties, nameof(Echo.Count), nameof(Echo.BlendMode)];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.PropertyNames, Is.EquivalentTo(properties));
            Assert.That(summary.IntentTags, Is.SupersetOf(new[] { "echo", "trail", "temporal", "motion", "ghost" }));
            Assert.That(summary.Notes, Has.Some.Contains("Negative values sample earlier times"));
            Assert.That(summary.Notes, Has.Some.Contains("rendering time and memory"));
            Assert.That(descriptor.Properties.Select(property => property.Name), Is.EquivalentTo(properties));
            Assert.That(Property(nameof(Echo.Interval)).Default, Is.EqualTo(-0.1f));
            Assert.That(Property(nameof(Echo.Interval)).Range, Is.EqualTo(new RangeDescriptor(-60, 60)));
            Assert.That(Property(nameof(Echo.Count)).Default, Is.EqualTo(4));
            Assert.That(Property(nameof(Echo.Count)).Range, Is.EqualTo(new RangeDescriptor(1, 64)));
            Assert.That(Property(nameof(Echo.StartingIntensity)).Default, Is.EqualTo(100f));
            Assert.That(Property(nameof(Echo.StartingIntensity)).Unit, Is.EqualTo("percent"));
            Assert.That(Property(nameof(Echo.Decay)).Default, Is.EqualTo(70f));
            Assert.That(Property(nameof(Echo.Decay)).Unit, Is.EqualTo("percent"));
            Assert.That(Property(nameof(Echo.BlendMode)).Default, Is.EqualTo(EchoBlendMode.Add));
            Assert.That(Property(nameof(Echo.BlendMode)).EnumValues, Is.EqualTo(new[] { nameof(EchoBlendMode.NewestOnTop), nameof(EchoBlendMode.Add) }));
            Assert.That(descriptor.Properties.Where(property => property.Animatable).Select(property => property.Name),
                Is.EquivalentTo(animatedProperties));
            Assert.That(descriptor.Properties, Has.All.Matches<PropertyDescriptor>(property => property is { SupportsExpression: true }));
        }

        PropertyDescriptor Property(string name) => descriptor.Properties.Single(property => property.Name == name);
    }

    [Test]
    public void SteppedMotion_IsTaggedAsPosterizeTimeAndSaysWhichEffectsStep()
    {
        var generator = new SchemaGenerator(_library);
        EffectSummary summary = generator.ListEffects().Single(effect => effect.Name == nameof(SteppedMotion));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.IntentTags, Is.SupersetOf(new[] { "posterize", "time", "stepped", "frame-hold", "stop-motion", "choppy" }));
            Assert.That(summary.Notes, Has.Some.Contains("Posterize Time"));
            Assert.That(summary.Notes.Any(note =>
                note.Contains("effects before it in the effect list", StringComparison.Ordinal)
                && note.Contains("Effects after it", StringComparison.Ordinal)
                && note.Contains("stay smooth", StringComparison.Ordinal)), Is.True);
        }
    }

    [Test]
    public void Puppet_IsListedWithNotesOnItsPins()
    {
        var generator = new SchemaGenerator(_library);
        EffectSummary summary = generator.ListEffects().Single(effect => effect.Name == nameof(Puppet));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.IntentTags, Is.SupersetOf(new[] { "puppet", "pin", "bend", "deform" }));
            Assert.That(summary.Notes.Any(note =>
                note.Contains(nameof(PuppetPin), StringComparison.Ordinal)
                && note.Contains(nameof(PuppetPin.RestPosition), StringComparison.Ordinal)
                && note.Contains("keyframe Position", StringComparison.Ordinal)
                && note.Contains("normalized to the effect's input bounds", StringComparison.Ordinal)), Is.True);
            Assert.That(summary.Notes, Has.Some.Contains("over a transparent part of the input is ignored"));
            Assert.That(summary.Notes, Has.Some.Contains("at least two pins are needed to rotate or bend"));
        }
    }

    [Test]
    public void CornerPin_IsListedWithNotesOnItsCoordinatesAndValidQuads()
    {
        var generator = new SchemaGenerator(_library);
        EffectSummary summary = generator.ListEffects().Single(effect => effect.Name == nameof(CornerPin));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.IntentTags, Is.SupersetOf(new[]
                { "distort", "perspective", "corner-pin", "quad", "warp", "tracking", "homography" }));
            Assert.That(summary.PropertyNames, Is.SupersetOf(new[]
                { nameof(CornerPin.TopLeft), nameof(CornerPin.TopRight), nameof(CornerPin.BottomRight), nameof(CornerPin.BottomLeft) }));
            Assert.That(summary.Notes, Has.Some.Contains(nameof(RelativePoint)).And.Contains("percentages").And.Contains("absolute pixels"));
            Assert.That(summary.Notes, Has.Some.Contains("non-convex").And.Contains("empty output"));
        }
    }

    [Test]
    public void CornerPin_recipe_warps_the_picture()
    {
        var generator = new SchemaGenerator(_library);
        EffectRecipe recipe = generator.GetEffectRecipe("effect-corner-pin");
        var effect = (CornerPin)CoreSerializer.DeserializeFromJsonObject(
            FindRequiredEffectObject(recipe.Patch, typeof(CornerPin)), typeof(CornerPin));
        var bounds = new Rect(0, 0, 100, 80);
        using RenderTarget source = RenderTarget.Create(100, 80)!;
        source.Value.Canvas.Clear(SKColors.White);
        using var targets = new EffectTargets { new EffectTarget(source, bounds) };
        using var context = new FilterEffectContext(bounds);
        using var resource = effect.ToResource(CompositionContext.Default);
        context.Apply(resource);
        using var builder = new SKImageFilterBuilder();
        using var executor = new FilterEffectExecutor(targets, builder, RenderIntent.Preview, RenderRequestPurpose.Auxiliary,
            drawableBrushMaterializer: null);
        executor.Apply(context);
        executor.Flush(false);

        EffectTarget warped = targets.Single();
        using Bitmap snapshot = warped.RenderTarget!.Snapshot();
        using Bitmap alpha = snapshot.Convert(BitmapColorType.Alpha8);
        Assert.That(warped.Bounds.Top, Is.GreaterThan(0));
        Assert.That(alpha.GetPixelSpan()[0], Is.Zero);
        Assert.That(alpha.GetPixelSpan()[alpha.Height / 2 * alpha.RowBytes + alpha.Width / 2], Is.GreaterThan(200));
    }

    [Test]
    public void MeshWarp_and_Puppet_recipes_deform_the_picture()
    {
        var generator = new SchemaGenerator(_library);
        var meshWarp = (MeshWarp)CoreSerializer.DeserializeFromJsonObject(
            FindRequiredEffectObject(generator.GetEffectRecipe("effect-mesh-warp").Patch, typeof(MeshWarp)), typeof(MeshWarp));
        var puppet = (Puppet)CoreSerializer.DeserializeFromJsonObject(
            FindRequiredEffectObject(generator.GetEffectRecipe("effect-puppet").Patch, typeof(Puppet)), typeof(Puppet));

        // Each effect passes its input through with an identity mesh or with every pin at its rest position.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(meshWarp.Strength.Value, Is.Not.Zero);
            Assert.That(meshWarp.Mesh.Value.IsIdentity(), Is.False);
            Assert.That(puppet.Pins, Has.Count.GreaterThanOrEqualTo(2));
            Assert.That(puppet.Pins.Select(pin => pin.RestPosition.Value),
                Has.All.Matches<Point>(rest => rest.X is >= 0 and <= 1 && rest.Y is >= 0 and <= 1));
            Assert.That(puppet.Pins.Where(pin => pin.Position.Value != pin.RestPosition.Value), Is.Not.Empty);
        }
    }

    [Test]
    public void Base_fields_exclude_non_serialized_scalars_but_keep_explicit_lists()
    {
        var generator = new SchemaGenerator(_library);
        CapabilitySchema schema = generator.Generate(typeFilter: nameof(TextBlock));

        TypeDescriptor textBlock = schema.Types.Single(type => type.Type == typeof(TextBlock).FullName);

        Assert.That(
            textBlock.BaseFields.Select(field => field.Name),
            Does.Not.Contain(nameof(Hierarchical.HierarchicalParent)));
    }

    [Test]
    public void Schema_contains_builtin_parameters_and_fake_extension_type()
    {
        _library.Register<FakeExtensionDrawable>("Fake.Extension.Drawable", "Fake Extension");

        var generator = new SchemaGenerator(_library);
        CapabilitySchema schema = generator.Generate();

        TypeDescriptor textBlock = schema.Types.Single(type => type.Type == typeof(TextBlock).FullName);
        PropertyDescriptor size = textBlock.Properties.Single(property => property.Name == nameof(TextBlock.Size));
        PropertyDescriptor blendMode = textBlock.Properties.Single(property => property.Name == nameof(TextBlock.BlendMode));
        PropertyDescriptor fontWeight = textBlock.Properties.Single(property => property.Name == nameof(TextBlock.FontWeight));
        TypeDescriptor linearGradient = schema.Types.Single(type => type.Type == typeof(LinearGradientBrush).FullName);
        PropertyDescriptor gradientStops = linearGradient.Properties.Single(property => property.Name == nameof(GradientBrush.GradientStops));
        TypeDescriptor filterGroup = schema.Types.Single(type => type.Type == typeof(FilterEffectGroup).FullName);
        PropertyDescriptor effectChildren = filterGroup.Properties.Single(property => property.Name == nameof(FilterEffectGroup.Children));
        TypeDescriptor audioEffectGroup = schema.Types.Single(type => type.Type == typeof(AudioEffectGroup).FullName);
        PropertyDescriptor audioEffectChildren = audioEffectGroup.Properties.Single(property => property.Name == nameof(AudioEffectGroup.Children));
        TypeDescriptor transformGroup = schema.Types.Single(type => type.Type == typeof(TransformGroup).FullName);
        PropertyDescriptor transformChildren = transformGroup.Properties.Single(property => property.Name == nameof(TransformGroup.Children));
        TypeDescriptor rectGeometry = schema.Types.Single(type => type.Type == typeof(RectGeometry).FullName);
        TypeDescriptor pen = schema.Types.Single(type => type.Type == typeof(Pen).FullName);
        TypeDescriptor gradientStop = schema.Types.Single(type => type.Type == typeof(GradientStop).FullName);
        PropertyDescriptor gradientStopColor = gradientStop.Properties.Single(property => property.Name == nameof(GradientStop.Color));
        PropertyDescriptor penBrush = pen.Properties.Single(property => property.Name == nameof(Pen.Brush));
        TypeDescriptor linearEasing = schema.Types.Single(type => type.Type == typeof(LinearEasing).FullName);
        TypeDescriptor nodeGraphDrawable = schema.Types.Single(type => type.Type == typeof(NodeGraphDrawable).FullName);
        TypeDescriptor nodeGraphFilterEffect = schema.Types.Single(type => type.Type == typeof(NodeGraphFilterEffect).FullName);
        TypeDescriptor graphModel = schema.Types.Single(type => type.Type == typeof(GraphModel).FullName);
        TypeDescriptor fake = schema.Types.Single(type => type.Type == typeof(FakeExtensionDrawable).FullName);
        string emptySceneExample = schema.Examples.Single(example => example.Name == "create-empty-scene-kinetic-ribbon-title").Patch.ToJsonString();
        string brushEffectExample = schema.Examples.Single(example => example.Name == "apply-gradient-fill-and-effect-chain").Patch.ToJsonString();
        string newAnimatedTextExample = schema.Examples.Single(example => example.Name == "insert-new-animated-text-keyframes").Patch.ToJsonString();
        string geometryShapeExample = schema.Examples.Single(example => example.Name == "insert-new-geometry-shape-path").Patch.ToJsonString();
        string cameraRigExample = schema.Examples.Single(example => example.Name == "insert-camera-rig-push-in").Patch.ToJsonString();
        string cameraPortalExample = schema.Examples.Single(example => example.Name == "insert-camera-rig-portal").Patch.ToJsonString();
        IReadOnlyList<DeclarativeExampleSummary> cameraExampleSummaries = generator.ListExamples(typeFilter: nameof(DrawableGroup));
        TypeDescriptor portal = schema.Types.Single(type => type.Type == typeof(PortalObject).FullName);
        PropertyDescriptor portalCount = portal.Properties.Single(property => property.Name == nameof(PortalObject.Count));
        PropertyDescriptor portalClear = portal.Properties.Single(property => property.Name == nameof(PortalObject.Clear));
        IReadOnlyList<DeclarativeExampleSummary> geometryExampleSummaries = generator.ListExamples(typeFilter: "GeometryShape");
        CapabilitySchema audioSchema = generator.Generate(categoryFilter: "AudioEffect");
        CapabilitySchema brushSchema = generator.Generate(categoryFilter: "Brush");
        CapabilitySchema textBlockSchema = generator.Generate(typeFilter: nameof(TextBlock));
        CapabilitySchema freshTextBlockSchema = generator.Generate(typeFilter: nameof(TextBlock));
        CapabilitySchema compactVisualEffectSchema = generator.Generate(categoryFilter: "visualEffect", includeProperties: false, includeExamples: false);
        IReadOnlyList<DeclarativeExample> fillExamples = generator.GenerateExamples(categoryFilter: "fill");
        IReadOnlyList<DeclarativeExample> motionExamples = generator.GenerateExamples(categoryFilter: "motion");
        IReadOnlyList<DeclarativeExampleSummary> exampleSummaries = generator.ListExamples(typeFilter: nameof(TextBlock));
        IReadOnlyList<DeclarativeExample> namedExamples = generator.GenerateExamples(nameFilter: "create-empty-scene-orbital-radar-map");
        textBlockSchema.Examples.Single(example => example.Name == "create-empty-scene-kinetic-ribbon-title").Patch["Duration"] = "00:00:01";

        Assert.Multiple(() =>
        {
            Assert.That(schema.SchemaVersion, Is.EqualTo(Beutl.AgentToolkit.Common.SchemaVersion.Current));
            Assert.That(textBlock.BaseFields.Any(field => field.Name == nameof(CoreObject.Id)), Is.True);
            Assert.That(size.ValueType, Is.EqualTo(typeof(float).FullName));
            Assert.That(size.Range, Is.Not.Null);
            Assert.That(size.Default, Is.EqualTo(72f));
            Assert.That(size.Animatable, Is.True);
            Assert.That(blendMode.ValueType, Is.EqualTo(typeof(BlendMode).FullName));
            Assert.That(blendMode.EnumValues, Does.Contain(nameof(BlendMode.SrcOver)));
            Assert.That(blendMode.EnumValues, Does.Contain(nameof(BlendMode.Plus)));
            Assert.That(fontWeight.ValueType, Is.EqualTo(typeof(FontWeight).FullName));
            Assert.That(fontWeight.EnumValues, Does.Contain(nameof(FontWeight.Regular)));
            Assert.That(fontWeight.EnumValues, Does.Contain(nameof(FontWeight.Bold)));
            Assert.That(linearGradient.Category, Is.EqualTo(KnownLibraryItemFormats.Brush));
            Assert.That(gradientStops.ElementType, Is.EqualTo(typeof(GradientStop).FullName));
            Assert.That(effectChildren.ElementType, Is.EqualTo(typeof(FilterEffect).FullName));
            Assert.That(audioEffectGroup.Category, Is.EqualTo(KnownLibraryItemFormats.AudioEffect));
            Assert.That(audioEffectChildren.ElementType, Is.EqualTo(typeof(AudioEffect).FullName));
            Assert.That(transformGroup.Category, Is.EqualTo(KnownLibraryItemFormats.Transform));
            Assert.That(transformChildren.ElementType, Is.EqualTo(typeof(Transform).FullName));
            Assert.That(rectGeometry.Category, Is.EqualTo(KnownLibraryItemFormats.Geometry));
            Assert.That(pen.Category, Is.EqualTo(KnownLibraryItemFormats.Pen));
            Assert.That(gradientStopColor.Converter, Does.Contain("ColorJsonConverter"));
            Assert.That(gradientStopColor.UsageHint, Does.Contain("#ffffb34d"));
            Assert.That(gradientStopColor.UsageHint, Does.Contain("Amber"));
            Assert.That(penBrush.UsageHint, Does.Contain("$type"));
            Assert.That(penBrush.UsageHint, Does.Contain("get_schema"));
            Assert.That(linearEasing.Category, Is.EqualTo(KnownLibraryItemFormats.Easing));
            Assert.That(nodeGraphDrawable.Category, Is.EqualTo(KnownLibraryItemFormats.Drawable));
            Assert.That(nodeGraphFilterEffect.Category, Is.EqualTo(KnownLibraryItemFormats.FilterEffect));
            Assert.That(graphModel.Category, Is.EqualTo(KnownLibraryItemFormats.EngineObject));
            Assert.That(fake.Category, Is.EqualTo("Fake.Extension.Drawable"));
            Assert.That(fake.Properties.Single(property => property.Name == nameof(FakeExtensionDrawable.Amount)).Range, Is.Not.Null);
            Assert.That(schema.Examples.Single(example => example.Name == "animate-float-property-keyframes").Patch.ToJsonString(), Does.Contain("KeyFrames"));
            Assert.That(schema.Examples.Single(example => example.Name == "animate-float-property-keyframes").Patch.ToJsonString(), Does.Contain("KeyFrameAnimation"));
            Assert.That(newAnimatedTextExample, Does.Contain("TextBlock"));
            Assert.That(newAnimatedTextExample, Does.Contain("KeyFrameAnimation"));
            Assert.That(newAnimatedTextExample, Does.Contain("UseGlobalClock"));
            Assert.That(emptySceneExample, Does.Contain("TextBlock"));
            Assert.That(emptySceneExample, Does.Contain("Beutl motion"));
            Assert.That(emptySceneExample, Does.Contain("LinearGradientBrush"));
            Assert.That(emptySceneExample, Does.Contain("FilterEffectGroup"));
            Assert.That(brushEffectExample, Does.Contain("LinearGradientBrush"));
            Assert.That(brushEffectExample, Does.Contain("GradientStops"));
            Assert.That(brushEffectExample, Does.Contain("FilterEffect"));
            Assert.That(brushEffectExample, Does.Contain("Blur"));
            Assert.That(geometryShapeExample, Does.Contain("GeometryShape"));
            Assert.That(geometryShapeExample, Does.Contain("PathGeometry"));
            Assert.That(geometryShapeExample, Does.Contain("PathFigure"));
            Assert.That(geometryShapeExample, Does.Contain("LineSegment"));
            Assert.That(geometryShapeExample, Does.Contain("Figures"));
            Assert.That(geometryShapeExample, Does.Contain("Segments"));
            Assert.That(geometryExampleSummaries.Select(example => example.Name), Does.Contain("insert-new-geometry-shape-path"));
            Assert.That(cameraRigExample, Does.Contain("DrawableGroup"));
            Assert.That(cameraRigExample, Does.Contain("PortalObject"));
            Assert.That(cameraRigExample, Does.Contain("[role:camera-rig]"));
            Assert.That(cameraRigExample, Does.Contain("ScaleTransform"));
            Assert.That(cameraRigExample, Does.Contain("TranslateTransform"));
            Assert.That(cameraRigExample, Does.Contain("KeyFrameAnimation"));
            Assert.That(cameraExampleSummaries.Select(example => example.Name), Does.Contain("insert-camera-rig-push-in"));
            Assert.That(cameraExampleSummaries.Select(example => example.Name), Does.Contain("insert-camera-rig-portal"));
            Assert.That(cameraPortalExample, Does.Contain("PortalObject"));
            Assert.That(cameraPortalExample, Does.Contain("\"Count\":2"));
            Assert.That(cameraPortalExample, Does.Contain("DrawableGroup"));
            Assert.That(cameraPortalExample, Does.Contain("KeyFrameAnimation"));
            Assert.That(portalCount.UsageHint, Does.Contain("ZIndex"));
            Assert.That(portalCount.UsageHint, Does.Contain("insert-camera-rig-portal"));
            Assert.That(portalClear.UsageHint, Does.Contain("flow"));
            Assert.That(audioSchema.Types.Any(type => type.Type == typeof(DelayEffect).FullName), Is.True);
            Assert.That(audioSchema.Examples, Is.Empty);
            Assert.That(brushSchema.Examples.Select(example => example.Name), Does.Contain("create-empty-scene-kinetic-ribbon-title"));
            Assert.That(brushSchema.Examples.Select(example => example.Name), Does.Contain("create-empty-scene-orbital-radar-map"));
            Assert.That(brushSchema.Examples.Select(example => example.Name), Does.Contain("create-empty-scene-split-screen-type-system"));
            Assert.That(brushSchema.Examples.Select(example => example.Name), Does.Contain("apply-gradient-fill-and-effect-chain"));
            Assert.That(textBlockSchema.Examples.Select(example => example.Name), Does.Contain("create-empty-scene-kinetic-ribbon-title"));
            Assert.That(textBlockSchema.Examples.Select(example => example.Name), Does.Contain("create-empty-scene-orbital-radar-map"));
            Assert.That(textBlockSchema.Examples.Select(example => example.Name), Does.Contain("create-empty-scene-split-screen-type-system"));
            Assert.That(textBlockSchema.Examples.Select(example => example.Name), Does.Contain("insert-new-animated-text-keyframes"));
            Assert.That(freshTextBlockSchema.Examples.Single(example => example.Name == "create-empty-scene-kinetic-ribbon-title").Patch["Duration"]!.GetValue<string>(), Is.EqualTo("00:00:08"));
            Assert.That(compactVisualEffectSchema.Types.Any(type => type.Type == typeof(FilterEffectGroup).FullName), Is.True);
            Assert.That(compactVisualEffectSchema.Types.All(type => type.Properties.Count == 0), Is.True);
            Assert.That(compactVisualEffectSchema.Examples, Is.Empty);
            Assert.That(fillExamples.Select(example => example.Name), Does.Contain("create-empty-scene-orbital-radar-map"));
            Assert.That(fillExamples.Select(example => example.Name), Does.Contain("create-empty-scene-split-screen-type-system"));
            Assert.That(fillExamples.Select(example => example.Name), Does.Contain("apply-gradient-fill-and-effect-chain"));
            Assert.That(motionExamples.Select(example => example.Name), Does.Contain("create-empty-scene-liquid-gradient-system"));
            Assert.That(motionExamples.Select(example => example.Name), Does.Contain("create-empty-scene-data-bar-dashboard"));
            Assert.That(motionExamples.Select(example => example.Name), Does.Contain("create-empty-scene-glitch-cutout-collage"));
            Assert.That(exampleSummaries.Count(example => example.Tags.Contains("empty-scene")), Is.GreaterThanOrEqualTo(3));
            Assert.That(exampleSummaries.Single(example => example.Name == "create-empty-scene-orbital-radar-map").Tags, Does.Contain("orbital"));
            Assert.That(namedExamples, Has.Count.EqualTo(1));
            Assert.That(namedExamples.Single().Patch.ToJsonString(), Does.Contain("Orbit map"));
        });
    }

    [Test]
    public void Camera_rig_push_in_example_applies_through_merge_patch_and_reconciler()
    {
        Scene scene = TestWorkspace.CreateScene("camera-same-element-flow");
        scene.Duration.Value = MediaTime.FromSeconds(8);
        using var session = new AgentToolkitTestSession(scene);

        DeclarativeExample example = new SchemaGenerator(_library)
            .GenerateExamples(nameFilter: "insert-camera-rig-push-in")
            .Single();
        JsonObject current = session.Documents.Read(scene);
        JsonObject desired = (JsonObject)MergePatchApplier.Apply(current, example.Patch)!;

        new Reconciler(TestFonts.Manager).Apply(session, desired);

        Element rigElement = scene.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(rigElement.Objects, Has.Count.EqualTo(3));
            Assert.That(rigElement.Objects[0], Is.InstanceOf<TextBlock>());
            Assert.That(rigElement.Objects[1], Is.InstanceOf<PortalObject>());
            var portal = (PortalObject)rigElement.Objects[1];
            Assert.That(portal.Count.Value, Is.EqualTo(0));
            Assert.That(portal.Clear.Value, Is.False);
            Assert.That(rigElement.Objects[2], Is.InstanceOf<DrawableGroup>());
            var group = (DrawableGroup)rigElement.Objects[2];
            Assert.That(group.Children, Is.Empty);
            var transformGroup = (TransformGroup)group.Transform.Value!;
            Assert.That(transformGroup.Children.OfType<ScaleTransform>().Count(), Is.EqualTo(1));
            Assert.That(transformGroup.Children.OfType<TranslateTransform>().Count(), Is.EqualTo(1));
        });
    }

    [Test]
    public void Camera_rig_portal_example_applies_through_merge_patch_and_reconciler()
    {
        Scene scene = TestWorkspace.CreateScene("camera-portal");
        scene.Duration.Value = MediaTime.FromSeconds(8);
        using var session = new AgentToolkitTestSession(scene);

        DeclarativeExample example = new SchemaGenerator(_library)
            .GenerateExamples(nameFilter: "insert-camera-rig-portal")
            .Single();
        JsonObject current = session.Documents.Read(scene);
        JsonObject desired = (JsonObject)MergePatchApplier.Apply(current, example.Patch)!;

        new Reconciler(TestFonts.Manager).Apply(session, desired);

        Assert.That(scene.Children, Has.Count.EqualTo(3));
        Element rigElement = scene.Children.Single(element => element.ZIndex.Value == 10);
        Element plateElement = scene.Children.Single(element => element.ZIndex.Value == 11);
        Element titleElement = scene.Children.Single(element => element.ZIndex.Value == 12);
        Assert.Multiple(() =>
        {
            Assert.That(rigElement.Objects, Has.Count.EqualTo(2));
            Assert.That(rigElement.Objects[0], Is.InstanceOf<PortalObject>());
            Assert.That(((PortalObject)rigElement.Objects[0]).Count.Value, Is.EqualTo(2));
            Assert.That(rigElement.Objects[1], Is.InstanceOf<DrawableGroup>());
            Assert.That(((DrawableGroup)rigElement.Objects[1]).Children, Is.Empty);
            Assert.That(plateElement.Objects.Single(), Is.InstanceOf<RectShape>());
            Assert.That(titleElement.Objects.Single(), Is.InstanceOf<TextBlock>());
        });
    }

    [Test]
    public void Scene3D_cube_and_lights_example_applies_through_merge_patch_and_reconciler()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-cube-and-lights");
        scene.Duration.Value = MediaTime.FromSeconds(8);
        using var session = new AgentToolkitTestSession(scene);

        DeclarativeExample example = new SchemaGenerator(_library)
            .GenerateExamples(nameFilter: "insert-scene3d-cube-and-lights")
            .Single();
        JsonObject current = session.Documents.Read(scene);
        JsonObject desired = (JsonObject)MergePatchApplier.Apply(current, example.Patch)!;

        new Reconciler(TestFonts.Manager).Apply(session, desired);

        Assert.That(scene.Children, Has.Count.EqualTo(4));
        Element sceneElement = scene.Children.Single(element => element.ZIndex.Value == 10);
        Element cubeElement = scene.Children.Single(element => element.ZIndex.Value == 11);
        Element keyLightElement = scene.Children.Single(element => element.ZIndex.Value == 12);
        Element fillLightElement = scene.Children.Single(element => element.ZIndex.Value == 13);
        Assert.Multiple(() =>
        {
            Assert.That(sceneElement.Objects, Has.Count.EqualTo(2));
            Assert.That(sceneElement.Objects[0], Is.InstanceOf<PortalObject>());
            Assert.That(((PortalObject)sceneElement.Objects[0]).Count.Value, Is.EqualTo(3));
            Assert.That(sceneElement.Objects[1], Is.InstanceOf<Scene3D>());
            var scene3D = (Scene3D)sceneElement.Objects[1];
            Assert.That(scene3D.Camera.Value, Is.InstanceOf<PerspectiveCamera>());
            Assert.That(scene3D.Objects, Is.Empty);
            Assert.That(scene3D.Lights, Is.Empty);
            Assert.That(cubeElement.Objects.Single(), Is.InstanceOf<Cube3D>());
            Assert.That(keyLightElement.Objects.Single(), Is.InstanceOf<DirectionalLight3D>());
            Assert.That(fillLightElement.Objects.Single(), Is.InstanceOf<PointLight3D>());
        });
    }

    [Test]
    public void Scene3D_camera_keyframes_example_applies_through_merge_patch_and_reconciler()
    {
        Scene scene = TestWorkspace.CreateScene("scene3d-camera-keyframes");
        scene.Duration.Value = MediaTime.FromSeconds(8);
        var element = new Element { Length = { Value = MediaTime.FromSeconds(8) }, ZIndex = { Value = 10 } };
        var scene3D = new Scene3D();
        element.AddObject(scene3D);
        scene.Children.Add(element);
        using var session = new AgentToolkitTestSession(scene);

        JsonObject patch = new SchemaGenerator(_library)
            .GenerateExamples(nameFilter: "animate-scene3d-camera-keyframes")
            .Single()
            .Patch;
        patch["Elements"]![0]![nameof(CoreObject.Id)] = element.Id.Value.ToString();
        patch["Elements"]![0]![nameof(Element.Objects)]![0]![nameof(CoreObject.Id)] = scene3D.Id.Value.ToString();

        JsonObject desired = (JsonObject)MergePatchApplier.Apply(session.Documents.Read(scene), patch)!;
        new Reconciler(TestFonts.Manager).Apply(session, desired);

        var camera = scene3D.Camera.Value as PerspectiveCamera;
        Assert.Multiple(() =>
        {
            Assert.That(camera, Is.Not.Null);
            Assert.That(camera!.Position.GetKeyFrameAnimation(), Is.InstanceOf<KeyFrameAnimation<Vector3>>());
            Assert.That(((KeyFrameAnimation<Vector3>)camera.Position.GetKeyFrameAnimation()!).KeyFrames, Has.Count.EqualTo(3));
            Assert.That(camera.Target.GetKeyFrameAnimation(), Is.InstanceOf<KeyFrameAnimation<Vector3>>());
            Assert.That(((KeyFrameAnimation<Vector3>)camera.Target.GetKeyFrameAnimation()!).KeyFrames, Has.Count.EqualTo(2));
            Assert.That(camera.FieldOfView.GetKeyFrameAnimation(), Is.InstanceOf<KeyFrameAnimation<float>>());
            Assert.That(((KeyFrameAnimation<float>)camera.FieldOfView.GetKeyFrameAnimation()!).KeyFrames, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public void Swap_3d_material_example_replaces_existing_material_type()
    {
        Scene scene = TestWorkspace.CreateScene("swap-3d-material");
        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) } };
        var cube = new Cube3D { Material = { Value = new BasicMaterial() } };
        element.AddObject(cube);
        scene.Children.Add(element);
        using var session = new AgentToolkitTestSession(scene);

        JsonObject patch = new SchemaGenerator(_library)
            .GenerateExamples(nameFilter: "swap-3d-material")
            .Single()
            .Patch;
        patch["Elements"]![0]![nameof(CoreObject.Id)] = element.Id.Value.ToString();
        patch["Elements"]![0]![nameof(Element.Objects)]![0]![nameof(CoreObject.Id)] = cube.Id.Value.ToString();

        JsonObject desired = (JsonObject)MergePatchApplier.Apply(session.Documents.Read(scene), patch)!;
        new Reconciler(TestFonts.Manager).Apply(session, desired);

        Assert.Multiple(() =>
        {
            Assert.That(cube.Material.Value, Is.InstanceOf<PBRMaterial>());
            Assert.That(((PBRMaterial)cube.Material.Value!).Metallic.Value, Is.EqualTo(0.85f).Within(0.001f));
        });
    }

    [Test]
    public void Swap_3d_model_example_applies_source_and_scale_patch()
    {
        Scene scene = TestWorkspace.CreateScene("swap-3d-model");
        var element = new Element { Length = { Value = MediaTime.FromSeconds(4) } };
        var model = new Model3D { Scale = { Value = new Vector3(50, 50, 50) } };
        element.AddObject(model);
        scene.Children.Add(element);
        using var session = new AgentToolkitTestSession(scene);

        string objModelPath = Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "triangle.obj");
        File.WriteAllText(
            objModelPath,
            """
            v 0 0 0
            v 1 0 0
            v 0 1 0
            f 1 2 3
            """);
        JsonObject patch = new SchemaGenerator(_library)
            .GenerateExamples(nameFilter: "swap-3d-model")
            .Single()
            .Patch;
        patch["Elements"]![0]![nameof(CoreObject.Id)] = element.Id.Value.ToString();
        patch["Elements"]![0]![nameof(Element.Objects)]![0]![nameof(CoreObject.Id)] = model.Id.Value.ToString();
        patch["Elements"]![0]![nameof(Element.Objects)]![0]![nameof(Model3D.Source)] = objModelPath;

        JsonObject desired = (JsonObject)MergePatchApplier.Apply(session.Documents.Read(scene), patch)!;
        new Reconciler(TestFonts.Manager).Apply(session, desired);

        Assert.Multiple(() =>
        {
            Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(100, 100, 100)));
            Assert.That(model.Source.Value?.Uri?.LocalPath, Is.EqualTo(objModelPath));
            Assert.That(model.Children, Is.Not.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void New_model3d_from_a_document_keeps_explicit_scale_and_applies_file_units_otherwise(bool explicitScale)
    {
        Scene scene = TestWorkspace.CreateScene("new-model3d-scale");
        using var session = new AgentToolkitTestSession(scene);
        string objModelPath = Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "triangle.obj");
        File.WriteAllText(objModelPath, "v 0 0 0\nv 1 0 0\nv 0 1 0\nf 1 2 3\n");
        var modelJson = new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Model3D)),
            ["Source"] = objModelPath,
        };
        if (explicitScale)
        {
            modelJson[nameof(Model3D.Scale)] = "50,50,50";
        }

        JsonObject desired = session.Documents.Read(scene);
        desired["Elements"] = new JsonArray
        {
            new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                ["Start"] = "00:00:00",
                ["Length"] = "00:00:04",
                ["ZIndex"] = 0,
                ["Objects"] = new JsonArray { modelJson },
            },
        };

        new Reconciler(TestFonts.Manager).Apply(session, desired);

        var model = (Model3D)scene.Children.Single().Objects.Single();
        Assert.That(model.Scale.Value, Is.EqualTo(explicitScale ? new Vector3(50) : new Vector3(100)));
    }

    [Test]
    public void New_fbx_model_with_supplied_children_still_applies_file_units_without_clearing_them()
    {
        Scene scene = TestWorkspace.CreateScene("new-fbx-model-children");
        using var session = new AgentToolkitTestSession(scene);
        string fbxPath = Path.Combine(Path.GetDirectoryName(scene.Uri!.LocalPath)!, "part.fbx");
        File.WriteAllText(fbxPath, """
            ; FBX 7.4.0 project file
            FBXHeaderExtension:  {
                FBXHeaderVersion: 1003
                FBXVersion: 7400
            }
            GlobalSettings:  {
                Version: 1000
                Properties70:  {
                    P: "UnitScaleFactor", "double", "Number", "",1
                }
            }
            Objects:  {
                Geometry: 1000, "Geometry::Part", "Mesh" {
                    Vertices: *9 { a: 0,0,0,1,0,0,0,1,0 }
                    PolygonVertexIndex: *3 { a: 0,1,-3 }
                    GeometryVersion: 124
                }
                Model: 2000, "Model::Part", "Mesh" { Version: 232 }
            }
            Connections:  {
                C: "OO",2000,0
                C: "OO",1000,2000
            }
            """);
        Guid suppliedId = Guid.NewGuid();
        var modelJson = new JsonObject
        {
            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Model3D)),
            ["Source"] = fbxPath,
            ["Children"] = new JsonArray(new JsonObject
            {
                [nameof(CoreObject.Id)] = suppliedId.ToString(),
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Group3D)),
                [nameof(CoreObject.Name)] = "Supplied",
            }),
        };
        JsonObject desired = session.Documents.Read(scene);
        desired["Elements"] = new JsonArray
        {
            new JsonObject
            {
                ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                ["Start"] = "00:00:00",
                ["Length"] = "00:00:04",
                ["ZIndex"] = 0,
                ["Objects"] = new JsonArray { modelJson },
            },
        };

        new Reconciler(TestFonts.Manager).Apply(session, desired);

        var model = (Model3D)scene.Children.Single().Objects.Single();
        Assert.Multiple(() =>
        {
            Assert.That(model.Scale.Value, Is.EqualTo(Vector3.One));
            Assert.That(model.Children.Single().Id.Value, Is.EqualTo(suppliedId));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void New_model3d_with_supplied_children_keeps_default_scale_without_fbx_units(bool withSource)
    {
        Scene scene = TestWorkspace.CreateScene("new-model-children-default-scale");
        using var session = new AgentToolkitTestSession(scene);
        string directory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;
        string? source = null;
        if (withSource)
