using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;

namespace Beutl.Serialization;

// Unknown members: the members of an object's JSON that the object does not read. Reading keeps them on
// the object and writing writes them back, so data that a newer version of Beutl or of an extension wrote
// survives an older one.
public partial class JsonSerializationContext
{
    private static readonly ConditionalWeakTable<Type, string[]> s_droppedMembers = new();

    // The member keys the object read through this context. Reading the JSON object itself reads them all.
    private HashSet<string>? _readKeys;
    private bool _readsAllKeys;

    // Whether reading keeps unknown members and writing writes them back. Unless the options say otherwise,
    // a context does what the read or write around it does.
    internal bool KeepsUnknownMembers
        => options?.KeepUnknownMembers ?? (Parent as JsonSerializationContext)?.KeepsUnknownMembers ?? true;

    private void MarkRead(string name)
    {
        (_readKeys ??= new HashSet<string>(StringComparer.Ordinal)).Add(name);
    }

    /// <summary>
    /// Keeps on <paramref name="obj"/> the members of this context's JSON that it did not read while it was
    /// deserialized from it.
    /// </summary>
    /// <remarks>
    /// A populated object merges them into what it kept before, so a populate that leaves a member out
    /// keeps it, as it keeps the value of a known property it leaves out. A fallback keeps them whatever the
    /// options say, and an object that read the JSON object itself is taken to have read every key.
    /// </remarks>
    internal void KeepUnknownMembers(ICoreSerializable obj)
    {
        if (obj is IFallback fallback)
        {
            KeepFallbackMembers(fallback);
            return;
        }

        if (obj is not CoreObject coreObject || _readsAllKeys || !KeepsUnknownMembers) return;

        JsonObject? unknown = null;
        foreach ((string key, JsonNode? node) in _json)
        {
            if (_readKeys?.Contains(key) == true || IsReservedKey(key) || IsDroppedMember(obj.GetType(), key))
                continue;

            (unknown ??= [])[key] = node?.DeepClone();
        }

        if (unknown is null) return;

        coreObject.KeepUnknownMembers(unknown);
        RootFileVersions.RecordKeptUnknownData();
    }

    // A fallback keeps the JSON it was read from, for its type name, and the members its type does not read,
    // which are the data of the type it stands in for. It keeps them even when there are none (see SavesItsMembers).
    private void KeepFallbackMembers(IFallback fallback)
    {
        fallback.Json = _json;
        if (fallback is not CoreObject coreObject) return;

        var unknown = new JsonObject();
        foreach ((string key, JsonNode? node) in _json)
        {
            if (_readKeys?.Contains(key) != true && !IsReservedKey(key) && !IsDroppedMember(fallback.GetType(), key))
            {
                unknown[key] = node?.DeepClone();
            }
        }

        coreObject.KeepUnknownMembers(unknown);
    }

    // Writes what a fallback adds to its members: the $type it was read with. A fallback given JSON it never read, or
    // written where unknown members are left out, such as into an agent's document, writes that JSON as it is.
    internal void WriteFallback(IFallback fallback)
    {
        if (fallback.Json is not { } json) return;

        if (fallback.SavesItsMembers() && KeepsUnknownMembers)
        {
            if (json.TryGetPropertyValue("$type", out JsonNode? type))
