using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.IO;

namespace Beutl.Serialization;

public partial class JsonSerializationContext
{
    private static object? Deserialize(
        JsonNode node, Type baseType, ICoreSerializationContext? parent)
    {
        if (baseType.IsAssignableTo(typeof(JsonNode)))
        {
            return DeserializeWithJsonSerializer(node, baseType);
        }

        // A collection whose type has a JSON converter of its own was written by that converter, not item by item.
        if (IsCollectionWithOwnJsonConverter(baseType))
        {
            return DeserializeWithJsonSerializer(node, baseType);
        }

        return node switch
        {
            JsonObject obj => DeserializeObject(obj, baseType, parent),
            JsonArray jarray => DeserializeArray(jarray, baseType, parent),
            JsonValue jsonValue => DeserializeValue(jsonValue, baseType, parent),
            _ => DeserializeWithJsonSerializer(node, baseType)
        };
    }

    // Matches the collection case in Serialize, which core-serializable values and references never reach.
    private static bool IsCollectionWithOwnJsonConverter(Type type)
    {
        return type.IsAssignableTo(typeof(IEnumerable))
               && !type.IsAssignableTo(typeof(ICoreSerializable))
               && !type.IsAssignableTo(typeof(IReference))
               && HasOwnJsonConverter(type);
    }

    private static object? DeserializeWithJsonSerializer(JsonNode node, Type baseType)
    {
        using var source = DeserializationIncidents.PreserveSource(node);
        return node.Deserialize(baseType, JsonHelper.SerializerOptions);
    }

    private static object? DeserializeObject(
        JsonObject obj, Type baseType, ICoreSerializationContext? parent)
    {
        if (TryDeserializeDictionary(obj, baseType, parent, out object? result))
        {
            return result;
        }

        if (TryDeserializeCoreSerializable(obj, baseType, parent, out result))
        {
            return result;
        }

        return DeserializeWithJsonSerializer(obj, baseType);
    }

    private static bool TryDeserializeDictionary(
        JsonObject obj, Type baseType, ICoreSerializationContext? parent, out object? result)
    {
        result = null;

        if (!baseType.IsAssignableTo(typeof(IDictionary)))
