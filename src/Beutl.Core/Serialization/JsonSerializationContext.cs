using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;

namespace Beutl.Serialization;

public partial class JsonSerializationContext(
    Type ownerType,
    ICoreSerializationContext? parent = null,
    JsonObject? json = null,
    CoreSerializerOptions? options = null)
    : IJsonSerializationContext
{
    private readonly record struct PendingReference(
        Guid Id, Action<ICoreSerializable> Callback, Func<bool>? CanWaitForAttachment);

    private List<PendingReference>? _rootResolvers;
    private List<PendingReference>? _resolvers;
    private Dictionary<Guid, ICoreSerializable>? _objects;
    private readonly JsonObject _json = json ?? [];
    private Dictionary<string, CapturedValue>? _preservedValues;

    internal sealed record CapturedValue(object? Value, CoreObject[] Objects);

    internal Dictionary<string, CapturedValue>? CapturedValues { get; init; }

    internal void CaptureValue(string name, object? value, SerializedObjectCapture? objects = null)
    {
        if (CapturedValues is not null)
        {
            CapturedValues[name] = new CapturedValue(value, objects?.Objects.ToArray() ?? []);
        }
    }

    internal void PreserveUnchangedValues(JsonObject current, Dictionary<string, CapturedValue> values)
    {
        foreach ((string name, CapturedValue captured) in values)
        {
            if (captured.Value is not null
                && _json.TryGetPropertyValue(name, out JsonNode? desired)
                && desired is JsonObject or JsonArray
                && current.TryGetPropertyValue(name, out JsonNode? existing)
                && JsonNode.DeepEquals(existing, desired))
            {
                (_preservedValues ??= [])[name] = captured;
            }
        }
    }

    internal bool TryGetPreservedValue(string name, Type type, out object? value, bool allowCollections = false)
    {
        MarkRead(name);
        // Property readers can skip assigning an unchanged collection. Ordinary GetValue calls
        // must not return it: custom readers may clear and refill their destination collection.
        if (_preservedValues is not null && _preservedValues.TryGetValue(name, out CapturedValue? captured)
            && (allowCollections || captured.Value is not IEnumerable))
        {
            value = captured.Value;
            if (type.IsInstanceOfType(value))
            {
                RegisterPreservedObjects(captured);
                return true;
            }

            // Some property readers write T but read Optional<T> to distinguish omission from null.
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Optional<>)
                && type.GenericTypeArguments[0].IsInstanceOfType(value))
            {
                value = Activator.CreateInstance(type, [value]);
                RegisterPreservedObjects(captured);
                return true;
            }
        }

        value = null;
        return false;
    }

    private void RegisterPreservedObjects(CapturedValue captured)
    {
