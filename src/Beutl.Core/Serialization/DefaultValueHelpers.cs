using System.Runtime.CompilerServices;

namespace Beutl.Serialization;

internal static class DefaultValueHelpers
{
    static DefaultValueHelpers()
    {
        TypeUnloadNotifier.TypesUnloading += Unregister;
    }

    private static readonly ConditionalWeakTable<Type, Type> s_optionalToGenericTypeCache = new();

    private static Type? GetOptionalGenericType(Type type)
    {
        if (!s_optionalToGenericTypeCache.TryGetValue(type, out Type? genericType))
        {
            if (type.IsGenericType
