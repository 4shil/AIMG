using System.Globalization;
using System.Reactive;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using Beutl.Animation;
using Beutl.Api.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Media.Decoding;
using Beutl.Serialization;
using Beutl.ViewModels.Dock;

namespace Beutl.HeadlessUITests;

// Builds FormatManifest.txt: the names that first-party code writes into project files and the app's stores, and
// resolves by exact match when it reads them back. FormatManifestTests compares it with the checked-in file, so a
// rename, or a change to what a type writes, shows up in the diff of the pull request that makes it (#2875).
internal static partial class FormatManifest
{
    // Every project under src/ that the manifest reads, with the name of the assembly the app loads. The Windows app
    // builds the Media Foundation decoder in under its Embedding name, and this test project builds it the same way.
    public static readonly IReadOnlyDictionary<string, string> ScannedProjects = new Dictionary<string, string>
    {
        ["Beutl"] = "Beutl",
        ["Beutl.AgentToolkit"] = "Beutl.AgentToolkit",
        ["Beutl.Api"] = "Beutl.Api",
        ["Beutl.Configuration"] = "Beutl.Configuration",
        ["Beutl.Controls"] = "Beutl.Controls",
        ["Beutl.Core"] = "Beutl.Core",
        ["Beutl.Editor"] = "Beutl.Editor",
        ["Beutl.Editor.Components"] = "Beutl.Editor.Components",
        ["Beutl.Engine"] = "Beutl.Engine",
        ["Beutl.ExceptionHandler"] = "Beutl.ExceptionHandler",
        ["Beutl.Extensibility"] = "Beutl.Extensibility",
        ["Beutl.Extensions.AVFoundation"] = "Beutl.Extensions.AVFoundation",
        ["Beutl.Extensions.FFmpeg"] = "Beutl.Extensions.FFmpeg",
        ["Beutl.Extensions.FFmpeg.Core"] = "Beutl.Extensions.FFmpeg.Core",
        ["Beutl.Extensions.MediaFoundation"] = "Beutl.Embedding.MediaFoundation",
        ["Beutl.FFmpegIpc"] = "Beutl.FFmpegIpc",
        ["Beutl.Language"] = "Beutl.Language",
        ["Beutl.NodeGraph"] = "Beutl.NodeGraph",
        ["Beutl.PackageTools.UI"] = "Beutl.PackageTools.UI",
        ["Beutl.ProjectSystem"] = "Beutl.ProjectSystem",
        ["Beutl.Threading"] = "Beutl.Threading",
        ["Beutl.Utilities"] = "Beutl.Utilities",
    };

    // The projects under src/ that it leaves out, and why.
    public static readonly IReadOnlyDictionary<string, string> SkippedProjects = new Dictionary<string, string>
    {
        ["Beutl.Agents"] =
            "the external agent runtime, which stores JSONL threads and drafts in its own store rather than project files",
        ["Beutl.Agents.NodeBridge"] =
            "the Node.js bridge bundle for Beutl.Agents.Worker, with no C# serializable types",
        ["Beutl.Agents.Worker"] =
            "the out-of-process Node.js worker host for Beutl.Agents; it declares no serializable types",
        ["Beutl.AgentToolkit.Mcp"] =
            "the stdio MCP host of Beutl.AgentToolkit, which is read; it declares no serializable types and no store",
        ["Beutl.Analyzers"] = "a Roslyn analyzer, which runs in the compiler rather than in the app",
        ["Beutl.BundledFonts"] = "font files as embedded resources, with no code",
        ["Beutl.Engine.SourceGenerators"] = "a Roslyn analyzer, which runs in the compiler rather than in the app",
        ["Beutl.RemoteControl"] =
            "the mobile remote control protocol, whose JSON names are checked against docs/remote-control/protocol.schema.json "
            + "by RemoteProtocolSchemaTests; it writes no type names",
        ["Beutl.FFmpegWorker"] =
            "the GPL worker process, which MIT test projects must not reference; it declares no serializable types",
        ["Beutl.CefWorker"] =
            "the worker process that draws HTML pages with CEF; it declares no serializable types",
        ["Beutl.Html"] =
            "the host's side of the CEF worker and the CEF download; it declares no serializable types",
    };

    private const string Header =
        """
        # Beutl format manifest
        #
        # The names that first-party code writes into project files and the app's stores, and resolves by exact
        # match when it reads them back. A change here is a change to what Beutl writes: what was saved under an
        # old name no longer resolves after a rename, and an older build cannot read what a newer one writes (#2875).
        #
        # FormatManifestTests builds this file from the assemblies built from src/ and fails when it differs. After
        # an intentional change, regenerate it and commit it with the change:
        #
        #   BEUTL_UPDATE_FORMAT_MANIFEST=1 dotnet test tests/Beutl.HeadlessUITests/Beutl.HeadlessUITests.csproj -f net11.0 --filter "FullyQualifiedName~FormatManifestTests"
        """;

    public static string Build()
    {
        // TypeNameFormatter compares namespaces in the current culture. Both cultures are pinned so that nothing here
        // can vary by machine.
        CultureInfo culture = CultureInfo.CurrentCulture;
        CultureInfo uiCulture = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
        try
        {
            Assembly[] assemblies = ScannedProjects.Values
                .Order(StringComparer.Ordinal)
                .Select(Assembly.Load)
                .ToArray();
            Type[] types = assemblies.SelectMany(assembly => assembly.GetTypes()).ToArray();

            var text = new ManifestText();
            text.Raw(Header);
            text.Section(
                "Format floor",
                "FileFormat.Floor, the oldest Beutl that reads what this build writes. A pull request that raises it shows",
                "here beside the names it changes.");
            text.Line(FileFormat.Floor);
            text.Section(
                "Assemblies",
                "The assemblies built from src/ that this manifest reads. FormatManifest.SkippedProjects says why the",
                "other projects under src/ are left out.");
            foreach (Assembly assembly in assemblies)
            {
                text.Line(assembly.GetName().Name!);
            }

            List<Type> values = WriteSerializableTypes(text, types);
            WriteValueTypes(text, values);
            WriteExtensionNames(text, types);
            return text.ToString();
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
            CultureInfo.CurrentUICulture = uiCulture;
        }
    }

    // Returns the types of the values that the listed types write, for WriteValueTypes.
    private static List<Type> WriteSerializableTypes(ManifestText text, Type[] types)
    {
        text.Section(
            "Serializable types",
            "Every ICoreSerializable class in these assemblies, by the $type that project files (.bep, .scene, .belm),",
            "settings.json, extensionsSettings.json, output profiles and presets, templates and library pins write",
            "for it. Closed generic types are listed where a default instance writes them: the KeyFrameAnimation<T>",
            "and KeyFrame<T> of each animatable property, and those nested in the saved instance, such as node ports.",
            "A generic definition, which TypeNameFormatter cannot format, is listed with its parameter names.",
            "  sealed    A member declared as this type is written without $type and read back as this type.",
            "  unsealed  A member declared as this type is written with $type.",
            "  abstract  The same as unsealed. There is no default instance.",
            "  keys      The top-level keys of a default instance saved as the root of a file.");

        // A file location that is never created. A type saved as a file of its own, such as a scene, cannot be saved
        // without one, but nothing is written to it.
        string missingDirectory = Path.Combine(Path.GetTempPath(), $"beutl-format-manifest-{Guid.NewGuid():N}");
        var entries = new SortedDictionary<string, (Type Type, string Kind, string? Keys)>(StringComparer.Ordinal);
        var values = new List<Type>();
        var pending = new Queue<Type>(types.Where(IsSerializableClass));
        while (pending.TryDequeue(out Type? type))
        {
            string discriminator = Discriminator(type);
            if (entries.TryGetValue(discriminator, out (Type Type, string Kind, string? Keys) existing))
            {
                if (existing.Type != type)
                {
                    throw new InvalidOperationException(
                        $"{existing.Type} and {type} are both written as {discriminator}.");
                }

                continue;
            }

            string kind = type.IsAbstract ? "abstract" : type.IsSealed ? "sealed" : "unsealed";
            string? keys = DescribeDefaultInstance(type, missingDirectory, out Type[] written, values);
            entries.Add(discriminator, (type, kind, keys));
            foreach (Type closed in written)
            {
                pending.Enqueue(closed);
            }

            // A closed type's arguments, the T of KeyFrame<T> or of a port, type its values even with no default instance.
            if (type.IsConstructedGenericType)
                values.AddRange(type.GenericTypeArguments);
        }

        foreach ((string discriminator, (Type _, string kind, string? keys)) in entries)
        {
            text.Line(discriminator);
            text.Line($"  {kind}");
            if (keys is not null)
                text.Line($"  keys: {keys}");
        }

        return values;
    }

    private static bool IsSerializableClass(Type type)
    {
        return type.IsClass
               && typeof(ICoreSerializable).IsAssignableFrom(type)
               && !type.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false);
    }

    // The top-level keys of a default instance saved as the root of a file, or why there is no default instance, and
    // the closed generic types the instance writes. Null for an abstract type or a generic definition.
    private static string? DescribeDefaultInstance(
        Type type, string missingDirectory, out Type[] written, List<Type> values)
    {
        written = [];
        if (type.IsAbstract || type.ContainsGenericParameters)
            return null;
        if (type.GetConstructor(Type.EmptyTypes) is null)
            return "(no public parameterless constructor)";

        object instance;
        try
        {
            instance = Activator.CreateInstance(type)!;
        }
        catch (TargetInvocationException ex)
        {
            return $"(the constructor throws {ex.InnerException!.GetType().Name})";
        }

        try
        {
            if (instance is CoreObject coreObject)
            {
                coreObject.Uri = new Uri(Path.Combine(missingDirectory, $"{type.Name}.json"));
            }

            JsonObject json;
            try
            {
                json = CoreSerializer.SerializeToJsonObject((ICoreSerializable)instance);
            }
            catch (Exception ex)
            {
                return $"(saving throws {ex.GetType().Name})";
            }

            written = [.. AnimationTypes(instance), .. NestedGenericTypes(json, root: true)];
            values.AddRange(WrittenValueTypes((ICoreSerializable)instance));
            string[] keys = json
                .Select(property => property.Key)
                .Where(key => key != "$type")
                .Order(StringComparer.Ordinal)
                .ToArray();
            return keys.Length == 0 ? "(none)" : string.Join(", ", keys);
        }
        finally
        {
            (instance as IDisposable)?.Dispose();
        }
    }

    // EngineObject writes the animation of an animatable property as a KeyFrameAnimation<T> of KeyFrame<T>, where T
    // is the type of the property.
    private static IEnumerable<Type> AnimationTypes(object instance)
    {
        if (instance is not EngineObject engineObject)
            yield break;

        foreach (IProperty property in engineObject.Properties)
        {
            if (property is not IExpressionProperty { IsAnimatable: true }
                || property.GetAttributes()?.Any(attribute => attribute is NotAutoSerializedAttribute) == true)
            {
                continue;
            }

            yield return typeof(KeyFrameAnimation<>).MakeGenericType(property.ValueType);
            yield return typeof(KeyFrame<>).MakeGenericType(property.ValueType);
        }
    }

    // The closed generic types written below the root of a saved instance, such as the ports of a node.
    private static IEnumerable<Type> NestedGenericTypes(JsonNode? node, bool root)
    {
        switch (node)
        {
            case JsonObject obj:
                if (!root
                    && obj.TryGetDiscriminator(out Type? type)
                    && type.IsConstructedGenericType
                    && typeof(ICoreSerializable).IsAssignableFrom(type))
                {
                    yield return type;
                }

                foreach ((string _, JsonNode? value) in obj)
                {
                    foreach (Type nested in NestedGenericTypes(value, root: false))
                        yield return nested;
                }

                break;
            case JsonArray array:
                foreach (JsonNode? item in array)
                {
                    foreach (Type nested in NestedGenericTypes(item, root: false))
                        yield return nested;
                }

                break;
        }
    }

    // A nested ICoreSerializable writes through a context of its own, and is listed as a type of its own.
    private static HashSet<Type> WrittenValueTypes(ICoreSerializable instance)
    {
        var recorder = new ValueRecorder(instance.GetType());
        using (ThreadLocalSerializationContext.Enter(recorder))
        {
            instance.Serialize(recorder);
        }

        return recorder.Types;
    }

    private static void WriteValueTypes(ManifestText text, List<Type> values)
    {
        var enums = new SortedDictionary<string, Type>(StringComparer.Ordinal);
        var objects = new SortedDictionary<string, JsonTypeInfo>(StringComparer.Ordinal);
        var visited = new HashSet<Type>();
        foreach (Type type in values)
        {
            AddValueType(type, enums, objects, visited);
        }

        text.Section(
            "Enums",
