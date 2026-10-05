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
            return false;

        if (ArrayTypeHelpers.GetEntryType(baseType) is not (Type keyType, Type valueType))
            return false;

        if (keyType != typeof(string))
            return false;

        var output = new List<KeyValuePair<string, object?>>(obj.Count);

        foreach (KeyValuePair<string, JsonNode?> item in obj)
        {
            object? value = item.Value == null
                ? DefaultValueHelpers.GetDefault(valueType)
                : Deserialize(item.Value, valueType, parent);

            output.Add(new(item.Key, value));
        }

        result = ArrayTypeHelpers.ConvertDictionaryType(output, baseType, valueType);
        return true;
    }

    private static bool TryDeserializeCoreSerializable(
        JsonObject obj, Type baseType, ICoreSerializationContext? parent, out object? result)
    {
        result = null;

        Type? actualType = CoreSerializer.ResolveActualType(obj, baseType);

        if (actualType?.IsAssignableTo(typeof(ICoreSerializable)) != true) return false;

        try
        {
            ICoreSerializable instance = CoreSerializer.InstantiateDiscriminatedType(baseType, actualType);
            CoreSerializer.DeserializeInstance(instance, obj, actualType, parent, options: null);
            result = instance;
            return true;
        }
        catch (Exception ex) when (FallbackDeserializationHelper.TryCreateFallback(
            baseType, actualType, obj, ex) is { } fallback)
        {
            result = fallback;
            return true;
        }
    }

    private static object? DeserializeArray(
        JsonArray jarray, Type baseType, ICoreSerializationContext? parent)
    {
        Type? elementType = ArrayTypeHelpers.GetElementType(baseType);

        if (elementType == null)
        {
            return DeserializeWithJsonSerializer(jarray, baseType);
        }

        var output = new List<object?>(jarray.Count);
        DeserializeArrayElements(output, jarray, elementType, parent);

        return ArrayTypeHelpers.ConvertArrayType(output, baseType, elementType);
    }

    private static void DeserializeArrayElements(
        List<object?> output, JsonArray jarray, Type elementType, ICoreSerializationContext? parent)
    {
        foreach (JsonNode? item in jarray)
        {
            if (item == null)
