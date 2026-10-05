using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Beutl.Serialization;

public sealed class CoreSerializableJsonConverter : JsonConverter<ICoreSerializable>
{
    public override ICoreSerializable? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var jsonNode = JsonNode.Parse(ref reader);
        if (jsonNode is JsonObject jsonObject)
        {
            return CoreSerializer.DeserializeFromJsonObject(jsonObject, typeToConvert) as ICoreSerializable;
        }
        else if (jsonNode is JsonValue jsonValue && jsonValue.TryGetValue(out string? uriString))
        {
            var parentContext = ThreadLocalSerializationContext.Current;
            Uri uri = UriHelper.ResolvePersistedReference(uriString, parentContext?.BaseUri);

            return CoreSerializer.RestoreFromUri(uri, typeToConvert) as ICoreSerializable;
        }

        throw new JsonException();
    }

