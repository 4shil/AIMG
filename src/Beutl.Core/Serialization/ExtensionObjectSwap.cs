using System.Collections;
using System.Text.Json.Nodes;
using Beutl.Utilities;

namespace Beutl.Serialization;

// Swaps the objects of an extension in loaded graphs for fallbacks and back, so that an extension can be reloaded while
// the project stays open (b-editor/beutl#5384). Each object is written to JSON and read again as the type its slot
// declares, then put in the same slot: a property value or a list item. Only the outermost object of a nested group is
// read again, which takes the objects it holds along with it. References to a swapped object are pointed at its
// replacement.
internal static class ExtensionObjectSwap
{
    // Replaces each object whose type belongs to the extension with a fallback that keeps its JSON. Call it once
    // TypeUnloadNotifier announced the extension's types: until then the JSON reads as the same type again.
    public static ObjectSwapResult TakeOut(IEnumerable<object> roots, Func<Type, bool> belongsToExtension)
    {
        ArgumentNullException.ThrowIfNull(belongsToExtension);
        return Reread(roots, value => value is not IFallback && belongsToExtension(value.GetType()), toFallback: true);
    }

    // Replaces each fallback whose JSON names a type of the extension, now that a build of it is loaded, with an object
    // of that type.
    public static ObjectSwapResult PutBack(IEnumerable<object> roots, Func<Type, bool> belongsToExtension)
    {
        ArgumentNullException.ThrowIfNull(belongsToExtension);
        return Reread(
            roots,
            value => value is IFallback fallback
                     && fallback.TryGetTypeName(out string? name)
                     && TypeFormat.ToType(name) is { } type
                     && belongsToExtension(type),
            toFallback: false);
    }

    private static ObjectSwapResult Reread(IEnumerable<object> roots, Func<object, bool> isTarget, bool toFallback)
    {
        ArgumentNullException.ThrowIfNull(roots);
        object[] rootList = [.. roots];
        var targets = new List<(CoreSerializationVisit Visit, object Root)>();
        foreach (object root in rootList)
        {
            CoreSerializer.Visit(root, visit =>
            {
                if (visit.Parent is null || visit.Value is not ICoreSerializable || !isTarget(visit.Value))
                    return CoreSerializationVisitAction.Continue;
                targets.Add((visit, root));
                return CoreSerializationVisitAction.SkipChildren;
            });
        }

        // An object held in two slots is read once, so that both slots hold the same replacement.
        var replacements = new Dictionary<object, ICoreSerializable?>(ReferenceEqualityComparer.Instance);
        var swapped = new List<ObjectSwap>();
        var swappedOld = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var left = new List<ICoreSerializable>();
        var changedRoots = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach ((CoreSerializationVisit visit, object root) in targets)
        {
            var old = (ICoreSerializable)visit.Value;
            if (!TryFindSlot(visit, out Slot slot))
            {
                left.Add(old);
                continue;
            }

            if (!replacements.TryGetValue(old, out ICoreSerializable? replacement))
            {
                replacement = TryReadAgain(old, slot.DeclaredType, toFallback, BaseUriOf(visit));
                replacements.Add(old, replacement);
            }

            if (replacement is null || !TrySet(slot, replacement))
            {
                left.Add(old);
                continue;
            }

            if (swappedOld.Add(old)) swapped.Add(new ObjectSwap(old, replacement));
            changedRoots.Add(root);
        }

        if (swapped.Count > 0) RepointReferences(rootList, swapped, changedRoots);
        return new ObjectSwapResult(
            swapped,
            [.. left.Distinct<ICoreSerializable>(ReferenceEqualityComparer.Instance)],
            [.. rootList.Where(changedRoots.Contains)]);
    }

    // The object is written and read against the file that holds it, as a fallback read from that file keeps the
    // paths in its JSON relative to it.
    private static ICoreSerializable? TryReadAgain(
