using System.Collections;
using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Testing.Headless;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.ProjectSystem;

public sealed class MalformedElementRecoveryTests
{
    private string _root = null!;

    [SuppressResourceClassGeneration]
    public sealed class ContentConstructorFailureTransform : Transform
    {
        public ContentConstructorFailureTransform() => throw new InvalidOperationException("Invalid plugin content.");
        public override Matrix CreateMatrix(CompositionContext context) => Matrix.Identity;
    }

    [SuppressResourceClassGeneration]
    public sealed class ContentDeserializeFailureTransform : Transform
    {
        public override void Deserialize(ICoreSerializationContext context)
            => throw new InvalidOperationException("Invalid plugin payload.");
        public override Matrix CreateMatrix(CompositionContext context) => Matrix.Identity;
    }

    public sealed record StorageWrapper(ICoreSerializable Value);

    [SuppressResourceClassGeneration]
    public sealed class NestedFatalConstructorTransform<T> : Transform where T : Exception, new()
    {
        public NestedFatalConstructorTransform() => throw new TargetInvocationException(new T());
        public override Matrix CreateMatrix(CompositionContext context) => Matrix.Identity;
    }

    [SuppressResourceClassGeneration]
    public sealed class NestedFatalDeserializeTransform<T> : Transform where T : Exception, new()
    {
        public override void Deserialize(ICoreSerializationContext context) => throw new TargetInvocationException(new T());
        public override Matrix CreateMatrix(CompositionContext context) => Matrix.Identity;
    }

    [TestCase(typeof(NestedFatalConstructorTransform<OutOfMemoryException>))]
    [TestCase(typeof(NestedFatalConstructorTransform<AccessViolationException>))]
    [TestCase(typeof(NestedFatalConstructorTransform<OperationCanceledException>))]
    [TestCase(typeof(NestedFatalDeserializeTransform<OutOfMemoryException>))]
    [TestCase(typeof(NestedFatalDeserializeTransform<AccessViolationException>))]
    [TestCase(typeof(NestedFatalDeserializeTransform<OperationCanceledException>))]
    public void Restore_NestedFatalTransformFailurePropagatesWithoutFallback(Type failingType)
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        JsonObject json = JsonNode.Parse(File.ReadAllText(elementPath))!.AsObject();
        json["Objects"]![0]!["Transform"]!["$type"] = TypeFormat.ToString(failingType);
        File.WriteAllText(elementPath, json.ToJsonString());
        using DeserializationIncidents.Capture incidents = DeserializationIncidents.BeginCapture();
        Exception? failure = Assert.Catch(() => CoreSerializer.RestoreFromUri<Scene>(sceneUri));
        Assert.That(Beutl.Utilities.ExceptionHelpers.ContainsFatalFailure(failure!), Is.True);
        Assert.That(incidents.Count, Is.Zero);
    }

    // A fallback hidden in a record, in a file the element references, saves the JSON it was read from like any
    // other, so it does not protect the element: an unrelated edit is saved, and so is the fallback's JSON.
    [Test]
    public void HiddenUriFallback_IsWrittenBackWithoutProtectingTheElement()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        Element source = CoreSerializer.RestoreFromUri<Element>(new Uri(elementPath));
        string sidecarPath = Path.Combine(_root, "hidden.json");
        var holder = new WrappedStorageHolder();
        var group = new TransformGroup { Uri = new Uri(sidecarPath) };
        group.Children.Add(new RotationTransform());
        holder.Wrapped.Value = [new StorageWrapper(group)];
        source.AddObject(holder);
        CoreSerializer.StoreToUri(source, source.Uri!);
        JsonObject json = JsonNode.Parse(File.ReadAllText(sidecarPath))!.AsObject();
        json["Children"]![0]!["$type"] = "[Missing.Plugin]Missing:Transform";
        File.WriteAllText(sidecarPath, json.ToJsonString());
        Element recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single();
        recovered.Name.Value = "Unrelated edit";
        CoreSerializer.StoreToUri(recovered, recovered.Uri!);
        Element reopened = CoreSerializer.RestoreFromUri<Element>(new Uri(elementPath));
        JsonObject savedSidecar = JsonNode.Parse(File.ReadAllText(sidecarPath))!.AsObject();

        Assert.Multiple(() =>
        {
            Assert.That(recovered.SuppressedStorageSource, Is.Null);
            Assert.That(reopened.Name.Value, Is.EqualTo("Unrelated edit"));
            Assert.That(JsonNode.DeepEquals(savedSidecar["Children"]![0], json["Children"]![0]), Is.True);
            Assert.That(reopened.Objects.OfType<WrappedStorageHolder>().Single().Wrapped.Value!.Single().Value,
                Is.InstanceOf<TransformGroup>());
        });
    }

    [SuppressResourceClassGeneration]
    public sealed class WrappedStorageHolder : EngineObject
    {
        public WrappedStorageHolder() => ScanProperties<WrappedStorageHolder>();
        public IExpressionProperty<List<StorageWrapper>> Wrapped { get; } = Property.CreateExpression<List<StorageWrapper>>();
    }

    [TestCase(typeof(ContentConstructorFailureTransform))]
    [TestCase(typeof(ContentDeserializeFailureTransform))]
    public void SaveAs_PreservesKnownTypeFailureSidecarUriAndBytes(Type failedType)
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        string referencedPath = Path.Combine(_root, "nested", "transform.json");
        Element source = CoreSerializer.RestoreFromUri<Element>(new Uri(elementPath));
        ((RectShape)source.Objects.Single()).Transform.Value = new RotationTransform { Uri = new Uri(referencedPath) };
        CoreSerializer.StoreToUri(source, source.Uri!);
        AddUnreadableEasing(elementPath);
        JsonObject json = JsonNode.Parse(File.ReadAllText(referencedPath))!.AsObject();
        json["$type"] = TypeFormat.ToString(failedType);
        File.WriteAllText(referencedPath, json.ToJsonString());
        byte[] retainedBytes = File.ReadAllBytes(referencedPath);
        Element recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single();
        var fallback = ((RectShape)recovered.Objects.Single()).Transform.Value!;
        Assert.That(fallback.Uri, Is.EqualTo(new Uri(referencedPath)));

        var copyUri = new Uri(Path.Combine(_root, "copy", Path.GetFileName(elementPath)));
        CoreSerializer.StoreToUri(recovered, copyUri);

        string copiedReference = Path.Combine(_root, "copy", "nested", "transform.json");
        Assert.That(File.ReadAllBytes(copiedReference), Is.EqualTo(retainedBytes));
        var reopened = (RectShape)CoreSerializer.RestoreFromUri<Element>(copyUri).Objects.Single();
        Assert.That(reopened.Transform.Value!.Uri, Is.EqualTo(new Uri(copiedReference)));
        Assert.That(reopened.Transform.Value, Is.InstanceOf<FallbackTransform>());
    }

    [Test]
    public void SaveAs_PreservesSidecarInsideRecordWrapper()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        string referencedPath = Path.Combine(_root, "nested", "transform.json");
        Directory.CreateDirectory(Path.GetDirectoryName(referencedPath)!);
        Element source = CoreSerializer.RestoreFromUri<Element>(new Uri(elementPath));
        var holder = new WrappedStorageHolder();
        holder.Wrapped.Value = [new StorageWrapper(new RotationTransform { Uri = new Uri(referencedPath) })];
        source.AddObject(holder);
        CoreSerializer.StoreToUri(source, source.Uri!);
        AddUnreadableEasing(elementPath);
        byte[] retainedBytes = File.ReadAllBytes(referencedPath);
        Element recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single();
        Assert.That(recovered.Objects.OfType<WrappedStorageHolder>(), Has.Exactly(1).Items,
            string.Join("; ", recovered.Objects.OfType<IFallback>().Select(x => x.ErrorMessage)));
        Assert.That(recovered.Objects.OfType<WrappedStorageHolder>().Single().Wrapped.Value?.Single().Value,
            Is.InstanceOf<RotationTransform>());
        var copyUri = new Uri(Path.Combine(_root, "copy", Path.GetFileName(elementPath)));

        CoreSerializer.StoreToUri(recovered, copyUri);

        string copiedReference = Path.Combine(_root, "copy", "nested", "transform.json");
        Assert.That(File.ReadAllBytes(copiedReference), Is.EqualTo(retainedBytes));
        var reopened = CoreSerializer.RestoreFromUri<Element>(copyUri).Objects.OfType<WrappedStorageHolder>().Single();
        Assert.That(((CoreObject)reopened.Wrapped.Value!.Single().Value).Uri, Is.EqualTo(new Uri(copiedReference)));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void TryResumeElementPersistence_WrappedLossyEasingStaysBlockedUntilRepair(bool removeWrapper, bool referenced)
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        Element source = CoreSerializer.RestoreFromUri<Element>(new Uri(elementPath));
        var holder = new WrappedStorageHolder();
        string framePath = Path.Combine(_root, "frame.json");
        holder.Wrapped.Value = [new StorageWrapper(new KeyFrame<float>
        {
            Value = { Value = 10 },
            Uri = referenced ? new Uri(framePath) : null,
        })];
        source.AddObject(holder);
        CoreSerializer.StoreToUri(source, source.Uri!);
        string malformedPath = referenced ? framePath : elementPath;
        JsonObject json = JsonNode.Parse(File.ReadAllText(malformedPath))!.AsObject();
        JsonNode frameJson = referenced ? json : json["Objects"]![1]!["Wrapped"]![0]!["Value"]!;
        frameJson["Easing"] = "[Missing.Plugin]Missing:Easing";
        File.WriteAllText(malformedPath, json.ToJsonString());
        byte[] originalBytes = File.ReadAllBytes(elementPath);

        Element recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single();
        var recoveredHolder = recovered.Objects.OfType<WrappedStorageHolder>().Single();
        var keyFrame = (KeyFrame<float>)recoveredHolder.Wrapped.Value!.Single().Value;
        recovered.Name.Value = "Unrelated edit";
        Assert.That(SceneRecovery.TryResumeElementPersistence(recovered), Is.Null);
        EngineObject unrelated = recovered.Objects[0];
        recovered.Objects.Remove(unrelated);
        Assert.That(SceneRecovery.TryResumeElementPersistence(recovered), Is.Null);
        CoreSerializer.StoreToUri(recovered, recovered.Uri!);
        Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(originalBytes));

        if (removeWrapper)
            recoveredHolder.Wrapped.Value = [];
        else
            keyFrame.Easing.Value = new LinearEasing();
        SuppressedStorageSource? suppression = SceneRecovery.TryResumeElementPersistence(recovered);
        Assert.That(suppression, Is.Not.Null);
        CoreSerializer.StoreToUri(recovered, recovered.Uri!);
        Assert.That(File.ReadAllBytes(elementPath), Is.Not.EqualTo(originalBytes));
        suppression!.WasReinstated = true;
        recovered.SuppressedStorageSource = suppression;
        CoreSerializer.StoreToUri(recovered, recovered.Uri!);
        Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(originalBytes));
    }

    public sealed class PluginScene : Scene
    {
        public PluginScene()
        {
            ScanProperties<PluginScene>();
        }

        public IProperty<StorageWrapper?> WrappedOwned { get; } = new ValueOnlyProperty<StorageWrapper?>(null);

        public IProperty<CoreObject?> Owned { get; } = new ValueOnlyProperty<CoreObject?>(null);
    }

    public sealed class PluginLayer : TimelineLayer
    {
        public PluginLayer()
        {
            ScanProperties<PluginLayer>();
        }

        public IProperty<StorageWrapper?> WrappedOwned { get; } = new ValueOnlyProperty<StorageWrapper?>(null);
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    [TestCase(false, true, true)]
    [TestCase(true, true, true)]
    public void ReassignDuplicateRecoveredIds_RetainsSceneRegisteredPropertyGraph(bool collideWithElement, bool wrapped, bool inLayer = false)
    {
        var claimant = new RotationTransform();
        var reference = new TransformReferenceHolder();
        reference.Target.Value = new Reference<Transform>(claimant.Id.Value);
        var healthy = new Element { Uri = new Uri(Path.Combine(_root, "healthy.belm")) };
        healthy.AddObject(reference);
        var recovered = new Element { Uri = new Uri(Path.Combine(_root, "recovered.belm")) };
        var fallback = new FallbackTransform();
        recovered.AddObject(fallback);
        if (collideWithElement)
            recovered.Id.Value = claimant.Id.Value;
        else
            fallback.Id.Value = claimant.Id.Value;
        recovered.SuppressedStorageSource = new SuppressedStorageSource([], recovered.Uri);
        var scene = new PluginScene
        {
            Uri = new Uri(Path.Combine(_root, "plugin.scene")),
            Owned = { Value = wrapped ? null : claimant },
            WrappedOwned = { Value = wrapped && !inLayer ? new StorageWrapper(claimant) : null },
        };
        if (inLayer) scene.Layers.Add(new PluginLayer { WrappedOwned = { Value = new StorageWrapper(claimant) } });
        scene.Children.Add(healthy);
        scene.Children.Add(recovered);

        SceneRecoveryTestAccess.ReassignDuplicateIds(scene);
        SceneRecoveryTestAccess.MigrateReferences(scene);

        Assert.Multiple(() =>
        {
            Assert.That(collideWithElement ? recovered.Id.Value : fallback.Id.Value, Is.Not.EqualTo(claimant.Id.Value));
            Assert.That(reference.Target.Value.Id, Is.EqualTo(claimant.Id.Value));
        });
    }

    private sealed class IOExceptionElement : Element
    {
        public IOExceptionElement()
        {
            throw new IOException("Constructor could not access its storage.");
        }
    }

    private sealed class MissingAssemblyElement : Element
    {
        public MissingAssemblyElement()
        {
            throw new FileNotFoundException("Plugin assembly is not installed.", "Missing.Plugin.dll");
        }
    }

    private sealed class FatalElement : Element
    {
        public FatalElement()
        {
            throw new AccessViolationException("Fatal plugin failure.");
        }
    }

    [SuppressResourceClassGeneration]
    public sealed class ElementReferenceHolder : EngineObject
    {
        public ElementReferenceHolder()
        {
            ScanProperties<ElementReferenceHolder>();
        }

        public IExpressionProperty<Reference<Element>> Target { get; } = Property.CreateExpression<Reference<Element>>();

        public IExpressionProperty<Element?> ExpressionTarget { get; } = Property.CreateExpression<Element?>();
    }

    [SuppressResourceClassGeneration]
    public sealed class CustomReferenceHolder : EngineObject
    {
        public CustomReferenceHolder()
        {
            ScanProperties<CustomReferenceHolder>();
        }

        public IExpressionProperty<IReference?> Target { get; } = Property.CreateExpression<IReference?>();
    }

    [SuppressResourceClassGeneration]
    public sealed class OptionalReferenceHolder : EngineObject
    {
        public OptionalReferenceHolder()
        {
            ScanProperties<OptionalReferenceHolder>();
        }

        public IExpressionProperty<Optional<Reference<Element>>> Target { get; }
            = Property.CreateExpression<Optional<Reference<Element>>>();
    }

    [SuppressResourceClassGeneration]
    public sealed class NestedReferenceHolder : EngineObject
    {
        public NestedReferenceHolder()
        {
            ScanProperties<NestedReferenceHolder>();
        }

        public IExpressionProperty<List<Reference<Element>>> ListTargets { get; }
            = Property.CreateExpression<List<Reference<Element>>>();

        public IExpressionProperty<Dictionary<string, Reference<Element>>> DictionaryTargets { get; }
            = Property.CreateExpression<Dictionary<string, Reference<Element>>>();

        public IExpressionProperty<Reference<Element>> AnimatedTarget { get; }
            = Property.CreateAnimatable<Reference<Element>>();
    }

    [SuppressResourceClassGeneration]
    public sealed class DictionaryTransformHolder : EngineObject
    {
        public DictionaryTransformHolder()
        {
            ScanProperties<DictionaryTransformHolder>();
        }

        public IExpressionProperty<Dictionary<string, Transform>> Transforms { get; }
            = Property.CreateExpression<Dictionary<string, Transform>>();
    }

    [SuppressResourceClassGeneration]
    public sealed class ManuallySerializedTransformHolder : EngineObject
    {
        public Transform? HiddenTransform { get; set; }

        public override void Serialize(ICoreSerializationContext context)
        {
            base.Serialize(context);
            context.SetValue(nameof(HiddenTransform), HiddenTransform);
        }

        public override void Deserialize(ICoreSerializationContext context)
        {
            base.Deserialize(context);
            HiddenTransform = context.GetValue<Transform>(nameof(HiddenTransform));
        }
    }

    [SuppressResourceClassGeneration]
    public sealed class TransformReferenceHolder : EngineObject
    {
        public TransformReferenceHolder()
        {
            ScanProperties<TransformReferenceHolder>();
        }

        public IExpressionProperty<Reference<Transform>> Target { get; } = Property.CreateExpression<Reference<Transform>>();
    }

    [SuppressResourceClassGeneration]
    public sealed class DrawableReferenceHolder : EngineObject
    {
        public DrawableReferenceHolder()
        {
            ScanProperties<DrawableReferenceHolder>();
        }

        public IExpressionProperty<Reference<Drawable>> Target { get; } = Property.CreateExpression<Reference<Drawable>>();
    }

    public sealed class RegisteredRecoveryElement : Element
    {
        public RegisteredRecoveryElement()
        {
            ScanProperties<RegisteredRecoveryElement>();
        }

        public IProperty<Transform?> PluginTransform { get; } = new ValueOnlyProperty<Transform?>(null);

        public IProperty<Reference<Element>> PluginTarget { get; } = new ValueOnlyProperty<Reference<Element>>(default);
    }

    public sealed class RegisteredOptionalRecoveryElement : Element
    {
        public RegisteredOptionalRecoveryElement()
        {
            ScanProperties<RegisteredOptionalRecoveryElement>();
        }

        public IProperty<Optional<Transform>> PluginTransform { get; } = new ValueOnlyProperty<Optional<Transform>>(default);
    }

    public sealed class RegisteredRecoveryScene : Scene
    {
        public RegisteredRecoveryScene()
        {
            ScanProperties<RegisteredRecoveryScene>();
        }

        public IProperty<Reference<Element>> PluginTarget { get; } = new ValueOnlyProperty<Reference<Element>>(default);
    }

    private sealed class SavedGraphLayer : TimelineLayer
    {
        public SavedGraphLayer() => ScanProperties<SavedGraphLayer>();

        public IProperty<EngineObject?> Content { get; } = Property.CreateValue<EngineObject?>();
    }

    private sealed class SavedGraphMarker : SceneMarker
    {
        public SavedGraphMarker() => ScanProperties<SavedGraphMarker>();

        public IProperty<EngineObject?> Content { get; } = Property.CreateValue<EngineObject?>();
    }

    private sealed class ConstructorlessReference(Guid id, Type objectType, string marker) : IReference
    {
        public Guid Id { get; } = id;

        public CoreObject? Value => null;

        public bool IsNull => Id == Guid.Empty;

        public Type ObjectType { get; } = objectType;

        public string Marker { get; } = marker;

        public IReference Resolved(CoreObject obj)
        {
            return new ConstructorlessReference(obj.Id.Value, ObjectType, Marker);
        }
    }

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(
            TestContext.CurrentContext.WorkDirectory,
            "malformed-element-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, true);
        }
    }

    [Test]
    public void Serialize_UriLessSceneWithEmbeddedElements_Succeeds()
    {
        var options = new CoreSerializerOptions
        {
            Mode = CoreSerializationMode.Write | CoreSerializationMode.EmbedReferencedObjects,
        };

        JsonObject? json = null;
        Assert.DoesNotThrow(() => json = CoreSerializer.SerializeToJsonObject(new Scene(), options));

        Assert.That(json!["Elements"], Is.Not.Null);
    }

    public enum MalformedElementSaveRoute
    {
        Scene,
        Element,
        AutoSave,
        AutoSaveAfterRemoval,
    }

    [TestCase(MalformedElementSaveRoute.Scene)]
    [TestCase(MalformedElementSaveRoute.Element)]
    [TestCase(MalformedElementSaveRoute.AutoSave)]
    [TestCase(MalformedElementSaveRoute.AutoSaveAfterRemoval)]
    public void Save_PreservesMalformedElementSidecarBytes(MalformedElementSaveRoute route)
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        byte[] corruptBytes = WriteMalformedElement(elementPath);

        Scene scene = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element recovered = scene.Children.Single();
        switch (route)
        {
            case MalformedElementSaveRoute.Scene:
                recovered.Name.Value = "Recovered placeholder";
                CoreSerializer.StoreToUri(scene, sceneUri);
                break;
            case MalformedElementSaveRoute.Element:
                recovered.Name.Value = "Recovered placeholder";
                CoreSerializer.StoreToUri(recovered, recovered.Uri!);
                break;
            case MalformedElementSaveRoute.AutoSave:
            case MalformedElementSaveRoute.AutoSaveAfterRemoval:
                var app = new BeutlApplication { Projects = { new Project() } };
                app.Projects[0].Items.Add(scene);
                if (route == MalformedElementSaveRoute.AutoSave)
                    recovered.Name.Value = "Recovered placeholder";
                else
                    scene.Children.Remove(recovered);

                using (var service = new AutoSaveService())
                {
                    service.SaveObjects([recovered]);
                }

                break;
        }

        Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(corruptBytes));
    }

    [Test]
    public void Save_UnresolvableKeyFrameEasing_PreservesSidecarBytes()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        Element element = CoreSerializer.RestoreFromUri<Element>(new Uri(elementPath));
        var shape = (RectShape)element.Objects.Single();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = 32 },
        });
        shape.Width.SetKeyFrameAnimation(animation);
        CoreSerializer.StoreToUri(element, element.Uri!);

        JsonObject json = JsonNode.Parse(File.ReadAllText(elementPath))!.AsObject();
        JsonObject keyFrameJson = FindObjectWithProperty(json, nameof(KeyFrame.Easing))!;
        keyFrameJson[nameof(KeyFrame.Easing)] = "[Missing.Assembly]Missing.Namespace:MissingEasing";
        File.WriteAllText(elementPath, json.ToJsonString());
        byte[] originalBytes = File.ReadAllBytes(elementPath);

        Scene recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        var recoveredShape = (RectShape)recovered.Children.Single().Objects.Single();
        var recoveredAnimation = (KeyFrameAnimation<float>)recoveredShape.Width.GetKeyFrameAnimation()!;
        CoreSerializer.StoreToUri(recovered, sceneUri);

        Assert.Multiple(() =>
        {
            Assert.That(recoveredAnimation.KeyFrames.Single().Easing.Value, Is.InstanceOf<LinearEasing>());
            Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(originalBytes));
        });
    }

    [Test]
    public void Save_RepairedFallbackAndKeyFrameEasing_ResumesPersistenceAfterBothRepairs()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        Element element = CoreSerializer.RestoreFromUri<Element>(new Uri(elementPath));
        var shape = (RectShape)element.Objects.Single();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = 32 },
        });
        shape.Width.SetKeyFrameAnimation(animation);
        element.AddObject(new RectShape());
        CoreSerializer.StoreToUri(element, element.Uri!);

        JsonObject json = JsonNode.Parse(File.ReadAllText(elementPath))!.AsObject();
        JsonObject keyFrameJson = FindObjectWithProperty(json, nameof(KeyFrame.Easing))!;
        keyFrameJson[nameof(KeyFrame.Easing)] = "[Missing.Assembly]Missing.Namespace:MissingEasing";
        json[nameof(Element.Objects)]!.AsArray()[1]!.AsObject()["$type"]
            = "[Beutl.Engine]Beutl.Graphics.Shapes:MissingShape";
        File.WriteAllText(elementPath, json.ToJsonString());
        byte[] originalBytes = File.ReadAllBytes(elementPath);

        Scene recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element recoveredElement = recovered.Children.Single();
        var recoveredShape = (RectShape)recoveredElement.Objects[0];
        var recoveredAnimation = (KeyFrameAnimation<float>)recoveredShape.Width.GetKeyFrameAnimation()!;
        Assert.That(recoveredElement.Objects[1], Is.InstanceOf<IFallback>());

        recoveredElement.Objects[1] = new RectShape();
        SuppressedStorageSource? blocked = SceneRecovery.TryResumeElementPersistence(recoveredElement);
        recoveredAnimation.KeyFrames.Single().Easing.Value = new SplineEasing();
        SuppressedStorageSource? resumed = SceneRecovery.TryResumeElementPersistence(recoveredElement);
        CoreSerializer.StoreToUri(recovered, sceneUri);

        Assert.Multiple(() =>
        {
            Assert.That(blocked, Is.Null);
            Assert.That(recoveredAnimation.KeyFrames.Single().Easing.Value, Is.InstanceOf<SplineEasing>());
            Assert.That(resumed, Is.Not.Null);
            Assert.That(resumed!.HasNonFallbackIncidents, Is.True);
            Assert.That(recoveredElement.SuppressedStorageSource, Is.Null);
            Assert.That(recoveredElement.Objects.OfType<IFallback>(), Is.Empty);
            Assert.That(File.ReadAllBytes(elementPath), Is.Not.EqualTo(originalBytes));
        });
    }

    [TestCase("$type")]
    public void Restore_UnresolvableTopLevelType_UsesTypeNotFoundReason(string discriminatorKey)
    {
        const string MissingType = "[Missing.Assembly]Missing.Namespace:MissingElement";
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        File.WriteAllText(
            elementPath,
            $$"""{"{{discriminatorKey}}":"{{MissingType}}","Id":"{{Guid.NewGuid()}}"}""");

        Element recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single();
        var fallback = (IFallback)recovered.Objects.Single();

        Assert.Multiple(() =>
        {
            Assert.That(fallback.Reason, Is.EqualTo(FallbackReason.TypeNotFound));
            Assert.That(fallback.ErrorMessage, Is.Null);
            Assert.That(fallback.Json!["$type"]!.GetValue<string>(), Is.EqualTo(MissingType));
        });
    }

    [TestCase("{ this is not valid JSON")]
    [TestCase("""{"Id":"00000000-0000-0000-0000-000000000000","Objects":[""")]
    [TestCase("""[{"Id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}]""")]
    public void Restore_ElementWithoutAdoptableId_UsesStableNonEmptyId(string content)
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        var innerId = new Guid("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        File.WriteAllText(elementPath, content);

        Guid first = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single().Id.Value;
        Guid second = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single().Id.Value;

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Not.EqualTo(innerId));
            Assert.That(first, Is.Not.EqualTo(Guid.Empty));
            Assert.That(second, Is.EqualTo(first));
        });
    }

    [TestCase("""{"\u0049d":"\u0061aaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","$type":"[Missing.Assembly]Missing.Namespace:Element"}""", "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")]
    [TestCase("""{"\u0049d":"\u0061aaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","Objects":[""", "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")]
    [TestCase("""{"Objects":[{"Id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}],"Id":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb","Broken":[""", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")]
    public void Restore_UnreadableElementAdoptsItsTopLevelId(string content, string expectedId)
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        File.WriteAllText(elementPath, content);

        Element recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single();

        Assert.That(recovered.Id.Value, Is.EqualTo(new Guid(expectedId)));
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void Restore_MalformedBomEncodedElementAdoptsTopLevelIdAndPreservesBytes(
        bool utf32,
        bool bigEndian)
    {
        Guid expectedId = Guid.NewGuid();
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        Encoding encoding = utf32
            ? new UTF32Encoding(bigEndian, byteOrderMark: true, throwOnInvalidCharacters: true)
            : new UnicodeEncoding(bigEndian, byteOrderMark: true, throwOnInvalidBytes: true);
        byte[] encodedText = encoding.GetBytes($$"""{"Id":"{{expectedId}}","Objects":[""");
        byte[] rawBytes = encoding.GetPreamble().Concat(encodedText).ToArray();
        File.WriteAllBytes(elementPath, rawBytes);

        Element recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single();
        CoreSerializer.StoreToUri(recovered, recovered.Uri!);

        Assert.Multiple(() =>
        {
            Assert.That(recovered.Id.Value, Is.EqualTo(expectedId));
            Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(rawBytes));
        });
    }

    [Test]
    public void Restore_MalformedElementWithOnlyNestedId_DoesNotAdoptIt()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        var nestedId = new Guid("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        File.WriteAllText(
            elementPath,
            $$"""{"Objects":[{"Id":"{{nestedId}}"}],"Broken":[""");

        Guid recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single().Id.Value;

        Assert.Multiple(() =>
        {
            Assert.That(recovered, Is.Not.EqualTo(nestedId));
            Assert.That(recovered, Is.Not.EqualTo(Guid.Empty));
        });
    }

    [Test]
    public void Restore_TrailingRootId_DoesNotOverridePathDerivedId()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        File.WriteAllText(elementPath, "{ this is not valid JSON");
        Guid pathDerivedId = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single().Id.Value;
        var trailingId = new Guid("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        File.WriteAllText(elementPath, $$"""{} {"Id":"{{trailingId}}"}""");

        Guid first = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single().Id.Value;
        Guid second = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single().Id.Value;

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(pathDerivedId));
            Assert.That(first, Is.Not.EqualTo(trailingId));
            Assert.That(second, Is.EqualTo(first));
        });
    }

    [TestCase("""{"$type":"[Beutl.Engine]Beutl.Graphics.Shapes:RectShape","Id":"85f4d478-e16d-4cb1-ab71-ee1a90a03fe0"}""")]
    [TestCase("""{"$type":"x","Id":"85f4d478-e16d-4cb1-ab71-ee1a90a03fe0"}""")]
    [TestCase("""{"$type":"[NoSuchAssembly]Ns:Foo<[System.Private.CoreLib]System:Int32>","Id":"85f4d478-e16d-4cb1-ab71-ee1a90a03fe0"}""")]
    [TestCase("""{"$type":"[Beutl.ProjectSystem]:Scene","Id":"85f4d478-e16d-4cb1-ab71-ee1a90a03fe0","Elements":{"Include":["element.belm"]}}""")]
    public void Restore_UnreadableElementDiscriminator_RecoversInsteadOfFailing(string content)
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        File.WriteAllText(elementPath, content);
        byte[] originalBytes = File.ReadAllBytes(elementPath);

        Scene recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        CoreSerializer.StoreToUri(recovered, sceneUri);

        Assert.Multiple(() =>
        {
            Assert.That(recovered.Children.Single().IsEnabled.Value, Is.False);
            Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(originalBytes));
        });
    }

    [TestCase(typeof(IOExceptionElement), TypeArgs = new[] { typeof(IOException) })]
    [TestCase(typeof(FatalElement), TypeArgs = new[] { typeof(AccessViolationException) })]
    public void Restore_ElementConstructorFailure_PropagatesWrappedFailure<TException>(Type elementType)
        where TException : Exception
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        var json = new JsonObject
        {
            ["$type"] = TypeFormat.ToString(elementType),
            [nameof(CoreObject.Id)] = Guid.NewGuid().ToString(),
        };
        File.WriteAllText(elementPath, json.ToJsonString());

        Exception? exception = Assert.Catch(() => CoreSerializer.RestoreFromUri<Scene>(sceneUri));

        Assert.That(exception, Is.Not.Null);
        Assert.That(Beutl.Utilities.ExceptionHelpers.Find<TException>(exception!), Is.Not.Null);
    }

    [Test]
    public void Restore_ElementConstructorMissingAssembly_RecoversFallback()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        var json = new JsonObject
        {
            ["$type"] = TypeFormat.ToString(typeof(MissingAssemblyElement)),
            [nameof(CoreObject.Id)] = Guid.NewGuid().ToString(),
        };
        File.WriteAllText(elementPath, json.ToJsonString());

        Element recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single();

        Assert.Multiple(() =>
        {
            Assert.That(recovered.IsEnabled.Value, Is.False);
            Assert.That(recovered.Objects, Has.One.InstanceOf<IFallback>());
            Assert.That(recovered.SuppressedStorageSource, Is.Not.Null);
        });
    }

    [Test]
    public void Restore_NestedSceneDiscriminatorWithSelfInclude_RecoversWithoutRecursing()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        JsonObject elementJson = JsonNode.Parse(File.ReadAllText(elementPath))!.AsObject();
        elementJson[nameof(Element.Objects)] = new JsonArray(new JsonObject
        {
            ["$type"] = "[Beutl.ProjectSystem]:Scene",
            [nameof(CoreObject.Uri)] = "element.belm",
            ["Elements"] = new JsonObject
            {
                ["Include"] = new JsonArray("element.belm"),
            },
        });
        File.WriteAllText(elementPath, elementJson.ToJsonString());

        Scene recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        var fallback = (CoreObject)recovered.Children.Single().Objects.Single();
        CoreSerializer.StoreToUri(recovered, sceneUri);
        JsonObject saved = JsonNode.Parse(File.ReadAllText(elementPath))!.AsObject();
        Scene reopened = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        // The fallback saves the object as it was read, except that an object read without an Id keeps the one it
        // was given, so the element is not protected and the next read recovers it the same way.
        JsonObject expected = elementJson[nameof(Element.Objects)]!.AsArray()[0]!.DeepClone().AsObject();
        expected[nameof(CoreObject.Id)] = fallback.Id.Value.ToString();

        Assert.Multiple(() =>
        {
            Assert.That(fallback, Is.InstanceOf<IFallback>());
            Assert.That(recovered.Children.Single().SuppressedStorageSource, Is.Null);
            Assert.That(JsonNode.DeepEquals(saved[nameof(Element.Objects)]!.AsArray()[0], expected), Is.True);
            Assert.That(reopened.Children.Single().Objects.Single(), Is.InstanceOf<IFallback>());
            Assert.That(reopened.Children.Single().Objects.Single().Id.Value, Is.EqualTo(fallback.Id.Value));
        });
    }

    [Test]
    public void DeserializeFromJsonObject_UnassignableDiscriminatorUsesFallback()
    {
        var json = new JsonObject
        {
            ["$type"] = "[Beutl.ProjectSystem]:Scene",
        };

        object restored = CoreSerializer.DeserializeFromJsonObject(json, typeof(EngineObject));

        Assert.That(restored, Is.InstanceOf<IFallback>());
    }

    [Test]
    public void SaveAs_PreservesBomAndNonUtf8SidecarBytes()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        byte[] corruptBytes =
        [
            0xEF, 0xBB, 0xBF,
            .. "{\"Id\":\"85f4d478-e16d-4cb1-ab71-ee1a90a03fe0\",\"Objects\":["u8,
            0xFF, 0xFE, 0x00,
        ];
        File.WriteAllBytes(elementPath, corruptBytes);

        Element recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single();
        string rehomedPath = Path.Combine(_root, "rehomed", Path.GetFileName(elementPath));
        CoreSerializer.StoreToUri(recovered, new Uri(rehomedPath));

        Assert.Multiple(() =>
        {
            Assert.That(recovered.Id.Value, Is.EqualTo(new Guid("85f4d478-e16d-4cb1-ab71-ee1a90a03fe0")));
            Assert.That(File.ReadAllBytes(rehomedPath), Is.EqualTo(corruptBytes));
            Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(corruptBytes));
            Assert.That(
                Directory.GetFiles(
                    Path.GetDirectoryName(rehomedPath)!,
                    $"{Path.GetFileName(rehomedPath)}.*.tmp"),
                Is.Empty);
        });
    }

    [Test]
    public void StoreToUri_AfterRehome_RecreatesMissingProtectedSource()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        byte[] corruptBytes = WriteMalformedElement(elementPath);

        Element recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single();
        string rehomedPath = Path.Combine(_root, "rehomed", Path.GetFileName(elementPath));
        CoreSerializer.StoreToUri(recovered, new Uri(rehomedPath));

        // A failed multi-file save-as rolls Uri back to the original; the next ordinary save must
        // still treat the original sidecar as the protected source, not a rehome target.
        File.Delete(elementPath);
        CoreSerializer.StoreToUri(recovered, new Uri(elementPath));

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(elementPath), Is.True);
            Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(corruptBytes));
            Assert.That(File.ReadAllBytes(rehomedPath), Is.EqualTo(corruptBytes));
        });
    }

    [Test]
    public void StoreToUri_LeavesExternallyRepairedSourceSidecarUntouched()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        byte[] corruptBytes = "{\"Objects\":["u8.ToArray();
        File.WriteAllBytes(elementPath, corruptBytes);

        Element recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single();
        byte[] repairedBytes = "{\"Objects\":[]}"u8.ToArray();
        File.WriteAllBytes(elementPath, repairedBytes);

        CoreSerializer.StoreToUri(recovered, recovered.Uri!);

        Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(repairedBytes));
    }

    [Test]
    public void StoreToUri_RecoveredElementNonFileDestinationMatchesNormalFailure()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        File.WriteAllText(elementPath, "{ this is not valid JSON");
        Element recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single();
        var destination = new Uri("https://example.com/element.belm");

        JsonException normalException = Assert.Throws<JsonException>(
            () => CoreSerializer.StoreToUri(new Element(), destination))!;
        JsonException recoveredException = Assert.Throws<JsonException>(
            () => CoreSerializer.StoreToUri(recovered, destination))!;

        Assert.That(recoveredException.GetType(), Is.EqualTo(normalException.GetType()));
    }

    [Test]
    public void Restore_NonStringDiscriminator_RecoversInsteadOfLoadingLegacyDefault()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        File.WriteAllText(
            elementPath,
            """{"$type":123,"Id":"85f4d478-e16d-4cb1-ab71-ee1a90a03fe0"}""");
        byte[] originalBytes = File.ReadAllBytes(elementPath);

        Scene recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        CoreSerializer.StoreToUri(recovered, sceneUri);

        Assert.Multiple(() =>
        {
            Assert.That(recovered.Children.Single().IsEnabled.Value, Is.False);
            Assert.That(
                recovered.Children.Single().Id.Value,
                Is.EqualTo(new Guid("85f4d478-e16d-4cb1-ab71-ee1a90a03fe0")));
            Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(originalBytes));
        });
    }

    [Test]
    public void Restore_InvalidElementScalarValue_RecoversInsteadOfFailing()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        JsonObject json = JsonNode.Parse(File.ReadAllText(elementPath))!.AsObject();
        json[nameof(Element.AccentColor)] = "not-a-color";
        File.WriteAllText(elementPath, json.ToJsonString());
        byte[] originalBytes = File.ReadAllBytes(elementPath);

        Scene recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        CoreSerializer.StoreToUri(recovered, sceneUri);

        Assert.Multiple(() =>
        {
            Assert.That(recovered.Children.Single().IsEnabled.Value, Is.False);
            Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(originalBytes));
        });
    }

    [Test]
    public void Restore_IdlessFallbackOutsideHierarchy_ProjectsRuntimeIdAndPreservesSidecarBytes()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        Scene loaded = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element loadedElement = loaded.Children.Single();
        var shape = (RectShape)loadedElement.Objects.Single();
        shape.Transform.Value = new RotationTransform();
        CoreSerializer.StoreToUri(loadedElement, loadedElement.Uri!);

        JsonObject json = JsonNode.Parse(File.ReadAllText(elementPath))!.AsObject();
        JsonObject transformJson = BreakTransformType(json, "Transformation");
        transformJson.Remove(nameof(CoreObject.Id));
        AddUnreadableEasing(json[nameof(Element.Objects)]!.AsArray()[0]!.AsObject());
        File.WriteAllText(elementPath, json.ToJsonString());
        byte[] originalBytes = File.ReadAllBytes(elementPath);

        Scene recovered = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        var recoveredShape = (RectShape)recovered.Children.Single().Objects.Single();
        var fallback = (IFallback)recoveredShape.Transform.Value!;
        var fallbackObject = (CoreObject)fallback;
        CoreSerializer.StoreToUri(recovered, sceneUri);

        Assert.Multiple(() =>
        {
            Assert.That(fallback.Json![nameof(CoreObject.Id)]!.GetValue<string>(),
                Is.EqualTo(fallbackObject.Id.Value.ToString()));
            Assert.That(File.ReadAllBytes(elementPath), Is.EqualTo(originalBytes));
        });
    }

    [Test]
    public void Restore_DuplicateTopLevelId_YieldsToTheHealthyElement()
    {
        var sceneUri = new Uri(Path.Combine(_root, "scene.scene"));
        string element1Path = Path.Combine(_root, "element1.belm");
        string element2Path = Path.Combine(_root, "element2.belm");
        var scene = new Scene(64, 64, "Scene") { Uri = sceneUri };
        scene.Children.Add(new Element
        {
            Name = { Value = "One" },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(element1Path),
        });
        scene.Children.Add(new Element
        {
            Name = { Value = "Two" },
            Start = { Value = MediaTime.FromSeconds(1) },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(element2Path),
        });
        Guid healthyId = scene.Children[0].Id.Value;
        CoreSerializer.StoreToUri(scene, sceneUri);
        File.WriteAllText(element2Path, $$"""{"Id":"{{healthyId}}","Objects":[""");

        Scene firstLoad = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Scene secondLoad = CoreSerializer.RestoreFromUri<Scene>(sceneUri);

        Element healthy = firstLoad.Children.Single(c => c.Name.Value == "One");
        Element corrupt = firstLoad.Children.Single(c => c.Name.Value != "One");
        Element corruptAgain = secondLoad.Children.Single(c => c.Name.Value != "One");
        Assert.Multiple(() =>
        {
            Assert.That(healthy.Id.Value, Is.EqualTo(healthyId));
            Assert.That(corrupt.Id.Value, Is.Not.EqualTo(healthyId));
            Assert.That(corrupt.Id.Value, Is.Not.EqualTo(Guid.Empty));
            Assert.That(corruptAgain.Id.Value, Is.EqualTo(corrupt.Id.Value));
        });
    }

    [Test]
    public void Restore_RecoveredElementIdWinsOwnDescendantAndPreservesGroup()
    {
        (Uri sceneUri, string[] elementPaths) =
            CreatePersistedSceneWithElements("recovered.belm", "healthy.belm");
        Scene source = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element recoveredSource = source.Children.Single(child => child.Uri!.LocalPath == elementPaths[0]);
        Element healthySource = source.Children.Single(child => child.Uri!.LocalPath == elementPaths[1]);
        Guid contestedId = recoveredSource.Id.Value;
        var recoveredShapeSource = (RectShape)recoveredSource.Objects.Single();
        recoveredShapeSource.Transform.Value = new RotationTransform { Id = { Value = contestedId } };
        source.Groups.Add(ImmutableHashSet.Create(contestedId, healthySource.Id.Value));
        CoreSerializer.StoreToUri(source, sceneUri);

        JsonObject json = JsonNode.Parse(File.ReadAllText(elementPaths[0]))!.AsObject();
        json[nameof(CoreObject.Id)] = contestedId.ToString();
        JsonObject transformJson = BreakTransformType(json, nameof(RotationTransform));
        transformJson[nameof(CoreObject.Id)] = contestedId.ToString();
        AddUnreadableEasing(json[nameof(Element.Objects)]!.AsArray()[0]!.AsObject());
        File.WriteAllText(elementPaths[0], json.ToJsonString());

        Scene firstLoad = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element firstRecovered = firstLoad.Children.Single(child => child.Uri!.LocalPath == elementPaths[0]);
        Guid firstDescendantId = ((CoreObject)GetTransformFallback(firstLoad, elementPaths[0])).Id.Value;
        CoreSerializer.StoreToUri(firstLoad, sceneUri);

        Scene secondLoad = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element secondRecovered = secondLoad.Children.Single(child => child.Uri!.LocalPath == elementPaths[0]);
        Guid secondDescendantId = ((CoreObject)GetTransformFallback(secondLoad, elementPaths[0])).Id.Value;

        Assert.Multiple(() =>
        {
            Assert.That(firstRecovered.Id.Value, Is.EqualTo(contestedId));
            Assert.That(secondRecovered.Id.Value, Is.EqualTo(contestedId));
            Assert.That(firstDescendantId, Is.Not.EqualTo(contestedId));
            Assert.That(secondDescendantId, Is.EqualTo(firstDescendantId));
            Assert.That(firstLoad.Groups, Has.Count.EqualTo(1));
            Assert.That(firstLoad.Groups.Single(),
                Is.EqualTo(ImmutableHashSet.Create(contestedId, healthySource.Id.Value)));
            Assert.That(secondLoad.Groups, Has.Count.EqualTo(1));
            Assert.That(secondLoad.Groups.Single(),
                Is.EqualTo(ImmutableHashSet.Create(contestedId, healthySource.Id.Value)));
        });
    }

    [Test]
    public void Restore_TopLevelIdMatchingSceneId_IsReassignedStably()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        Guid sceneId = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Id.Value;
        File.WriteAllText(elementPath, $$"""{"Id":"{{sceneId}}","Objects":[""");

        Guid first = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single().Id.Value;
        Guid second = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single().Id.Value;

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Not.EqualTo(sceneId));
            Assert.That(first, Is.Not.EqualTo(Guid.Empty));
            Assert.That(second, Is.EqualTo(first));
        });
    }

    [Test]
    public void Restore_TopLevelIdMatchingTimelineLayerId_IsReassignedStably()
    {
        (Uri sceneUri, string elementPath) = CreatePersistedScene();
        Scene source = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        var layer = new TimelineLayer { Id = { Value = Guid.NewGuid() }, ZIndex = { Value = 1 } };
        source.Layers.Add(layer);
        CoreSerializer.StoreToUri(source, sceneUri);
        File.WriteAllText(elementPath, $$"""{"Id":"{{layer.Id.Value}}","Objects":[""");

        Scene firstLoad = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Scene secondLoad = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Guid first = firstLoad.Children.Single().Id.Value;
        Guid second = secondLoad.Children.Single().Id.Value;

        Assert.Multiple(() =>
        {
            Assert.That(firstLoad.Layers.Single().Id.Value, Is.EqualTo(layer.Id.Value));
            Assert.That(first, Is.Not.EqualTo(layer.Id.Value));
            Assert.That(first, Is.Not.EqualTo(Guid.Empty));
            Assert.That(second, Is.EqualTo(first));
        });
    }

    [Test]
    public void Restore_TopLevelIdMatchingHealthyDescendantId_IsReassignedStably()
    {
        (Uri sceneUri, string[] elementPaths) =
            CreatePersistedSceneWithElements("healthy.belm", "recovered.belm");
        Scene original = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Guid descendantId = original.Children
            .Single(child => child.Uri!.LocalPath == elementPaths[0])
            .Objects
            .Single()
            .Id.Value;
        File.WriteAllText(
            elementPaths[1],
            $$"""{"Id":"{{descendantId}}","Objects":[""");

        Guid first = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children
            .Single(child => child.Uri!.LocalPath == elementPaths[1])
            .Id.Value;
        Guid second = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children
            .Single(child => child.Uri!.LocalPath == elementPaths[1])
            .Id.Value;

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.Not.EqualTo(descendantId));
            Assert.That(first, Is.Not.EqualTo(Guid.Empty));
            Assert.That(second, Is.EqualTo(first));
        });
    }

    [Test]
    public void Restore_RecoveredElementsSharingTopLevelId_AreAssignedStableUniqueIdsByPath()
    {
        (Uri sceneUri, string[] elementPaths) =
            CreatePersistedSceneWithElements("a.belm", "b.belm");
        var contestedId = new Guid("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        foreach (string elementPath in elementPaths)
        {
            File.WriteAllText(elementPath, $$"""{"Id":"{{contestedId}}","Objects":[""");
        }

        Dictionary<string, Guid> first = GetIdsBySidecarName(
            CoreSerializer.RestoreFromUri<Scene>(sceneUri));
        Dictionary<string, Guid> second = GetIdsBySidecarName(
            CoreSerializer.RestoreFromUri<Scene>(sceneUri));

        Assert.Multiple(() =>
        {
            Assert.That(first.Values, Is.Unique);
            Assert.That(second.Values, Is.Unique);
            Assert.That(first["a.belm"], Is.EqualTo(contestedId));
            Assert.That(first["b.belm"], Is.Not.EqualTo(contestedId));
            Assert.That(second["a.belm"], Is.EqualTo(first["a.belm"]));
            Assert.That(second["b.belm"], Is.EqualTo(first["b.belm"]));
        });
    }

    [Test]
    public void Restore_RecoveredReplacementIdCollision_DerivesStableUniqueCandidate()
    {
        (Uri sceneUri, string[] elementPaths) =
            CreatePersistedSceneWithElements("a.belm", "b.belm");
        string aPath = elementPaths[0];
        string bPath = elementPaths[1];
        File.WriteAllText(bPath, "{ this is not valid JSON");

        Guid bPathId = GetIdsBySidecarName(
            CoreSerializer.RestoreFromUri<Scene>(sceneUri))["b.belm"];
        File.WriteAllText(aPath, $$"""{"Id":"{{bPathId}}","Objects":[""");

        Dictionary<string, Guid> first = GetIdsBySidecarName(
            CoreSerializer.RestoreFromUri<Scene>(sceneUri));
        Dictionary<string, Guid> second = GetIdsBySidecarName(
            CoreSerializer.RestoreFromUri<Scene>(sceneUri));

        Assert.Multiple(() =>
        {
            Assert.That(first.Values, Is.Unique);
            Assert.That(second.Values, Is.Unique);
            Assert.That(first["a.belm"], Is.EqualTo(bPathId));
            Assert.That(first["b.belm"], Is.Not.EqualTo(bPathId));
            Assert.That(second["a.belm"], Is.EqualTo(first["a.belm"]));
            Assert.That(second["b.belm"], Is.EqualTo(first["b.belm"]));
        });
    }

    [Test]
    public void Restore_MalformedSubdirectoryElementIdUsesForwardSlashRelativePath()
    {
        (Uri sceneUri, string[] elementPaths) =
            CreatePersistedSceneWithElements(Path.Combine("subdirectory", "clip.belm"));
        File.WriteAllText(elementPaths[0], "{ this is not valid JSON");

        Guid first = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single().Id.Value;
        Guid second = CoreSerializer.RestoreFromUri<Scene>(sceneUri).Children.Single().Id.Value;

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.EqualTo(new Guid("b23f930b-40c4-51ca-a013-59c3c3798f02")));
            Assert.That(second, Is.EqualTo(first));
            Assert.That(first, Is.Not.EqualTo(new Guid("10a2473b-45a8-5459-a5e2-9ea28f691f53")));
        });
    }

    [Test]
    public void Restore_PersistedRecoveredRemapSurvivesClaimantRemoval()
    {
        (Uri sceneUri, string[] elementPaths) =
            CreatePersistedSceneWithElements("healthy.belm", "recovered.belm");
        Scene original = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element healthy = original.Children.Single(child => child.Uri!.LocalPath == elementPaths[0]);
        File.WriteAllText(
            elementPaths[1],
            $$"""{"Id":"{{healthy.Id.Value}}","Objects":[""");

        Scene recoveredScene = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element recovered = recoveredScene.Children.Single(child => child.Uri!.LocalPath == elementPaths[1]);
        Guid remappedId = recovered.Id.Value;
        CoreSerializer.StoreToUri(recoveredScene, sceneUri);

        JsonObject persistedScene = JsonNode.Parse(File.ReadAllText(sceneUri.LocalPath))!.AsObject();
        JsonObject persistedIds = persistedScene["RecoveredElementIds"]!.AsObject();
        recoveredScene.RemoveChild(
            recoveredScene.Children.Single(child => child.Uri!.LocalPath == elementPaths[0]));
        CoreSerializer.StoreToUri(recoveredScene, sceneUri);

        Scene reloaded = CoreSerializer.RestoreFromUri<Scene>(sceneUri);

        Assert.Multiple(() =>
        {
            Assert.That(remappedId, Is.Not.EqualTo(healthy.Id.Value));
            Assert.That(
                persistedIds["recovered.belm"]!.GetValue<string>(),
                Is.EqualTo(remappedId.ToString()));
            Assert.That(reloaded.Children, Has.Count.EqualTo(1));
            Assert.That(reloaded.Children.Single().Id.Value, Is.EqualTo(remappedId));
        });
    }

    [Test]
    public void Restore_RepairedElementIdMigratesPersistedGroup()
    {
        (Uri sceneUri, string[] elementPaths) =
            CreatePersistedSceneWithElements("recovered.belm", "healthy.belm");
        File.WriteAllText(elementPaths[0], "{ this is not valid JSON");

        Scene recoveredScene = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element placeholder = recoveredScene.Children.Single(
            child => child.Uri!.LocalPath == elementPaths[0]);
        Element healthy = recoveredScene.Children.Single(
            child => child.Uri!.LocalPath == elementPaths[1]);
        recoveredScene.Groups.Add(ImmutableHashSet.Create(placeholder.Id.Value, healthy.Id.Value));
        var referenceHolder = new ElementReferenceHolder();
        referenceHolder.Target.Value = new Reference<Element>(placeholder.Id.Value);
        var optionalReferenceHolder = new OptionalReferenceHolder();
        optionalReferenceHolder.Target.Value = new Optional<Reference<Element>>(
            new Reference<Element>(placeholder.Id.Value));
        referenceHolder.ExpressionTarget.Expression = new ReferenceExpression<Element?>(placeholder.Id.Value);
        healthy.AddObject(referenceHolder);
        healthy.AddObject(optionalReferenceHolder);
        CoreSerializer.StoreToUri(recoveredScene, sceneUri);

        Guid repairedId = Guid.NewGuid();
        var repaired = new Element
        {
            Id = { Value = repairedId },
            Name = { Value = "Repaired" },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(elementPaths[0]),
        };
        repaired.AddObject(new RectShape());
        CoreSerializer.StoreToUri(repaired, repaired.Uri!);

        Scene reloaded = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        // Expression evaluation resolves through the hierarchical root; give the standalone
        // scene one, as the editor and agent sessions do in production.
        var application = new BeutlApplication();
        var project = new Project();
        application.Projects.Add(project);
        project.Items.Add(reloaded);
        Element reloadedRepaired = reloaded.Children.Single(
            child => child.Uri!.LocalPath == elementPaths[0]);
        Element reloadedHealthy = reloaded.Children.Single(
            child => child.Uri!.LocalPath == elementPaths[1]);
        ElementReferenceHolder reloadedHolder = reloadedHealthy.Objects
            .OfType<ElementReferenceHolder>()
            .Single();
        Reference<Element> migratedReference = reloadedHolder.Target.Value;
        Reference<Element> migratedOptionalReference = reloadedHealthy.Objects
            .OfType<OptionalReferenceHolder>()
            .Single()
            .Target.Value.Value;
        var migratedExpression = (IReferenceExpression)reloadedHolder.ExpressionTarget.Expression!;

        Assert.Multiple(() =>
        {
            Assert.That(reloadedRepaired.Id.Value, Is.EqualTo(repairedId));
            Assert.That(reloaded.Groups, Has.Count.EqualTo(1));
            Assert.That(reloaded.Groups.Single(),
                Is.EqualTo(ImmutableHashSet.Create(repairedId, healthy.Id.Value)));
            Assert.That(migratedReference.Id, Is.EqualTo(repairedId));
            Assert.That(migratedReference.Value, Is.SameAs(reloadedRepaired));
            Assert.That(migratedOptionalReference.Id, Is.EqualTo(repairedId));
            Assert.That(migratedOptionalReference.Value, Is.SameAs(reloadedRepaired));
            Assert.That(migratedExpression.ObjectId, Is.EqualTo(repairedId));
            Assert.That(
                reloadedHolder.ExpressionTarget.Evaluate(CompositionContext.Default),
                Is.SameAs(reloadedRepaired));
        });
    }

    [Test]
    public void Restore_RepairedElementIdCollisionPreservesPlaceholderIdentity()
    {
        (Uri sceneUri, string[] elementPaths) =
            CreatePersistedSceneWithElements("claimant.belm", "repaired.belm");
        Scene source = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element claimant = source.Children.Single(child => child.Uri!.LocalPath == elementPaths[0]);
        File.WriteAllText(elementPaths[1], "{ this is not valid JSON");

        Scene recoveredScene = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element placeholder = recoveredScene.Children.Single(
            child => child.Uri!.LocalPath == elementPaths[1]);
        Element recoveredClaimant = recoveredScene.Children.Single(
            child => child.Uri!.LocalPath == elementPaths[0]);
        Guid placeholderId = placeholder.Id.Value;
        recoveredScene.Groups.Add(ImmutableHashSet.Create(claimant.Id.Value, placeholderId));
        var referenceHolder = new ElementReferenceHolder();
        referenceHolder.Target.Value = new Reference<Element>(placeholderId);
        recoveredClaimant.AddObject(referenceHolder);
        CoreSerializer.StoreToUri(recoveredScene, sceneUri);

        var repaired = new Element
        {
            Id = { Value = claimant.Id.Value },
            Name = { Value = "Repaired" },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(elementPaths[1]),
        };
        repaired.AddObject(new RectShape());
        CoreSerializer.StoreToUri(repaired, repaired.Uri!);

        Scene reloaded = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element reloadedClaimant = reloaded.Children.Single(
            child => child.Uri!.LocalPath == elementPaths[0]);
        Element reloadedRepaired = reloaded.Children.Single(
            child => child.Uri!.LocalPath == elementPaths[1]);
        Reference<Element> reloadedReference = reloadedClaimant.Objects
            .OfType<ElementReferenceHolder>()
            .Single()
            .Target.Value;

        Assert.Multiple(() =>
        {
            Assert.That(reloaded.Children.Select(static child => child.Id.Value), Is.Unique);
            Assert.That(reloadedClaimant.Id.Value, Is.EqualTo(claimant.Id.Value));
            Assert.That(reloadedRepaired.Id.Value, Is.EqualTo(placeholderId));
            Assert.That(reloaded.Groups.Single(),
                Is.EqualTo(ImmutableHashSet.Create(claimant.Id.Value, placeholderId)));
            Assert.That(reloadedReference.Id, Is.EqualTo(placeholderId));
            Assert.That(reloadedReference.Value, Is.SameAs(reloadedRepaired));
        });
    }

    [Test]
    public void Restore_RepairedDescendantIdCollisionPreservesPlaceholderIdentity()
    {
        (Uri sceneUri, string[] elementPaths) =
            CreatePersistedSceneWithElements("claimant.belm", "repaired.belm");
        Scene source = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element claimant = source.Children.Single(child => child.Uri!.LocalPath == elementPaths[0]);
        Element repairedSource = source.Children.Single(child => child.Uri!.LocalPath == elementPaths[1]);
        var claimantShape = (RectShape)claimant.Objects.Single();
        var repairedShape = (RectShape)repairedSource.Objects.Single();
        var claimantTransform = new RotationTransform();
        claimantShape.Transform.Value = claimantTransform;
        repairedShape.Transform.Value = new RotationTransform { Id = { Value = claimantTransform.Id.Value } };
        CoreSerializer.StoreToUri(claimant, claimant.Uri!);
        CoreSerializer.StoreToUri(repairedSource, repairedSource.Uri!);

        JsonObject json = JsonNode.Parse(File.ReadAllText(elementPaths[1]))!.AsObject();
        BreakTransformType(json, "RotationTransform");
        AddUnreadableEasing(json[nameof(Element.Objects)]!.AsArray()[0]!.AsObject());
        File.WriteAllText(elementPaths[1], json.ToJsonString());

        Scene recoveredScene = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element recoveredClaimant = recoveredScene.Children.Single(
            child => child.Uri!.LocalPath == elementPaths[0]);
        Guid placeholderId = ((CoreObject)GetTransformFallback(recoveredScene, elementPaths[1])).Id.Value;
        var referenceHolder = new TransformReferenceHolder();
        referenceHolder.Target.Value = new Reference<Transform>(placeholderId);
        recoveredClaimant.AddObject(referenceHolder);
        CoreSerializer.StoreToUri(recoveredScene, sceneUri);

        var repaired = new Element
        {
            Id = { Value = repairedSource.Id.Value },
            Name = { Value = "Repaired" },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(elementPaths[1]),
        };
        var healthyShape = new RectShape();
        healthyShape.Transform.Value = new RotationTransform { Id = { Value = claimantTransform.Id.Value } };
        repaired.AddObject(healthyShape);
        CoreSerializer.StoreToUri(repaired, repaired.Uri!);

        Scene reloaded = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element reloadedClaimant = reloaded.Children.Single(
            child => child.Uri!.LocalPath == elementPaths[0]);
        Element reloadedRepaired = reloaded.Children.Single(
            child => child.Uri!.LocalPath == elementPaths[1]);
        Transform reloadedClaimantTransform = ((RectShape)reloadedClaimant.Objects
            .OfType<RectShape>()
            .Single()).Transform.Value!;
        Transform reloadedRepairedTransform = ((RectShape)reloadedRepaired.Objects
            .OfType<RectShape>()
            .Single()).Transform.Value!;
        Reference<Transform> reloadedReference = reloadedClaimant.Objects
            .OfType<TransformReferenceHolder>()
            .Single()
            .Target.Value;

        Assert.Multiple(() =>
        {
            Assert.That(reloadedClaimantTransform.Id.Value, Is.EqualTo(claimantTransform.Id.Value));
            Assert.That(reloadedRepairedTransform.Id.Value, Is.EqualTo(placeholderId));
            Assert.That(reloadedClaimantTransform.Id.Value, Is.Not.EqualTo(reloadedRepairedTransform.Id.Value));
            Assert.That(reloadedReference.Id, Is.EqualTo(placeholderId));
            Assert.That(reloadedReference.Value, Is.SameAs(reloadedRepairedTransform));
        });
    }

    [Test]
    public void Restore_RepairedDescendantWithNewIdMigratesPlaceholderReference()
    {
        (Uri sceneUri, string[] elementPaths) =
            CreatePersistedSceneWithElements("repaired.belm", "holder.belm");
        Scene source = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element repairedSource = source.Children.Single(child => child.Uri!.LocalPath == elementPaths[0]);
        var repairedShape = (RectShape)repairedSource.Objects.Single();
        var originalTransform = new RotationTransform();
        repairedShape.Transform.Value = originalTransform;
        CoreSerializer.StoreToUri(repairedSource, repairedSource.Uri!);

        JsonObject json = JsonNode.Parse(File.ReadAllText(elementPaths[0]))!.AsObject();
        BreakTransformType(json, "RotationTransform");
        AddUnreadableEasing(json[nameof(Element.Objects)]!.AsArray()[0]!.AsObject());
        File.WriteAllText(elementPaths[0], json.ToJsonString());

        Scene recoveredScene = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Guid placeholderId = ((CoreObject)GetTransformFallback(recoveredScene, elementPaths[0])).Id.Value;
        Element holder = recoveredScene.Children.Single(child => child.Uri!.LocalPath == elementPaths[1]);
        var referenceHolder = new TransformReferenceHolder();
        referenceHolder.Target.Value = new Reference<Transform>(placeholderId);
        holder.AddObject(referenceHolder);
        CoreSerializer.StoreToUri(recoveredScene, sceneUri);

        Guid repairedId = Guid.NewGuid();
        var repaired = new Element
        {
            Id = { Value = repairedSource.Id.Value },
            Name = { Value = "Repaired" },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(elementPaths[0]),
        };
        var healthyShape = new RectShape();
        healthyShape.Transform.Value = new RotationTransform { Id = { Value = repairedId } };
        repaired.AddObject(healthyShape);
        CoreSerializer.StoreToUri(repaired, repaired.Uri!);

        Scene reloaded = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element reloadedRepaired = reloaded.Children.Single(
            child => child.Uri!.LocalPath == elementPaths[0]);
        Element reloadedHolder = reloaded.Children.Single(
            child => child.Uri!.LocalPath == elementPaths[1]);
        Transform reloadedTransform = ((RectShape)reloadedRepaired.Objects.Single())
            .Transform.Value!;
        Reference<Transform> migratedReference = reloadedHolder.Objects
            .OfType<TransformReferenceHolder>()
            .Single()
            .Target.Value;

        Assert.Multiple(() =>
        {
            Assert.That(reloadedTransform.Id.Value, Is.EqualTo(repairedId));
            Assert.That(migratedReference.Id, Is.EqualTo(repairedId));
            Assert.That(migratedReference.Value, Is.SameAs(reloadedTransform));
        });
    }

    [Test]
    public void Restore_RepairedDescendantPathSurvivesEarlierObjectRemoval()
    {
        (Uri sceneUri, string[] elementPaths) =
            CreatePersistedSceneWithElements("repaired.belm", "holder.belm");
        Scene source = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element repairedSource = source.Children.Single(child => child.Uri!.LocalPath == elementPaths[0]);
        var firstShape = (RectShape)repairedSource.Objects.Single();
        firstShape.Transform.Value = new RotationTransform();
        var secondShape = new RectShape();
        secondShape.Transform.Value = new RotationTransform();
        repairedSource.AddObject(secondShape);
        Guid secondShapeId = secondShape.Id.Value;
        CoreSerializer.StoreToUri(repairedSource, repairedSource.Uri!);

        JsonObject json = JsonNode.Parse(File.ReadAllText(elementPaths[0]))!.AsObject();
        foreach (JsonNode? shapeNode in json[nameof(Element.Objects)]!.AsArray())
        {
            BreakTransformType(shapeNode!, "RotationTransform");
        }

        AddUnreadableEasing(json[nameof(Element.Objects)]!.AsArray()[0]!.AsObject());
        File.WriteAllText(elementPaths[0], json.ToJsonString());

        Scene recoveredScene = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Element recoveredElement = recoveredScene.Children.Single(
            child => child.Uri!.LocalPath == elementPaths[0]);
        Guid[] placeholderIds = recoveredElement.Objects
            .OfType<RectShape>()
            .Select(shape => ((CoreObject)shape.Transform.Value!).Id.Value)
            .ToArray();
        Element holder = recoveredScene.Children.Single(child => child.Uri!.LocalPath == elementPaths[1]);
        var referenceHolder = new TransformReferenceHolder();
        referenceHolder.Target.Value = new Reference<Transform>(placeholderIds[1]);
        holder.AddObject(referenceHolder);
        CoreSerializer.StoreToUri(recoveredScene, sceneUri);

        Guid repairedId = Guid.NewGuid();
        var repaired = new Element
        {
            Id = { Value = repairedSource.Id.Value },
            Name = { Value = "Repaired" },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(elementPaths[0]),
        };
        var repairedSecondShape = new RectShape { Id = { Value = secondShapeId } };
        repairedSecondShape.Transform.Value = new RotationTransform { Id = { Value = repairedId } };
        repaired.AddObject(repairedSecondShape);
        CoreSerializer.StoreToUri(repaired, repaired.Uri!);

        Scene reloaded = CoreSerializer.RestoreFromUri<Scene>(sceneUri);
        Transform reloadedTransform = ((RectShape)reloaded.Children.Single(
                child => child.Uri!.LocalPath == elementPaths[0]).Objects.Single())
            .Transform.Value!;
        Reference<Transform> migratedReference = reloaded.Children.Single(
                child => child.Uri!.LocalPath == elementPaths[1]).Objects
            .OfType<TransformReferenceHolder>()
            .Single()
