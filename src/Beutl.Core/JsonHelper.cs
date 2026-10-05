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
    // StorageWriteTransaction; unixFileMode applies only to a write that is not journaled.
    internal static void WriteAtomically(
        string path,
        Action<Utf8JsonWriter> write,
        bool journal,
        UnixFileMode? unixFileMode = null,
        bool isCompatibilityGate = false,
        ProjectFileGuard? projectGuard = null)
    {
        string tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        // The gate is written before the files it covers, so it never waits for the end of a batch.
        StorageWriteTransaction? batch = journal && !isCompatibilityGate ? StorageWriteTransaction.CurrentBatch : null;
        try
        {
            using (var stream = StorageWriteTransaction.CreateTemporaryFile(
                       tmp, path, privateContents: unixFileMode.HasValue))
            using (var writer = new Utf8JsonWriter(stream, WriterOptions))
            {
                write(writer);
                writer.Flush();
                if (batch is null) stream.Flush(flushToDisk: true);
                else StorageWriteTransaction.FlushAheadOfBatch(stream);
            }

            if (batch is not null)
            {
                batch.AddToBatch(tmp, path);
                return;
            }

            if (journal)
            {
                if (projectGuard is not null)
                {
                    projectGuard.Publish(tmp, path);
                }
                else if (isCompatibilityGate)
                {
                    lock (ProjectFileGuard.PublishLockFor(path))
                    {
                        StorageWriteTransaction.MoveIntoPlace(tmp, path, overwrite: true, isCompatibilityGate);
                    }
                }
                else
                {
                    StorageWriteTransaction.MoveIntoPlace(tmp, path, overwrite: true, isCompatibilityGate);
                }
                return;
            }

            if (!OperatingSystem.IsWindows())
            {
                // Read the current permissions at publication, after writing privately.
                UnixFileMode? mode = unixFileMode ?? (File.Exists(path) ? File.GetUnixFileMode(path) : null);
                if (mode is { } permissions)
                    File.SetUnixFileMode(tmp, permissions);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch
            {
                // 失敗しても元の例外は投げる
            }
            throw;
        }
    }

    public static JsonNode? JsonRestore(string filename)
    {
