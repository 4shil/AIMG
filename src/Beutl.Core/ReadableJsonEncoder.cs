using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Beutl;

// Escapes only what JSON text needs escaped, for JSON a person or an agent reads as text. The relaxed encoder of
// System.Text.Encodings.Web still writes \uXXXX for an ideographic space, an emoji and any character outside the BMP.
internal sealed unsafe class ReadableJsonEncoder : JavaScriptEncoder
{
    public static readonly ReadableJsonEncoder Instance = new();

    private static readonly JsonWriterOptions s_writerOptions = new() { Encoder = Instance };

    private ReadableJsonEncoder()
    {
    }

    // The JSON of a value on one line. Written directly rather than through JsonSerializer, which refuses a value
    // nested more than 64 levels deep.
    public static string Write(JsonElement value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, s_writerOptions))
        {
            value.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string Write(JsonNode value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, s_writerOptions))
        {
            value.WriteTo(writer);
        }
