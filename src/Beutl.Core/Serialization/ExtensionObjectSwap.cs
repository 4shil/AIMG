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
        ICoreSerializable old, Type declaredType, bool toFallback, Uri? baseUri)
    {
        var options = new CoreSerializerOptions { BaseUri = baseUri };
        object read;
        try
        {
            read = CoreSerializer.DeserializeFromJsonObject(
                CoreSerializer.SerializeToJsonObject(old, options), declaredType, options);
        }
        catch (Exception ex) when (!ExceptionHelpers.ContainsFatalFailure(ex))
        {
            // The extension failed to write the object, or the slot's type has no fallback. The object stays, and the
            // rest of the swap goes on.
            return null;
        }

        return read is ICoreSerializable replacement && read is IFallback == toFallback ? replacement : null;
    }

    // A reference holds the object it was resolved to, which would keep a swapped-out object, and its type, alive. Each
    // reference to an object of an old tree, such as a port of a swapped node, is pointed at the object of the new tree
    // with the same Id, or left unresolved when there is none of a fitting type. A reference left unresolved by an
    // earlier swap takes the object of a new tree with its Id. A reference expression forgets an object of an old tree,
    // and resolves the new one by its Id when it is evaluated next.
    private static void RepointReferences(object[] roots, IReadOnlyList<ObjectSwap> swapped, HashSet<object> changedRoots)
    {
        var oldObjects = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var newObjects = new Dictionary<Guid, CoreObject>();
        foreach (ObjectSwap swap in swapped)
        {
            CoreSerializer.Visit(swap.Old, visit =>
            {
                if (visit.Value is CoreObject old) oldObjects.Add(old);
                return false;
            });
            CoreSerializer.Visit(swap.New, visit =>
            {
                if (visit.Value is CoreObject created) newObjects.TryAdd(created.Id.Value, created);
                return false;
            });
        }

        var stale = new List<(CoreSerializationVisit Visit, IReference Reference, object Root)>();
        foreach (object root in roots)
        {
            CoreSerializer.Visit(root, visit =>
            {
                if (visit.Parent is not null
                    && visit.Value is IReference reference
                    && (reference.Value is { } target
                        ? oldObjects.Contains(target)
                        : !reference.IsNull && newObjects.ContainsKey(reference.Id)))
                {
                    stale.Add((visit, reference, root));
                }

                if (visit.Value is CoreObject owner) ForgetOldObjects(owner, oldObjects);
                return false;
            });
        }

        foreach ((CoreSerializationVisit visit, IReference reference, object root) in stale)
        {
            bool fits = newObjects.TryGetValue(reference.Id, out CoreObject? replacement)
                        && reference.ObjectType.IsInstanceOfType(replacement);
            if (!fits && reference.Value is null || !TryFindSlot(visit, out Slot slot)) continue;
            if (TrySet(slot, fits
                    ? reference.Resolved(replacement!)
                    // Left unresolved, it names the object by its Id until a swap brings one of a fitting type back.
                    : Activator.CreateInstance(reference.GetType(), reference.Id)!))
            {
                changedRoots.Add(root);
            }
        }
    }

    // A reference expression finds that the object it resolved left the scene only when it is evaluated again, which a
    // scene that is not rendered may never be (b-editor/beutl#5404). An expression that a node port covers is not
    // evaluated while the port is connected, so the whole chain of each property is looked into.
    private static void ForgetOldObjects(CoreObject owner, HashSet<object> oldObjects)
    {
        foreach (IProperty property in owner.RegisteredProperties)
        {
            if (property is not IExpressionProperty { Expression: { } chain }) continue;
            for (IExpression? expression = chain; expression is not null; expression = expression.Replaced)
            {
                if (expression is IObjectCachingExpression { CachedObject: { } cached } caching
                    && oldObjects.Contains(cached))
                {
                    caching.ForgetCachedObject();
                }
            }
        }
