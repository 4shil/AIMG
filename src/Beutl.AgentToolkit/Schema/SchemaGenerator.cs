using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Animation;
using Beutl.Audio.Effects;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Camera;
using Beutl.Graphics3D.Lighting;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Models;
using Beutl.Graphics3D.Primitives;
using Beutl.Graphics3D.Skyboxes;
using Beutl.Graphics3D.Textures;
using Beutl.JsonConverters;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;

namespace Beutl.AgentToolkit.Schema;

public sealed partial class SchemaGenerator
{
    private readonly LibraryService _libraryService;
    private readonly Lazy<EffectRecipeSpec[]> _effectRecipeSpecs;

    public SchemaGenerator(LibraryService libraryService)
    {
        _libraryService = libraryService;
        _effectRecipeSpecs = new Lazy<EffectRecipeSpec[]>(CreateEffectRecipeSpecs);
    }

    private static readonly Dictionary<string, string[]> s_typeAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["text"] = [nameof(TextBlock)],
        ["label"] = [nameof(TextBlock)],
        ["typography"] = [nameof(TextBlock)],
        ["shape"] = [nameof(RectShape), nameof(RoundedRectShape), nameof(EllipseShape), nameof(GeometryShape)],
        ["rectangle"] = [nameof(RectShape), nameof(RoundedRectShape)],
        ["rect"] = [nameof(RectShape), nameof(RoundedRectShape)],
        ["roundedrectangle"] = [nameof(RoundedRectShape)],
        ["roundedrect"] = [nameof(RoundedRectShape)],
        ["circle"] = [nameof(EllipseShape)],
        ["ellipse"] = [nameof(EllipseShape)],
        ["transform"] = [nameof(TransformGroup), nameof(TranslateTransform), nameof(RotationTransform), nameof(ScaleTransform), nameof(SkewTransform), nameof(MatrixTransform), nameof(Rotation3DTransform)],
        ["transforms"] = [nameof(TransformGroup), nameof(TranslateTransform), nameof(RotationTransform), nameof(ScaleTransform), nameof(SkewTransform), nameof(MatrixTransform), nameof(Rotation3DTransform)],
        ["transformgroup"] = [nameof(TransformGroup)],
        ["grouptransform"] = [nameof(TransformGroup)],
        ["translate"] = [nameof(TranslateTransform)],
        ["translation"] = [nameof(TranslateTransform)],
        ["translatetransform"] = [nameof(TranslateTransform)],
        ["rotate"] = [nameof(RotationTransform)],
        ["rotation"] = [nameof(RotationTransform)],
        ["rotationtransform"] = [nameof(RotationTransform)],
        ["scale"] = [nameof(ScaleTransform)],
        ["scaletransform"] = [nameof(ScaleTransform)],
        ["skew"] = [nameof(SkewTransform)],
        ["skewtransform"] = [nameof(SkewTransform)],
        ["matrix"] = [nameof(MatrixTransform)],
        ["matrixtransform"] = [nameof(MatrixTransform)],
        ["3d"] = [nameof(Scene3D)],
        ["scene3d"] = [nameof(Scene3D)],
        ["camera"] = [nameof(PerspectiveCamera), nameof(OrthographicCamera)],
        ["camera3d"] = [nameof(PerspectiveCamera), nameof(OrthographicCamera)],
        ["light"] = [nameof(DirectionalLight3D), nameof(PointLight3D), nameof(SpotLight3D)],
        ["light3d"] = [nameof(DirectionalLight3D), nameof(PointLight3D), nameof(SpotLight3D)],
        ["material"] = [nameof(PBRMaterial), nameof(BasicMaterial), nameof(UnlitMaterial), nameof(TransparentMaterial)],
        ["material3d"] = [nameof(PBRMaterial), nameof(BasicMaterial), nameof(UnlitMaterial), nameof(TransparentMaterial)],
        ["skybox"] = [nameof(ProceduralSkybox), nameof(EquirectangularSkybox), nameof(CubemapSkybox)],
        ["skybox3d"] = [nameof(ProceduralSkybox), nameof(EquirectangularSkybox), nameof(CubemapSkybox)],
        ["primitive3d"] = [nameof(Cube3D), nameof(Sphere3D), nameof(Plane3D), nameof(Cylinder3D), nameof(Cone3D), nameof(Torus3D), nameof(Capsule3D)],
        ["cube"] = [nameof(Cube3D)],
        ["sphere"] = [nameof(Sphere3D)],
        ["plane"] = [nameof(Plane3D)],
        ["cylinder"] = [nameof(Cylinder3D)],
        ["cone"] = [nameof(Cone3D)],
        ["torus"] = [nameof(Torus3D)],
        ["capsule"] = [nameof(Capsule3D)],
        ["model"] = [nameof(Model3D)],
        ["model3d"] = [nameof(Model3D)],
        ["group3d"] = [nameof(Group3D)],
        ["extrusion"] = [nameof(Extrusion3D)],
        ["extrusion3d"] = [nameof(Extrusion3D)],
        ["card3d"] = [nameof(DrawableObject3D)],
        ["texture"] = [nameof(ImageTextureSource), nameof(DrawableTextureSource)],
        ["texturesource"] = [nameof(ImageTextureSource), nameof(DrawableTextureSource)],
        ["marker"] = [nameof(SceneMarker), nameof(ElementMarker)],
        ["markers"] = [nameof(SceneMarker), nameof(ElementMarker)]
    };

    // The category aliases get_schema accepts. get_started lists the Listed ones, and the text
    // aliases name the TextBlock type instead of a category.
    private static readonly (string Alias, string Target, bool Listed)[] s_categoryAliases =
    [
        ("visualEffect", "FilterEffect", true),
        ("effect", "FilterEffect", true),
        ("filter", "FilterEffect", true),
        ("videoEffect", "FilterEffect", true),
        ("text", nameof(TextBlock), true),
        ("typography", nameof(TextBlock), true),
        ("label", nameof(TextBlock), true),
        ("fill", "Brush", true),
        ("gradient", "Brush", true),
        ("stroke", "Pen", true),
        ("ease", "Easing", true),
        ("transition", "ClipTransition", true),
        ("audio", "AudioEffect", false),
        ("soundEffect", "AudioEffect", false),
        ("shape", "Drawable", false),
        ("visual", "Drawable", false),
        ("transformation", "Transform", false),
        ("node", "GraphNode", false),
        ("object", "EngineObject", false)
    ];

    private static readonly Dictionary<string, string> s_categoryTokens = s_categoryAliases
        .Where(alias => alias.Target != nameof(TextBlock))
        .ToDictionary(
            alias => alias.Alias.ToLowerInvariant(),
            alias => alias.Target.ToLowerInvariant(),
            StringComparer.Ordinal);

    private static readonly string[] s_formats =
    [
        KnownLibraryItemFormats.Drawable,
        KnownLibraryItemFormats.Sound,
        KnownLibraryItemFormats.FilterEffect,
        KnownLibraryItemFormats.AudioEffect,
        KnownLibraryItemFormats.Brush,
        KnownLibraryItemFormats.Transform,
        KnownLibraryItemFormats.Geometry,
        KnownLibraryItemFormats.Pen,
        KnownLibraryItemFormats.Easing,
        KnownLibraryItemFormats.GraphNode,
        KnownLibraryItemFormats.EngineObject,
        KnownLibraryItemFormats.ClipTransition
    ];

    private static readonly Lazy<ExampleSpec[]> s_exampleSpecs = new(CreateExampleSpecs);
    private static readonly Dictionary<Type, EffectMetadata> s_effectMetadata = CreateEffectMetadata();

    private static readonly (string[] Keywords, string[] Tags)[] s_inferredEffectTagRules =
    [
        (["blur", "shadow", "stroke"], ["glow", "depth", "outline"]),
        (["color", "hue", "saturate", "brightness", "contrast", "gamma", "threshold", "invert", "curve", "luma"], ["color", "grade"]),
        (["mosaic", "pixel", "shift", "shake", "split"], ["glitch", "stylize"]),
        (["key"], ["keying", "transparent"]),
        (["transform", "displacement", "path", "delay", "layer", "blend"], ["motion", "composite"]),
        (["script", "nodegraph"], ["advanced", "programmable"])
    ];

    public CapabilitySchema Generate(
        string? typeFilter = null,
        string? categoryFilter = null,
        bool includeProperties = true,
        bool includeExamples = true)
    {
        TypeRegistration.EnsureRegistered();
        (typeFilter, categoryFilter) = NormalizeFilters(typeFilter, categoryFilter);

        List<TypeDescriptor> types = [];
        var concreteTypes = new ConcreteTypeLookup(EnumerateRegisteredTypes().Select(item => item.Type));
        List<string> unmatched = typeFilter?.Contains(',') == true ? [.. SplitTypeList(typeFilter)] : [];
        foreach ((string category, Type type) in EnumerateRegisteredTypes()
                     .Where(item => MatchesCategory(categoryFilter, item.Category))
                     .DistinctBy(item => item.Type))
        {
            string discriminator = IdentityHelper.WriteDiscriminator(type);
            if (!Matches(typeFilter, type, discriminator))
            {
                continue;
            }

            unmatched.RemoveAll(name => MatchesName(name, type, discriminator));
            types.Add(CreateDescriptor(category, type, discriminator, includeProperties, concreteTypes));
        }

        return new CapabilitySchema(
            SchemaVersion.Current,
            types.OrderBy(type => type.Type, StringComparer.Ordinal).ToArray(),
            includeExamples ? CreateExamples(typeFilter, categoryFilter) : [])
        {
            UnmatchedTypes = unmatched.Count > 0 ? unmatched : null
        };
    }

    private IEnumerable<(string Category, Type Type)> EnumerateRegisteredTypes()
    {
        foreach (string format in s_formats)
        {
            foreach (Type type in _libraryService.GetTypesFromFormat(format))
            {
                yield return (format, type);
            }
        }

        foreach ((string category, Type type) in EnumerateLibraryItems(_libraryService.Items))
        {
            yield return (category, type);
        }

        foreach ((string format, Type type) in TypeRegistration.Types)
        {
            yield return (format, type);
        }
    }

    private static IEnumerable<(string Category, Type Type)> EnumerateLibraryItems(IEnumerable<LibraryItem> items)
    {
        foreach (LibraryItem item in items)
        {
            if (item is SingleTypeLibraryItem single)
            {
                yield return (single.Format, single.ImplementationType);
            }
            else if (item is MultipleTypeLibraryItem multiple)
            {
                foreach ((string format, Type type) in multiple.Types)
                {
                    yield return (format, type);
                }
            }
            else if (item is GroupLibraryItem group)
            {
                foreach ((string category, Type type) in EnumerateLibraryItems(group.Items))
                {
                    yield return (category, type);
                }
            }
        }
    }

    private TypeDescriptor CreateDescriptor(
        string category,
        Type type,
        string discriminator,
        bool includeProperties,
        ConcreteTypeLookup? concreteTypes = null)
    {
        LibraryItem? item = _libraryService.FindItem(type);
        string? description = item?.Description ?? TypeRegistration.FindDescription(type);
        if (typeof(IFlowOperator).IsAssignableFrom(type))
        {
            const string flowHint = "IFlowOperator: prefer supplying input objects through flow instead of adding them directly to Children or similar nested content properties. Give each input its own timeline Element below the operator's Element, within its PortalObject.Count span (ZIndex z+1 through z+Count), so a person can retime it. A single input may instead come earlier in the same Element.Objects. Keep a PortalObject immediately before the operator: for a same-Element input use [input, PortalObject(Count=0, Clear=false), operator]. Earlier compatible objects can also be consumed. When grouping a subset, isolate its input/operator chain in its own Element and keep unrelated content in separate Elements outside the portal span, preserving timing and draw order. Existing nested content remains supported. See get_examples insert-camera-rig-push-in and insert-camera-rig-portal.";
            description = string.IsNullOrWhiteSpace(description) ? flowHint : $"{description} {flowHint}";
            if (type == typeof(DrawableTimeController))
            {
                description += " DrawableTimeController consumes only the first upstream Drawable; other drawables remain in the flow without being retimed. To retime several drawables together, feed them through a DrawableGroup first, then place another PortalObject(Count=0, Clear=false) and the controller after that group.";
            }
            else if (type == typeof(Scene3D))
            {
                description += " Beutl 3D shares the 2D axes (+X right, +Y down, +Z away from the viewer; 1 unit = 1 px at z = 0 for a 1080 px render height under the default PerspectiveCamera at (0,0,-935.3074) with Up=(0,-1,0), scaling proportionally at other render heights). Use read_scene3d to inspect evaluated 3D hierarchy, cameras, lights, materials, world orientations, and projected bounds, list_examples(category: '3d') to discover 3D recipes, and get_examples(name: ...) to fetch one recipe patch.";
            }
        }

        IReadOnlyList<FieldDescriptor> baseFields = [];
        IReadOnlyList<PropertyDescriptor> properties = [];
        if (includeProperties)
        {
            baseFields = TryInspect(() => CreateBaseFields(type));
            properties = TryInspect(() => CreateProperties(type, concreteTypes));
        }

        return new TypeDescriptor(
            type.FullName ?? type.Name,
            discriminator,
            category,
            baseFields,
            properties,
            item?.DisplayName ?? (TypeRegistration.Types.Any(entry => entry.Type == type) ? type.Name : null),
            description);
    }

    // A package's constructor can need editor services that the host does not have; keep the type's
    // metadata even when its fields and properties cannot be inspected here.
    private static IReadOnlyList<T> TryInspect<T>(Func<IReadOnlyList<T>> inspect)
    {
        try
        {
            return inspect();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [];
        }
    }

    private static IReadOnlyList<FieldDescriptor> CreateBaseFields(Type type)
    {
        if (!typeof(ICoreObject).IsAssignableFrom(type))
        {
            return [];
        }

        // Non-serialized scalar properties never appear in documents and the applier ignores them;
        // advertising them would invite silent no-op edits.
        // Non-serialized lists (Objects, Markers, ...) stay: they are applied by explicit handlers.
        CoreObject? coreObject = typeof(CoreObject).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) is not null
            ? Activator.CreateInstance(type) as CoreObject
            : null;
        IProperty[] baseProperties = coreObject is null
            ? []
            :
            [
                .. coreObject.Properties.Where(property => coreObject.IsBaseField(property)
                    && (CoreObject.IsAutoSerialized(property)
                        || typeof(Collections.ICoreList).IsAssignableFrom(property.ValueType))),
            ];
        // Id and Name follow the other fields, as files have them.
        return
        [
            .. baseProperties.Where(property => !coreObject!.IsOwnField(property)).Select(ToField),
            .. baseProperties.Where(property => coreObject!.IsOwnField(property)).Select(ToField),
        ];

        static FieldDescriptor ToField(IProperty property)
            => new(
                property.Name,
                property.ValueType.FullName ?? property.ValueType.Name,
                DocumentDefault(property),
                EnumJsonValueNormalizer.GetEnumNames(property.ValueType));
    }

    // Documents show times as TimeSpan strings, while files hold flicks. Vector/Quaternion structs only have fields,
    // so without their converters they would print as {} and hide the comma-separated form documents take.
    private static object? DocumentDefault(IProperty property)
        => property.DefaultValue switch
        {
            MediaTime time => time.ToTimeSpan().ToString("c"),
            Vector2 vector => System.Text.Json.JsonSerializer.SerializeToElement(vector, JsonHelper.SerializerOptions).GetString(),
            Vector3 vector => System.Text.Json.JsonSerializer.SerializeToElement(vector, JsonHelper.SerializerOptions).GetString(),
            Vector4 vector => System.Text.Json.JsonSerializer.SerializeToElement(vector, JsonHelper.SerializerOptions).GetString(),
            Quaternion quaternion => System.Text.Json.JsonSerializer.SerializeToElement(quaternion, JsonHelper.SerializerOptions).GetString(),
            var value => value,
        };
