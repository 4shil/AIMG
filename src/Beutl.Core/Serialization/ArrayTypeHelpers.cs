using System.Collections;
using System.Runtime.CompilerServices;

namespace Beutl.Serialization;

internal static class ArrayTypeHelpers
{
    static ArrayTypeHelpers()
    {
        TypeUnloadNotifier.TypesUnloading += Unregister;
    }

    private static readonly ConditionalWeakTable<Type, Type> s_elementTypes = [];
    private static readonly ConditionalWeakTable<Type, Tuple<Type, Type>> s_genericArgsTypes = [];

    public static object ConvertArrayType(List<object?> output, Type type, Type elementType)
    {
        if (type.IsArray)
        {
            var array = Array.CreateInstance(elementType, output.Count);
            for (int i = 0; i < output.Count; i++)
            {
                array.SetValue(output[i], i);
            }

            return array;
        }
        else if (Activator.CreateInstance(type) is IList list)
        {
            foreach (object? item in output)
            {
                list.Add(item);
            }

            return list;
        }
        else
        {
            return default!;
        }
    }

    public static object ConvertDictionaryType(List<KeyValuePair<string, object?>> output, Type type, Type valueType)
    {
        if (type.IsArray)
        {
            Type kvpType = typeof(KeyValuePair<,>).MakeGenericType(typeof(string), valueType);
            var array = Array.CreateInstance(kvpType, output.Count);
            for (int i = 0; i < output.Count; i++)
            {
