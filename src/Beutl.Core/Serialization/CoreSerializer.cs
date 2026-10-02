using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.JsonConverters;

namespace Beutl.Serialization;

public record CoreSerializerOptions
{
    public Uri? BaseUri { get; init; }

    public CoreSerializationMode? Mode { get; init; }

    /// <summary>
    /// Reuses existing structured member values when populating an object with equal JSON.
    /// Missing or changed members retain their normal deserialization behavior.
    /// Built-in property readers skip assigning unchanged values, including collections.
    /// Custom collection reads deserialize normally so readers can safely clear and refill their destination.
    /// Preserved objects remain available for reference resolution.
    /// </summary>
    public bool PreserveUnchangedValues { get; init; }

    /// <summary>
    /// Whether reading keeps the members a type does not read and writing writes them back. Unset, a read or
    /// write does what the one around it does, which keeps them at the top.
    /// </summary>
    /// <remarks>
    /// The Beutl 1.x element migration drops them, since 2.x does not read what 1.x kept for itself. Agent
    /// documents leave them out and applying one keeps none of its own, since an agent edits only members Beutl
    /// knows. Populating with this off leaves the members an object kept before alone.
    /// </remarks>
    internal bool? KeepUnknownMembers { get; init; }

    // Embeds a copy, which holds each file-backed object itself but keeps referencing a project item's file.
    internal bool? EmbedsCopy { get; init; }

    // An auto-save captures the whole batch before writing it. Scene file patterns must see the
    // element files that this batch will create/delete, just as a synchronous save does.
    internal IReadOnlySet<string>? PendingFileChanges { get; init; }
}

public static partial class CoreSerializer
{
    // The file-backed objects this thread is embedding, so a reference cycle through them ends at
    // its back edge the way t_activeWrites ends one for a real save.
    [ThreadStatic]
    private static HashSet<CoreObject>? t_activeEmbeds;

    /// <summary>
    /// Serializes a file-backed object into the node that references it, or returns
    /// <see langword="null"/> when this thread is already embedding it or a copy references its file.
    /// </summary>
    /// <remarks>
    /// A reference cycle through file-backed objects would otherwise recurse until the stack overflows,
    /// so the back edge keeps its URI, as it does in a real save.
    /// </remarks>
    internal static JsonObject? SerializeEmbeddedReference(
        CoreObject value, Uri serializedUri, ICoreSerializationContext parent)
    {
        if (t_activeEmbeds?.Contains(value) == true)
        {
            return null;
        }

        // A copy that kept the Uri would be saved over the original's file (#3288).
        if (parent is JsonSerializationContext { EmbedsCopy: true })
        {
            return value is ProjectItem ? null : SerializeToJsonObject(value);
        }

        JsonObject node = SerializeToJsonObject(value, new CoreSerializerOptions { BaseUri = value.Uri });
        node["Uri"] = UriHelper.ToPersistedReference(serializedUri);
        return node;
    }

    public static JsonNode SerializeToJsonNode(object obj, CoreSerializerOptions? options = null)
    {
        var ownerJson = new JsonObject();
        var context = new JsonSerializationContext(
            obj.GetType(), ThreadLocalSerializationContext.Current, ownerJson, options);
        using (ThreadLocalSerializationContext.Enter(context))
        {
            context.SetValue("Value", obj);
        }

        var valueNode = ownerJson["Value"];
        ownerJson.Remove("Value");

        return valueNode!;
    }

    public static JsonObject SerializeToJsonObject(ICoreSerializable obj, CoreSerializerOptions? options = null)
    {
        return SerializeToJsonObject(obj, options, capturedValues: null);
    }

    private static JsonObject SerializeToJsonObject(ICoreSerializable obj, CoreSerializerOptions? options,
        Dictionary<string, JsonSerializationContext.CapturedValue>? capturedValues)
    {
        SerializedObjectCapture.Record(obj);
        var type = obj.GetType();
        var context = new JsonSerializationContext(type, ThreadLocalSerializationContext.Current, options: options)
        {
            CapturedValues = capturedValues
        };
        // Registered whether this is an embedded reference or the root of an embedding pass, so a back
        // edge to the root keeps its URI instead of embedding the root a second time.
        bool embedding = context.Mode.HasFlag(CoreSerializationMode.EmbedReferencedObjects)
                         && obj is CoreObject { Uri: not null } fileBacked
                         && (t_activeEmbeds ??= new(ReferenceEqualityComparer.Instance)).Add(fileBacked);
        try
        {
            return SerializeToJsonObjectCore(obj, type, context);
        }
        finally
        {
            if (embedding)
            {
                t_activeEmbeds!.Remove((CoreObject)obj);
                if (t_activeEmbeds.Count == 0) t_activeEmbeds = null;
            }
        }
    }

    private static JsonObject SerializeToJsonObjectCore(ICoreSerializable obj, Type type, JsonSerializationContext context)
    {
        using (ThreadLocalSerializationContext.Enter(context))
        {
            obj.Serialize(context);
            context.WriteUnknownMembers(obj);
            // A fallback writes the discriminator it was read with, which names the type that could not be loaded;
            // replacing it with the fallback's own type would lose that type for good.
            if (obj is IFallback fallback)
            {
                context.WriteFallback(fallback);
                return context.GetJsonObject();
            }

            var jsonObject = context.GetJsonObject();
            jsonObject.WriteDiscriminator(type);
            return jsonObject;
        }
    }

    public static string SerializeToJsonString(ICoreSerializable obj, CoreSerializerOptions? options = null)
    {
        return ConvertToJsonString(SerializeToJsonObject(obj, options));
    }

    public static string ConvertToJsonString(JsonObject jsonNode)
    {
        return jsonNode.ToJsonString(JsonHelper.SerializerOptions);
    }

    public static object DeserializeFromJsonObject(JsonObject json, Type baseType, CoreSerializerOptions? options = null)
    {
        Type? actualType = ResolveActualType(json, baseType);
        if (actualType == null)
        {
            throw new InvalidOperationException("Discriminator not found in JSON object.");
        }

        try
        {
            ICoreSerializable obj = InstantiateDiscriminatedType(baseType, actualType);
            DeserializeInstance(obj, json, actualType, ThreadLocalSerializationContext.Current, options);
            return obj;
        }
        catch (Exception ex) when (FallbackDeserializationHelper.TryCreateFallback(
