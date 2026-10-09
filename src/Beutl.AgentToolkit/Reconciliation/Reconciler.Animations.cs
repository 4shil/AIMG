using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Documents;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.JsonConverters;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Reconciliation;

public sealed partial class Reconciler
{
    private static void AddRelativeKeyFrameRangeWarnings(
        JsonObject desiredDocument,
        List<ValidationOutcome> validation)
    {
        if (desiredDocument.TryGetPropertyValue("Elements", out JsonNode? elementsNode)
            && elementsNode is JsonArray elements)
        {
            AddRelativeKeyFrameRangeWarningsForElements(elements, "$/Elements", validation);
        }
    }

    private static void AddRelativeKeyFrameRangeWarningsForElements(
        JsonArray elements,
        string path,
        List<ValidationOutcome> validation)
    {
        for (int i = 0; i < elements.Count; i++)
        {
            if (elements[i] is not JsonObject element)
            {
                continue;
            }

            string elementPath = CreateArrayItemPath(path, i, element);
            TimeSpan? elementLength = ReadTimeSpan(element, nameof(Element.Length))
                                      ?? ReadTimeSpan(element, nameof(EngineObject.Duration));
            if (elementLength is null)
            {
                continue;
            }

            string elementStart = ReadTimeSpan(element, nameof(Element.Start))?.ToString("c") ?? TimeSpan.Zero.ToString("c");
            string elementName = ReadString(element, nameof(CoreObject.Name)) ?? "(unnamed)";
            if (element.TryGetPropertyValue(nameof(Element.Objects), out JsonNode? objectsNode)
                && objectsNode is JsonArray objects)
            {
                AddRelativeKeyFrameRangeWarningsInNode(
                    objects,
                    elementLength.Value,
                    elementStart,
                    elementName,
                    $"{elementPath}/Objects",
                    validation);
            }
        }
    }

    private static void AddRelativeKeyFrameRangeWarningsInNode(
        JsonNode? node,
        TimeSpan elementLength,
        string elementStart,
        string elementName,
        string path,
        List<ValidationOutcome> validation)
    {
        if (node is JsonObject obj)
        {
            AddRelativeKeyFrameRangeWarningsForAnimation(
                obj,
                elementLength,
                elementStart,
                elementName,
                path,
                validation);

            foreach (KeyValuePair<string, JsonNode?> pair in obj)
            {
                AddRelativeKeyFrameRangeWarningsInNode(
                    pair.Value,
                    elementLength,
                    elementStart,
                    elementName,
                    $"{path}/{pair.Key}",
                    validation);
            }
        }
        else if (node is JsonArray array)
        {
            for (int i = 0; i < array.Count; i++)
            {
                JsonNode? item = array[i];
                string itemPath = item is JsonObject itemObject
                    ? CreateArrayItemPath(path, i, itemObject)
                    : $"{path}[{i}]";
                AddRelativeKeyFrameRangeWarningsInNode(
                    item,
                    elementLength,
                    elementStart,
                    elementName,
                    itemPath,
                    validation);
            }
        }
    }

    private static void AddRelativeKeyFrameRangeWarningsForAnimation(
        JsonObject animation,
        TimeSpan elementLength,
        string elementStart,
        string elementName,
        string path,
        List<ValidationOutcome> validation)
    {
        // A merge-patched shorthand can retain the previous long-form KeyFrames member beside $kf.
        // Expand first so the new shorthand envelope wins, matching DeclarativeDocumentApplier.
        JsonObject normalized = KeyFrameShorthand.IsShorthand(animation)
            ? KeyFrameShorthand.Expand(animation, typeof(object))
            : animation;
        if (!normalized.TryGetPropertyValue(nameof(IKeyFrameAnimation.KeyFrames), out JsonNode? keyFramesNode)
            || keyFramesNode is not JsonArray keyFrames
            || ReadBool(normalized, nameof(IKeyFrameAnimation.UseGlobalClock)) == true)
        {
            return;
        }

        for (int i = 0; i < keyFrames.Count; i++)
        {
            if (keyFrames[i] is not JsonObject keyFrame
                || ReadTimeSpan(keyFrame, nameof(KeyFrame.KeyTime)) is not { } keyTime
                || (keyTime >= TimeSpan.Zero && keyTime <= elementLength))
            {
                continue;
            }

            string keyFramePath = CreateArrayItemPath($"{path}/KeyFrames", i, keyFrame);
            string lengthText = elementLength.ToString("c");
            string message = $"UseGlobalClock=false keyframe at '{keyFramePath}' has KeyTime '{keyTime:c}' outside Element '{elementName}' local range '00:00:00'..'{lengthText}' (Element Start '{elementStart}', Length '{lengthText}').";
            string hint = "For UseGlobalClock=false, KeyTime is local to the owning timeline element. Use 00:00:00..Element.Length, or set UseGlobalClock=true when the KeyTime values are scene timeline times.";
            validation.Add(ValidationOutcome.Warning(keyTime.ToString("c"), message, options: null, hint));
        }
    }

    private static string CreateArrayItemPath(string path, int index, JsonObject obj)
    {
        return CollectionReconciler.TryGetId(obj, out Guid id)
            ? $"{path}[Id={id}]"
            : $"{path}[{index}]";
    }

    private static string? ReadString(JsonObject obj, string propertyName)
    {
        return obj.TryGetPropertyValue(propertyName, out JsonNode? node)
               && node?.GetValueKind() == JsonValueKind.String
            ? node.GetValue<string>()
            : null;
    }

    private static bool? ReadBool(JsonObject obj, string propertyName)
    {
        if (!obj.TryGetPropertyValue(propertyName, out JsonNode? node) || node is null)
        {
            return null;
        }

        return node.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(node.GetValue<string>(), out bool value) => value,
            _ => null
        };
    }

    // A time of the document: a TimeSpan string, or a text of seconds. A number is seconds in the document of an agent's
    // edit; where the edit holds flick counts, as a duplicate does, it is not read as a time here.
    private static TimeSpan? ReadTimeSpan(JsonObject obj, string propertyName)
    {
        if (!obj.TryGetPropertyValue(propertyName, out JsonNode? node)
            || node is null
            || (node.GetValueKind() == JsonValueKind.Number && !MediaTimeJsonConverter.ReadsNumbersAsSeconds))
        {
            return null;
        }

        return AgentTime.TryRead(node, out TimeSpan value) ? value : null;
    }

    // A base field holds only a value and takes no animation.
    private static IProperty? FindAnimationTarget(EngineObject engineObject, string propertyName)
        => engineObject.Properties.FirstOrDefault(
            property => property.Name == propertyName && !engineObject.IsBaseField(property));

    private static bool ExpandAnimationShorthand(ObjectLookup sandbox, JsonNode? node)
    {
        bool expanded = false;
        if (node is JsonObject obj)
        {
            if (CollectionReconciler.TryGetId(obj, out Guid id)
                && sandbox.Find(id) is EngineObject engineObject)
            {
                expanded |= ExpandOwnAnimationShorthand(engineObject, obj);
            }

            foreach ((_, JsonNode? child) in obj.ToArray())
            {
                expanded |= ExpandAnimationShorthand(sandbox, child);
            }
        }
        else if (node is JsonArray array)
        {
            foreach (JsonNode? child in array)
            {
                expanded |= ExpandAnimationShorthand(sandbox, child);
            }
        }

        return expanded;
    }

    private static bool ExpandOwnAnimationShorthand(EngineObject owner, JsonObject ownerJson)
    {
        if (ownerJson["Animations"] is not JsonObject animations)
        {
            return false;
        }

        bool expanded = false;
        foreach ((string propertyName, JsonNode? animationNode) in animations.ToArray())
        {
            if (animationNode is JsonObject animationJson
                && KeyFrameShorthand.IsShorthand(animationJson)
                && FindAnimationTarget(owner, propertyName) is { } property)
            {
                animations[propertyName] = KeyFrameShorthand.Expand(animationJson, property.ValueType);
                expanded = true;
            }
        }

        return expanded;
    }

    // A new object nested in a property has no Id for the sandbox to find it by, so its keyframe values go unchecked,
    // and the serializer that reads it does not know the shorthand. The document says what it is, by its $type or by
    // the property holding it.
    private static void PrepareNewObjectAnimations(JsonObject document)
    {
        if (NeedsAnimationPreparation(document))
        {
            PrepareAnimationsByType(document, null, new Dictionary<Type, EngineObject?>());
        }
    }

    private static bool NeedsAnimationPreparation(JsonNode? node)
    {
        return node switch
        {
            JsonObject obj => KeyFrameShorthand.IsShorthand(obj)
                              || IsUntypedNewAnimationOwner(obj)
                              || obj.Any(pair => NeedsAnimationPreparation(pair.Value)),
            JsonArray array => array.Any(NeedsAnimationPreparation),
            _ => false
        };
    }

    // An object gets an Id from its $type, and the owning properties check its keyframe values through that Id. A sealed
    // type such as Pen is written without one.
    private static bool IsUntypedNewAnimationOwner(JsonObject obj)
        => obj["Animations"] is JsonObject
           && !obj.ContainsKey("$type")
           && !CollectionReconciler.TryGetId(obj, out _);

    private static void PrepareAnimationsByType(
        JsonNode? node,
        Type? declaredType,
        Dictionary<Type, EngineObject?> prototypes)
    {
        if (node is JsonArray array)
        {
            foreach (JsonNode? item in array)
            {
                PrepareAnimationsByType(item, declaredType, prototypes);
            }

            return;
        }

        if (node is not JsonObject obj)
        {
            return;
        }

        EngineObject? prototype = FindPrototype(obj, declaredType, prototypes);
        if (prototype is not null)
        {
            ExpandOwnAnimationShorthand(prototype, obj);
            if (IsUntypedNewAnimationOwner(obj))
            {
                obj["$type"] = IdentityHelper.WriteDiscriminator(prototype.GetType());
            }
        }

        foreach ((string name, JsonNode? child) in obj.ToArray())
        {
            IProperty? property = prototype?.Properties.FirstOrDefault(item => item.Name == name);
            PrepareAnimationsByType(
                child,
                property is IListProperty list ? list.ElementType : property?.ValueType,
                prototypes);
        }
    }

    // An instance of the object's type, to name the types of its properties; null for what has none to offer.
