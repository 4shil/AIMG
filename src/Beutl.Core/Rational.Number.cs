using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Serialization;

using Beutl.JsonConverters;

namespace Beutl;

[JsonConverter(typeof(RationalJsonConverter))]
public readonly partial struct Rational : INumber<Rational>, IMinMaxValue<Rational>
{
    public static Rational NaN => new(0, 0);

    public static Rational PositiveInfinity => new(1, 0);

    public static Rational NegativeInfinity => new(-1, 0);

    public static Rational MaxValue => new(long.MaxValue);

    public static Rational MinValue => new(long.MinValue);

    public static Rational One => new(1);

    public static int Radix => 2;

    public static Rational Zero => new(0);

    public static Rational AdditiveIdentity => new(0);

    public static Rational MultiplicativeIdentity => new(1);

    public static Rational Abs(Rational value)
    {
        long num = Math.Abs(value.Numerator);
        long den = Math.Abs(value.Denominator);
        return new Rational(num, den);
    }

    static bool INumberBase<Rational>.IsCanonical(Rational value) => true;

    static bool INumberBase<Rational>.IsComplexNumber(Rational value) => false;

    public static bool IsEvenInteger(Rational value)
    {
        return IsInteger(value) && (Abs(value % 2) == Zero);
    }

    public static bool IsFinite(Rational value)
    {
        return !(IsPositiveInfinity(value) || IsNegativeInfinity(value));
    }

    static bool INumberBase<Rational>.IsImaginaryNumber(Rational value) => false;

    public static bool IsInfinity(Rational value)
    {
        return IsPositiveInfinity(value) || IsNegativeInfinity(value);
    }

    public static bool IsNaN(Rational value)
    {
        return value.Denominator == 0 && value.Numerator == 0;
    }

    public static bool IsNegative(Rational value)
    {
        // Zero is not negative whatever the sign of its denominator, and neither is NaN (0/0).
        if (value.Numerator == 0)
            return false;

        return long.IsNegative(value.Numerator) ^ long.IsNegative(value.Denominator);
    }

    public static bool IsNormal(Rational value)
    {
        return !(IsInfinity(value) || IsZero(value) || IsNaN(value));
    }

    public static bool IsOddInteger(Rational value) => IsInteger(value) && (Abs(value % 2) == One);

    public static bool IsPositive(Rational value)
    {
        // Zero is positive whatever the sign of its denominator; NaN (0/0) is not.
        if (value.Numerator == 0)
            return value.Denominator != 0;

        return long.IsPositive(value.Numerator) == long.IsPositive(value.Denominator);
    }

    public static bool IsRealNumber(Rational value)
    {
        return !IsNaN(value);
    }

    public static bool IsSubnormal(Rational value)
    {
        return IsInfinity(value) || IsZero(value) || IsNaN(value);
    }

    public static Rational MaxMagnitude(Rational x, Rational y)
    {
        if (IsNaN(x) || IsNaN(y))
            return NaN;

        Rational ax = Abs(x);
        Rational ay = Abs(y);

        return ax > ay ? x : y;
    }

    public static Rational MaxMagnitudeNumber(Rational x, Rational y)
    {
        Rational ax = Abs(x);
        Rational ay = Abs(y);

        if ((ax > ay) || IsNaN(ay))
        {
            return x;
        }

        if (ax == ay)
        {
            return IsNegative(x) ? y : x;
        }

        return y;
    }

    public static Rational MinMagnitude(Rational x, Rational y)
    {
        if (IsNaN(x) || IsNaN(y))
            return NaN;

        Rational ax = Abs(x);
        Rational ay = Abs(y);

        return ax < ay ? x : y;
    }

    public static Rational MinMagnitudeNumber(Rational x, Rational y)
    {
        Rational ax = Abs(x);
        Rational ay = Abs(y);

        if ((ax < ay) || IsNaN(ay))
        {
            return x;
        }

        if (ax == ay)
        {
            return IsNegative(x) ? x : y;
        }

        return y;
    }

    public static Rational Parse(ReadOnlySpan<char> s, NumberStyles style, IFormatProvider? provider)
    {
        int idx = s.IndexOf('/');
        if (idx == 0 || s.Contains('.'))
        {
            throw new ArgumentException("Invalid Rational", nameof(s));
        }

        if (idx > 0)
        {
            ReadOnlySpan<char> numStr = s.Slice(0, idx);
            ReadOnlySpan<char> denStr = s.Slice(idx + 1);
            long num = long.Parse(numStr, style, provider);
            long den = long.Parse(denStr, style, provider);
            return new Rational(num, den);
        }
        else
        {
            return new Rational(long.Parse(s, style, provider));
        }
    }

    public static Rational Parse(string s, NumberStyles style, IFormatProvider? provider)
    {
        return Parse(s.AsSpan(), style, provider);
    }

    public static Rational Parse(ReadOnlySpan<char> s, IFormatProvider? provider)
    {
        return Parse(s, NumberStyles.Integer, provider);
    }

    public static Rational Parse(string s)
    {
        return Parse(s, null);
    }

    public static bool TryParse(ReadOnlySpan<char> s, out Rational result)
    {
        return TryParse(s, null, out result);
    }

    public static bool TryParse(string s, out Rational result)
    {
        return TryParse(s, null, out result);
    }

    public static Rational Parse(string s, IFormatProvider? provider)
    {
        return Parse(s, NumberStyles.Integer, provider);
    }

    public static bool TryParse(ReadOnlySpan<char> s, NumberStyles style, IFormatProvider? provider, [MaybeNullWhen(false)] out Rational result)
    {
        result = default;
        int idx = s.IndexOf('/');
        if (idx == 0 || s.Contains('.'))
        {
            return false;
        }

        if (idx > 0)
        {
            ReadOnlySpan<char> numStr = s.Slice(0, idx);
            ReadOnlySpan<char> denStr = s.Slice(idx + 1);

            if (long.TryParse(numStr, style, provider, out long num)
                && long.TryParse(denStr, style, provider, out long den))
            {
                result = new Rational(num, den);
                return true;
            }
            else
            {
                return false;
            }
        }
        else
        {
            if (long.TryParse(s, style, provider, out long num))
            {
                result = new Rational(num);
                return true;
            }
            else
            {
                return false;
            }
        }
    }

    public static bool TryParse([NotNullWhen(true)] string? s, NumberStyles style, IFormatProvider? provider, [MaybeNullWhen(false)] out Rational result)
    {
        return TryParse(s.AsSpan(), style, provider, out result);
    }

    public static bool TryParse(ReadOnlySpan<char> s, IFormatProvider? provider, [MaybeNullWhen(false)] out Rational result)
    {
        return TryParse(s, NumberStyles.Integer, provider, out result);
    }

    public static bool TryParse([NotNullWhen(true)] string? s, IFormatProvider? provider, [MaybeNullWhen(false)] out Rational result)
    {
        return TryParse(s, NumberStyles.Integer, provider, out result);
    }

    public static bool IsInteger(Rational value)
    {
        if (IsInfinity(value))
        {
            return false;
        }

        if (value.Denominator == 1)
        {
            return true;
        }

        return double.IsInteger(value.ToDouble());
    }

    public static bool IsNegativeInfinity(Rational value) => value.Denominator == 0 && value.Numerator == -1;

    public static bool IsPositiveInfinity(Rational value) => value.Denominator == 0 && value.Numerator == 1;

    public static bool IsZero(Rational value) => value.Numerator == 0 && value.Denominator != 0;

    static bool INumberBase<Rational>.TryConvertFromChecked<TOther>(TOther value, out Rational result)
    {
        return TryConvertFrom(value, out result);
    }

    static bool INumberBase<Rational>.TryConvertFromSaturating<TOther>(TOther value, out Rational result)
    {
        return TryConvertFrom(value, out result);
    }

    static bool INumberBase<Rational>.TryConvertFromTruncating<TOther>(TOther value, out Rational result)
    {
        return TryConvertFrom(value, out result);
    }

    private static bool TryConvertFrom<TOther>(TOther value, out Rational result)
        where TOther : INumberBase<TOther>
    {
        if (typeof(TOther) == typeof(double))
        {
            double actualValue = (double)(object)value;
            result = FromDouble(actualValue);
            return true;
        }
        else if (typeof(TOther) == typeof(Half))
        {
            Half actualValue = (Half)(object)value;
            result = FromDouble((double)actualValue);
            return true;
        }
        else if (typeof(TOther) == typeof(short))
        {
            short actualValue = (short)(object)value;
            result = new Rational(actualValue);
            return true;
        }
        else if (typeof(TOther) == typeof(int))
        {
            int actualValue = (int)(object)value;
            result = new Rational(actualValue);
            return true;
        }
        else if (typeof(TOther) == typeof(long))
        {
            long actualValue = (long)(object)value;
            result = new Rational(actualValue);
            return true;
        }
        else if (typeof(TOther) == typeof(Int128))
        {
            Int128 actualValue = (Int128)(object)value;
            result = new Rational((long)actualValue);
            return true;
        }
        else if (typeof(TOther) == typeof(nint))
        {
            nint actualValue = (nint)(object)value;
            result = new Rational(actualValue);
            return true;
        }
        else if (typeof(TOther) == typeof(sbyte))
        {
            sbyte actualValue = (sbyte)(object)value;
            result = new Rational(actualValue);
            return true;
        }
        else
        {
            result = default;
            return false;
        }
    }

    static bool INumberBase<Rational>.TryConvertToChecked<TOther>(Rational value, [MaybeNullWhen(false)] out TOther result)
    {
        if (typeof(TOther) == typeof(byte))
        {
            byte actualResult = checked((byte)value.ToSingle());
            result = (TOther)(object)actualResult;
            return true;
        }
        else if (typeof(TOther) == typeof(char))
        {
            char actualResult = checked((char)value.ToSingle());
            result = (TOther)(object)actualResult;
            return true;
        }
        else if (typeof(TOther) == typeof(decimal))
        {
            decimal actualResult = checked(value.ToDecimal());
            result = (TOther)(object)actualResult;
            return true;
        }
        else if (typeof(TOther) == typeof(ushort))
        {
            ushort actualResult = checked((ushort)value.ToSingle());
            result = (TOther)(object)actualResult;
            return true;
        }
        else if (typeof(TOther) == typeof(uint))
        {
            uint actualResult = checked((uint)value.ToSingle());
            result = (TOther)(object)actualResult;
            return true;
        }
        else if (typeof(TOther) == typeof(ulong))
        {
            ulong actualResult = checked((ulong)value.ToDouble());
            result = (TOther)(object)actualResult;
            return true;
        }
        else if (typeof(TOther) == typeof(UInt128))
        {
            UInt128 actualResult = checked((UInt128)value.ToDecimal());
            result = (TOther)(object)actualResult;
            return true;
        }
        else if (typeof(TOther) == typeof(nuint))
        {
            nuint actualResult = checked((nuint)value.ToSingle());
            result = (TOther)(object)actualResult;
            return true;
        }
