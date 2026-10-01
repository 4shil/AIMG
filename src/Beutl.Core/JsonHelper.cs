using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.JsonConverters;
using Beutl.Logging;
using Beutl.Serialization;
using Microsoft.Extensions.Logging;

namespace Beutl;

public static class JsonHelper
{
    private static readonly ConditionalWeakTable<Type, JsonConverter> s_converters = [];
    private static ILogger? s_logger;

    // Program.Main calls GlobalConfiguration.Restore through JsonHelper before Telemetry
    // configures Log.LoggerFactory. Keep that early NullLogger uncached so later calls can
    // switch to the real application logger.
    private static ILogger Logger => Log.GetLoggerOnceConfigured(ref s_logger, typeof(JsonHelper));

    public static JsonWriterOptions WriterOptions { get; } = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = true,
        NewLine = "\n",
    };

    public static JsonSerializerOptions SerializerOptions { get; } = new()
    {
        WriteIndented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = null,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals | JsonNumberHandling.AllowReadingFromString,
        Converters =
        {
            new OptionalJsonConverter(),
            new CultureInfoConverter(),
            new DirectoryInfoConverter(),
            new FileInfoConverter(),
            new CoreSerializableJsonConverter(),
            new Vector2JsonConverter(),
            new Vector3JsonConverter(),
            new Vector4JsonConverter(),
            new QuaternionJsonConverter()
        }
    };

    public static JsonConverter GetOrCreateConverterInstance(Type converterType)
    {
        if (s_converters.TryGetValue(converterType, out JsonConverter? converter))
        {
            return converter;
        }
        else
        {
            converter = (JsonConverter)Activator.CreateInstance(converterType)!;
            s_converters.Add(converterType, converter);
            return converter;
        }
    }

    public static void JsonSave(this JsonNode node, string filename)
        => JsonSave(node, filename, unixFileMode: null);

    internal static void JsonSave(this JsonNode node, string filename, UnixFileMode? unixFileMode)
    {
        WriteAtomically(filename, writer => node.WriteTo(writer, SerializerOptions), journal: false, unixFileMode);
    }

    // Writes to a temporary file and renames it over path, so a failure while writing leaves the existing file whole.
    // The name is random to avoid clobbering an existing file. journal records the write in the active
