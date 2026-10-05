using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace Beutl.Collections.Pooled;

// src/Avalonia.Base/Collections/Pooled/ThrowHelper.cs
internal static class ThrowHelper
{
    [DoesNotReturn]
    internal static void ThrowArgumentOutOfRange_IndexException()
    {
        throw GetArgumentOutOfRangeException(ExceptionArgument.index,
                                                ExceptionResource.ArgumentOutOfRange_Index);
    }

    [DoesNotReturn]
    internal static void ThrowIndexArgumentOutOfRange_NeedNonNegNumException()
    {
        throw GetArgumentOutOfRangeException(ExceptionArgument.index,
                                                ExceptionResource.ArgumentOutOfRange_NeedNonNegNum);
    }

    [DoesNotReturn]
    internal static void ThrowStartIndexArgumentOutOfRange_ArgumentOutOfRange_Index()
    {
        throw GetArgumentOutOfRangeException(ExceptionArgument.startIndex,
                                                ExceptionResource.ArgumentOutOfRange_Index);
    }

    [DoesNotReturn]
    internal static void ThrowCountArgumentOutOfRange_ArgumentOutOfRange_Count()
    {
        throw GetArgumentOutOfRangeException(ExceptionArgument.count,
                                                ExceptionResource.ArgumentOutOfRange_Count);
    }

    [DoesNotReturn]
    internal static void ThrowWrongValueTypeArgumentException<T>(T value, Type targetType)
    {
        // Generic key to move the boxing to the right hand side of throw
        throw GetWrongValueTypeArgumentException((object?)value, targetType);
    }

    [DoesNotReturn]
    internal static void ThrowArgumentException(ExceptionResource resource)
    {
        throw GetArgumentException(resource);
    }

    private static ArgumentNullException GetArgumentNullException(ExceptionArgument argument)
    {
        return new ArgumentNullException(GetArgumentName(argument));
    }

    [DoesNotReturn]
    internal static void ThrowArgumentNullException(ExceptionArgument argument)
    {
        throw GetArgumentNullException(argument);
    }

    [DoesNotReturn]
    internal static void ThrowArgumentOutOfRangeException(ExceptionArgument argument, ExceptionResource resource)
    {
        throw GetArgumentOutOfRangeException(argument, resource);
    }

    [DoesNotReturn]
    internal static void ThrowArgumentException_Argument_InvalidArrayType()
    {
        throw new ArgumentException("Invalid array type.");
    }

    [DoesNotReturn]
    internal static void ThrowInvalidOperationException_InvalidOperation_EnumFailedVersion()
    {
        throw new InvalidOperationException("Collection was modified during enumeration.");
    }

    [DoesNotReturn]
    internal static void ThrowInvalidOperationException_InvalidOperation_EnumOpCantHappen()
    {
        throw new InvalidOperationException("Invalid enumerator state: enumeration cannot proceed.");
    }

    private static ArgumentException GetArgumentException(ExceptionResource resource)
    {
        return new ArgumentException(GetResourceString(resource));
    }

    private static ArgumentException GetWrongValueTypeArgumentException(object? value, Type targetType)
    {
        return new ArgumentException($"Wrong value type. Expected {targetType}, got: '{value}'.", nameof(value));
    }

    private static ArgumentOutOfRangeException GetArgumentOutOfRangeException(ExceptionArgument argument, ExceptionResource resource)
    {
        return new ArgumentOutOfRangeException(GetArgumentName(argument), GetResourceString(resource));
    }

    // Allow nulls for reference types and Nullable<U>, but not for value types.
    // Aggressively inline so the jit evaluates the if in place and either drops the call altogether
    // Or just leaves null test and call to the Non-returning ThrowHelper.ThrowArgumentNullException
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void IfNullAndNullsAreIllegalThenThrow<T>(object? value, ExceptionArgument argName)
    {
        // Note that default(T) is not equal to null for value types except when T is Nullable<U>.
        if (!(default(T) == null) && value == null)
            ThrowHelper.ThrowArgumentNullException(argName);
    }

#if false // Reflection-based implementation does not work for CoreRT/ProjectN
        // This function will convert an ExceptionArgument enum value to the argument name string.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string GetArgumentName(ExceptionArgument argument)
        {
            Debug.Assert(Enum.IsDefined(typeof(ExceptionArgument), argument),
                "The enum value is not defined, please check the ExceptionArgument Enum.");

            return argument.ToString();
        }
#endif

    private static string GetArgumentName(ExceptionArgument argument)
    {
        switch (argument)
        {
            case ExceptionArgument.obj:
                return "obj";
            case ExceptionArgument.dictionary:
                return "dictionary";
            case ExceptionArgument.array:
                return "array";
            case ExceptionArgument.info:
                return "info";
            case ExceptionArgument.key:
                return "key";
            case ExceptionArgument.text:
                return "text";
            case ExceptionArgument.values:
                return "values";
            case ExceptionArgument.value:
                return "value";
            case ExceptionArgument.startIndex:
                return "startIndex";
            case ExceptionArgument.task:
                return "task";
            case ExceptionArgument.ch:
                return "ch";
            case ExceptionArgument.s:
                return "s";
            case ExceptionArgument.input:
                return "input";
            case ExceptionArgument.list:
                return "list";
            case ExceptionArgument.index:
                return "index";
            case ExceptionArgument.capacity:
                return "capacity";
            case ExceptionArgument.collection:
                return "collection";
            case ExceptionArgument.item:
                return "item";
            case ExceptionArgument.converter:
                return "converter";
            case ExceptionArgument.match:
                return "match";
            case ExceptionArgument.count:
                return "count";
            case ExceptionArgument.action:
                return "action";
            case ExceptionArgument.comparison:
                return "comparison";
            case ExceptionArgument.exceptions:
                return "exceptions";
            case ExceptionArgument.exception:
                return "exception";
            case ExceptionArgument.enumerable:
                return "enumerable";
            case ExceptionArgument.start:
                return "start";
            case ExceptionArgument.format:
                return "format";
            case ExceptionArgument.culture:
                return "culture";
            case ExceptionArgument.comparer:
                return "comparer";
            case ExceptionArgument.comparable:
                return "comparable";
            case ExceptionArgument.source:
                return "source";
            case ExceptionArgument.state:
                return "state";
            case ExceptionArgument.comparisonType:
                return "comparisonType";
            case ExceptionArgument.manager:
                return "manager";
            case ExceptionArgument.sourceBytesToCopy:
                return "sourceBytesToCopy";
            case ExceptionArgument.callBack:
                return "callBack";
            case ExceptionArgument.creationOptions:
                return "creationOptions";
            case ExceptionArgument.function:
                return "function";
            case ExceptionArgument.delay:
                return "delay";
            case ExceptionArgument.millisecondsDelay:
                return "millisecondsDelay";
            case ExceptionArgument.millisecondsTimeout:
                return "millisecondsTimeout";
            case ExceptionArgument.timeout:
                return "timeout";
            case ExceptionArgument.type:
                return "type";
            case ExceptionArgument.sourceIndex:
                return "sourceIndex";
            case ExceptionArgument.sourceArray:
                return "sourceArray";
            case ExceptionArgument.destinationIndex:
                return "destinationIndex";
            case ExceptionArgument.destinationArray:
                return "destinationArray";
            case ExceptionArgument.other:
                return "other";
            case ExceptionArgument.newSize:
                return "newSize";
            case ExceptionArgument.lowerBounds:
                return "lowerBounds";
            case ExceptionArgument.lengths:
                return "lengths";
            case ExceptionArgument.len:
                return "len";
            case ExceptionArgument.keys:
                return "keys";
            case ExceptionArgument.indices:
                return "indices";
            case ExceptionArgument.endIndex:
                return "endIndex";
            case ExceptionArgument.elementType:
                return "elementType";
            case ExceptionArgument.arrayIndex:
                return "arrayIndex";
            default:
                Debug.Fail("The enum value is not defined, please check the ExceptionArgument Enum.");
                return argument.ToString();
        }
    }

#if false // Reflection-based implementation does not work for CoreRT/ProjectN
        // This function will convert an ExceptionResource enum value to the resource string.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static string GetResourceString(ExceptionResource resource)
        {
            Debug.Assert(Enum.IsDefined(typeof(ExceptionResource), resource),
                "The enum value is not defined, please check the ExceptionResource Enum.");

            return SR.GetResourceString(resource.ToString());
        }
#endif

    private static string GetResourceString(ExceptionResource resource)
    {
        switch (resource)
        {
            case ExceptionResource.ArgumentOutOfRange_Index:
                return "Argument 'index' was out of the range of valid values.";
            case ExceptionResource.ArgumentOutOfRange_Count:
                return "Argument 'count' was out of the range of valid values.";
            case ExceptionResource.Arg_ArrayPlusOffTooSmall:
                return "Array plus offset too small.";
            case ExceptionResource.NotSupported_ReadOnlyCollection:
                return "This operation is not supported on a read-only collection.";
            case ExceptionResource.Arg_RankMultiDimNotSupported:
                return "Multi-dimensional arrays are not supported.";
            case ExceptionResource.Arg_NonZeroLowerBound:
                return "Arrays with a non-zero lower bound are not supported.";
            case ExceptionResource.ArgumentOutOfRange_ListInsert:
                return "Insertion index was out of the range of valid values.";
            case ExceptionResource.ArgumentOutOfRange_NeedNonNegNum:
                return "The number must be non-negative.";
            case ExceptionResource.ArgumentOutOfRange_SmallCapacity:
                return "The capacity cannot be set below the current Count.";
            case ExceptionResource.Argument_InvalidOffLen:
                return "Invalid offset length.";
            case ExceptionResource.ArgumentOutOfRange_BiggerThanCollection:
                return "The given value was larger than the size of the collection.";
