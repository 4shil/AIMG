using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Collections;
using Beutl.Engine;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Documents;

internal sealed partial class DeclarativeDocumentApplier
{
    private void ApplyComponentAnimation(CoreObject target, JsonObject desired)
    {
        JsonObject payload = (JsonObject)desired.DeepClone();
        payload.Remove("Animations");
        payload.Remove("Expressions");
        NormalizeRegisteredPropertyValues(target, payload);
        CoreSerializer.PopulateFromJsonObject(target, target.GetType(), payload, CreateOptions(target));
        ClearAbsentRegisteredObjectProperties(target, desired, payload);
        // Reuse normal track reconciliation so keyframe identities, ordering and validation survive edits.
        ApplyAnimations(target, desired);
        ApplyExpressions(target, desired);
    }

    private void ApplyKeyFrameAnimation(IKeyFrameAnimation animation, JsonObject desired)
    {
        var target = (CoreObject)animation;
        JsonObject payload = (JsonObject)desired.DeepClone();
        payload.Remove(nameof(IKeyFrameAnimation.KeyFrames));
        NormalizeRegisteredPropertyValues(target, payload);

        CoreSerializer.PopulateFromJsonObject(target, target.GetType(), payload, CreateOptions(target));
        ClearAbsentRegisteredObjectProperties(target, desired, payload);

        if (desired.TryGetPropertyValue(nameof(IKeyFrameAnimation.KeyFrames), out JsonNode? keyframesNode))
        {
            ApplyKeyFrameList(animation.KeyFrames, RequireArrayMember(keyframesNode, nameof(IKeyFrameAnimation.KeyFrames)), target);
        }
        else
        {
            animation.KeyFrames.Clear();
        }
    }

    private void ApplyKeyFrame(IKeyFrame keyFrame, JsonObject desired)
    {
        // Read the value, easing and time before changing any of them, so a malformed member
        // rejects the keyframe whole instead of leaving the members before it written.
        IProperty? valueProperty = keyFrame is CoreObject keyFrameObject
            ? keyFrameObject.Properties.FirstOrDefault(property => property.Name == nameof(KeyFrame<float>.Value))
            : null;
        JsonNode? valueNode = null;
        bool hasValue = valueProperty is not null
                        && desired.TryGetPropertyValue(nameof(KeyFrame<float>.Value), out valueNode);
        object? pendingValue = null;
        if (hasValue)
        {
            pendingValue = valueNode is null
                ? null
                : EnumJsonValueNormalizer.Deserialize(valueNode, valueProperty!.ValueType, CreateOptions((CoreObject)keyFrame));
        }

        Easing? pendingEasing = null;
        if (desired.TryGetPropertyValue(nameof(KeyFrame.Easing), out JsonNode? easingNode) && easingNode is not null)
        {
            JsonObject current = CoreSerializer.SerializeToJsonObject(keyFrame, CreateOptions(keyFrame as CoreObject));
            // Recovered easings retain their original JSON even while evaluating as Linear.
            // A different serialized value is an explicit repair, including a new Linear easing.
            if (!JsonNode.DeepEquals(current[nameof(KeyFrame.Easing)], easingNode))
            {
                pendingEasing = DeserializeEasing(easingNode);
            }
        }

        MediaTime? pendingKeyTime = null;
        if (desired.TryGetPropertyValue(nameof(KeyFrame.KeyTime), out JsonNode? keyTimeNode)
            && keyTimeNode is not null
            && !IsUnchangedDocumentTime(keyTimeNode, keyFrame.KeyTime.Value))
        {
            pendingKeyTime = (MediaTime)CoreSerializer.DeserializeFromJsonNode(
                keyTimeNode.DeepClone(),
                typeof(MediaTime),
                CreateOptions(keyFrame as CoreObject))!;
        }

        if (keyFrame is CoreObject coreObject)
        {
            ApplyRegisteredProperties(
                coreObject,
                desired,
                new HashSet<string> { nameof(KeyFrame.KeyTime), nameof(KeyFrame.Easing), nameof(KeyFrame<float>.Value) });
        }

        if (hasValue)
        {
            keyFrame.Value = pendingValue;
        }

        if (pendingEasing is not null)
        {
            keyFrame.Easing.Value = pendingEasing;
        }

        if (pendingKeyTime is { } keyTime)
        {
            keyFrame.KeyTime.Value = keyTime;
        }
    }

    private void ApplyAnimations(CoreObject target, JsonObject desired)
    {
        JsonObject? animations = desired.TryGetPropertyValue("Animations", out JsonNode? animationsNode)
            ? RequireObjectMember(animationsNode, "Animations")
            : null;

        if (animations is not null)
        {
            RequireTargetProperties(target, animations, "Animation", static property => property is IExpressionProperty { IsAnimatable: true }, "is not animatable");
        }

        foreach (IProperty property in target.Properties.Where(property => property is IExpressionProperty { IsAnimatable: true }))
        {
            if (animations?.TryGetPropertyValue(property.Name, out JsonNode? node) == true && node is JsonObject animationJson)
            {
                ApplyAnimation(property, animationJson);
            }
            else
            {
                property.SetKeyFrameAnimation(null);
            }
        }
    }

    private void ApplyAnimation(IProperty property, JsonObject animationJson)
    {
        if (KeyFrameShorthand.IsShorthand(animationJson))
        {
            animationJson = KeyFrameShorthand.Expand(animationJson, property.ValueType);
        }

        HashSet<Guid>? changedValueIds = null;
        IPropertyAnimation? current = property.GetPropertyAnimation();
        if (current is CoreObject currentObject
            && IdentityMatches(currentObject, animationJson)
            && TypeMatches(currentObject, animationJson))
        {
            // A merge patch sends the whole document; do not replay unchanged animations, so pre-existing
            // values are not re-validated or coerced.
            JsonObject currentJson = SerializeCurrent(currentObject);
            if (JsonNode.DeepEquals(currentJson, animationJson))
            {
                return;
            }

            changedValueIds = KeyFrameValueChangeDetector.CollectChangedValueIds(
                currentJson,
                animationJson);

            if (currentObject is IKeyFrameAnimation currentKeyFrameAnimation)
            {
                // Existing keyframes already carry the owning validator, but their public setter
                // can only supply a default context. Populate the requested fields first, then run
                // the validator once below with the actual owner-property context.
                var validator = currentKeyFrameAnimation.Validator;
                currentKeyFrameAnimation.Validator = null;
                try
                {
                    ApplyCoreObject(currentObject, animationJson);
                }
                finally
                {
                    currentKeyFrameAnimation.Validator = validator;
                }
            }
            else
            {
                ApplyCoreObject(currentObject, animationJson);
                return; // Component tracks were each validated by ApplyAnimation.
            }
        }
        else
        {
            var animation = (IPropertyAnimation)CoreSerializer.DeserializeFromJsonObject(
                NormalizeCoreSerializableJson(animationJson, typeof(IPropertyAnimation)),
                typeof(IPropertyAnimation),
                CreateOptions(property.GetOwnerObject()));
            if (animation.ValueType != property.ValueType)
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Animation value type '{animation.ValueType.FullName}' does not match property '{property.Name}' value type '{property.ValueType.FullName}'.",
                    property.Name));
            }

            // CoreSerializer appends keyframes in JSON order, but GetPreviousAndNextKeyFrame walks collection order.
            if (animation is IKeyFrameAnimation keyFrameAnimation)
            {
                KeyFrameShorthand.SortKeyFramesByKeyTime(keyFrameAnimation.KeyFrames);
            }

            property.SetPropertyAnimation(animation);
        }

        RevalidateKeyFrameValues(property, changedValueIds);
    }

    private void RevalidateKeyFrameValues(
        IProperty property,
        IReadOnlySet<Guid>? changedValueIds)
    {
        // A newly deserialized component animation acquires its projected validators on attachment.
        if (property.GetPropertyAnimation() is IComponentAnimation components)
        {
            foreach (IProperty component in components.Components)
            {
                if (component.GetKeyFrameAnimation() is { } track)
                    KeyFrameShorthand.SortKeyFramesByKeyTime(track.KeyFrames);
                RevalidateKeyFrameValues(component, null);
            }
            return;
        }
        if (property.GetKeyFrameAnimation() is not IKeyFrameAnimation animation)
        {
            return;
        }

        CoreSerializerOptions options = CreateOptions(property.GetOwnerObject());
        foreach (IKeyFrame keyFrame in animation.KeyFrames)
        {
            if (changedValueIds is not null && !changedValueIds.Contains(keyFrame.Id.Value))
            {
                continue;
            }

            object? value = keyFrame.Value;
            ValidationOutcome outcome = ValidationEvaluator.Evaluate(
                fonts,
                property,
                value,
                options,
                out object? acceptedValue);
            if (outcome.Status == ValidationStatus.Rejected)
            {
                throw new ReconcileException(new ToolError(
                    ErrorCode.ValidationRejected,
                    $"Animation value for property '{property.Name}' is invalid: {outcome.Message}",
                    property.Name,
                    outcome.Hint));
            }

            // A newly deserialized animation receives the owning property's validator only when it
            // is attached. Evaluate once with that property's context, then store the accepted value
            // without invoking KeyFrame<T>'s contextless validator path a second time.
            AssignAcceptedKeyFrameValue(keyFrame, acceptedValue);
        }
    }

    private static void AssignAcceptedKeyFrameValue(IKeyFrame keyFrame, object? value)
    {
        if (keyFrame is not KeyFrame concreteKeyFrame)
        {
            keyFrame.Value = value;
            return;
        }

        var validator = concreteKeyFrame.Validator;
        concreteKeyFrame.Validator = null;
        try
        {
            keyFrame.Value = value;
        }
        finally
        {
            concreteKeyFrame.Validator = validator;
        }
    }

    private static void ApplyExpressions(CoreObject target, JsonObject desired)
    {
        JsonObject? expressions = desired.TryGetPropertyValue("Expressions", out JsonNode? expressionsNode)
            ? RequireObjectMember(expressionsNode, "Expressions")
            : null;

        if (expressions is not null)
        {
            RequireTargetProperties(target, expressions, "Expression", static property => property is IExpressionProperty, "does not support expressions");
        }

        foreach (IExpressionProperty property in target.Properties.OfType<IExpressionProperty>())
        {
            if (expressions?.TryGetPropertyValue(property.Name, out JsonNode? node) == true && node is not null)
            {
                // Reading it again would put a new, equal expression over the one the property has, and record that.
                if (!JsonNode.DeepEquals(property.SerializeExpression(), node))
                {
                    property.DeserializeExpression(node);
                }
            }
            else
            {
                property.Expression = null;
            }
        }
    }

    // Animations and Expressions are both keyed by property name; every key must name an existing
    // property that supports the member kind before any property is reset.
    private static void RequireTargetProperties(
        CoreObject target,
        JsonObject members,
        string memberKind,
        Func<IProperty, bool> isSupported,
        string unsupportedReason)
    {
        foreach (string name in members.Select(pair => pair.Key))
        {
            // A base field holds only a value and takes neither.
            IProperty? property = target.Properties.FirstOrDefault(
                item => item.Name == name && !target.IsBaseField(item));
            if (property is null)
            {
