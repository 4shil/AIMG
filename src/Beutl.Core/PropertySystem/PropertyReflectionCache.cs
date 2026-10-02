using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using Beutl.Validation;
using LinqExpression = System.Linq.Expressions.Expression;

namespace Beutl;

public class PropertyCacheEntry
{
    public readonly ConcurrentDictionary<PropertyInfo, Func<object, IProperty?>> Accessors = new();
    public readonly ConcurrentDictionary<string, Attribute[]> Attributes = new();
    public readonly ConcurrentDictionary<string, IValidator> Validators = new();
}

public static class PropertyReflectionCache
{
    public static readonly ConditionalWeakTable<Type, PropertyCacheEntry> Cache = [];

    static PropertyReflectionCache()
    {
        TypeUnloadNotifier.TypesUnloading += Unregister;
