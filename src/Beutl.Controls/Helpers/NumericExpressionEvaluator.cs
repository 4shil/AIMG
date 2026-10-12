using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Beutl;

// Evaluates simple arithmetic expressions (+, -, *, /, %, ^, unary +/-, and parentheses) for numeric editors.
// Uses decimal arithmetic first so expressions such as "0.1 + 0.2" or "100 * 1.15" stay exact, falling back to
// double when decimal overflows or an exponent is fractional.
internal static class NumericExpressionEvaluator
{
    private const int MaxDepth = 64;

    // Below 1e-12, decimal's fixed 28-decimal-place scale leaves fewer than ~16 significant digits (worse than IEEE 754 double).
    private const decimal MinAccurateDecimalMagnitude = 1e-12m;

    // 10^24: a decimal whose unscaled mantissa reaches this magnitude with a fractional scale has saturated
    // decimal's 28-digit precision (e.g. from repeating division such as 1 / 3 * 4.5).
    private static readonly UInt128 SaturatedDecimalMantissa = (UInt128)1_000_000_000_000UL * 1_000_000_000_000UL;

    private static bool IsBelowAccurateDecimalMagnitude(decimal value)
        => value != 0m && Math.Abs(value) < MinAccurateDecimalMagnitude;

    private static bool LostPrecisionAgainstDouble(decimal decimalValue, double expectedDouble)
        => double.IsFinite(expectedDouble) && (double)decimalValue != expectedDouble;

    // Whether a nonzero operation's decimal result vanished, or is too small to keep the precision double gives.
    private static bool LostToDecimal(decimal value, double expectedDouble)
        => value == 0m || (IsBelowAccurateDecimalMagnitude(value) && LostPrecisionAgainstDouble(value, expectedDouble));

    // Whether multiplying the quotient back misses the dividend; an overflow counts as a miss.
    private static bool IsInexactQuotient(decimal quotient, decimal divisor, decimal dividend)
    {
        try
        {
            return quotient * divisor != dividend;
        }
        catch (OverflowException)
        {
            return true;
        }
    }

    private enum EvalStatus
    {
        Success,
        SyntaxOrMathError,
        NeedsDoubleFallback,
    }

    public static bool TryEvaluate<TValue>(ReadOnlySpan<char> text, [MaybeNullWhen(false)] out TValue value)
        where TValue : INumberBase<TValue>
    {
        text = text.Trim();
        if (text.IsEmpty || text.IndexOfAny("+-*/%^()") < 0)
        {
            value = default;
            return false;
        }

        var decimalParser = new Parser<decimal, DecimalArithmetic>(text);
        EvalStatus status = decimalParser.TryParse(out decimal decimalResult);
        if (status == EvalStatus.Success)
        {
            return TryConvertFromDecimal(decimalResult, decimalParser.Arithmetic.HasInexactDivision, out value);
        }

        if (status == EvalStatus.NeedsDoubleFallback)
        {
            var doubleParser = new Parser<double, DoubleArithmetic>(text);
            if (doubleParser.TryParse(out double doubleResult) == EvalStatus.Success)
            {
                return TryConvertFromDouble(doubleResult, out value);
            }
        }

        value = default;
        return false;
    }

    private static bool TryParseDecimalLiteral(ReadOnlySpan<char> span, out decimal value)
    {
        return decimal.TryParse(span, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
            || decimal.TryParse(span, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            || decimal.TryParse(span, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.CurrentCulture, out value);
    }

    private static bool TryParseDoubleLiteral(ReadOnlySpan<char> span, out double value)
    {
        bool parsed = double.TryParse(span, NumberStyles.Float, CultureInfo.CurrentCulture, out value)
            || double.TryParse(span, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            || double.TryParse(span, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.CurrentCulture, out value);
        return parsed && double.IsFinite(value);
    }

    private static bool TryScanNumber(ReadOnlySpan<char> text, ref int pos, out ReadOnlySpan<char> token)
    {
        NumberFormatInfo format = CultureInfo.CurrentCulture.NumberFormat;
        string decimalSeparator = format.NumberDecimalSeparator;
        string groupSeparator = format.NumberGroupSeparator;

        int start = pos;
        bool hasDigit = false;

        while (pos < text.Length)
        {
            char c = text[pos];
            if (char.IsAsciiDigit(c))
            {
                hasDigit = true;
                pos++;
            }
            else if (c is '.' or ',')
            {
                pos++;
            }
            else if (decimalSeparator.Length > 0
                && decimalSeparator is not ("." or ",")
                && text[pos..].StartsWith(decimalSeparator, StringComparison.Ordinal))
            {
                pos += decimalSeparator.Length;
            }
            else if (hasDigit
                && groupSeparator.Length > 0
                && groupSeparator is not ("." or ",")
                && text[pos..].StartsWith(groupSeparator, StringComparison.Ordinal)
                && pos + groupSeparator.Length < text.Length
                && char.IsAsciiDigit(text[pos + groupSeparator.Length]))
            {
                pos += groupSeparator.Length;
            }
            else if (c is 'e' or 'E')
            {
                if (!hasDigit)
                {
                    break;
                }

                pos++;
                if (pos < text.Length && text[pos] is '+' or '-')
                {
                    pos++;
                }

                bool hasExpDigit = false;
                while (pos < text.Length && char.IsAsciiDigit(text[pos]))
                {
                    hasExpDigit = true;
                    pos++;
                }

                if (!hasExpDigit)
                {
                    token = default;
                    return false;
                }

                break;
            }
            else
            {
                break;
            }
        }

        if (!hasDigit)
        {
            token = default;
            return false;
        }

        token = text[start..pos];
        return true;
    }

    private static decimal NormalizeDecimal(decimal value)
    {
        if (value == 0m)
        {
            return 0m;
        }

        int scale = value.Scale;
        if (scale == 0)
        {
            return value;
        }

        UInt128 mantissa = GetMantissa(value);
        while (scale > 0 && mantissa % 10 == 0)
        {
            mantissa /= 10;
            scale--;
        }

        ulong low64 = (ulong)mantissa;
        uint high32 = (uint)(mantissa >> 64);
        return new decimal((int)(uint)low64, (int)(uint)(low64 >> 32), (int)high32, decimal.IsNegative(value), (byte)scale);
    }

    // The unscaled 96-bit magnitude of a decimal.
    private static UInt128 GetMantissa(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        return new UInt128(
            (uint)bits[2],
            ((ulong)(uint)bits[1] << 32) | (uint)bits[0]);
    }

    private static decimal RoundDecimalToInteger(decimal value, bool hasInexactDivision)
    {
        if (hasInexactDivision)
        {
            int scale = value.Scale;
            if (scale >= 12 && GetMantissa(value) >= SaturatedDecimalMantissa)
            {
                // Trim only the trailing 2 digits of 28-digit division rounding noise so exact midpoints like
                // 1 / 3 * 4.5 (1.4999999999999999999999999998) round away from zero to 2 without disturbing
                // intentional sub-midpoint fractions on large integers.
                value = Math.Round(value, scale - 2, MidpointRounding.AwayFromZero);
            }
        }

        return Math.Round(value, MidpointRounding.AwayFromZero);
    }

    private static bool TryConvertFromDecimal<TValue>(decimal value, bool hasInexactDivision, [MaybeNullWhen(false)] out TValue result)
        where TValue : INumberBase<TValue>
    {
        if (typeof(TValue) == typeof(decimal))
        {
            decimal normalized = NormalizeDecimal(value);
            result = Unsafe.As<decimal, TValue>(ref normalized);
            return true;
        }

        if (typeof(TValue) == typeof(float))
        {
            float f = (float)value;
            if (f == 0) f = 0;
            result = Unsafe.As<float, TValue>(ref f);
            return true;
        }

        if (NumberEditorHelper.IsFloatingPoint<TValue>())
        {
            return TryConvertFromDouble((double)value, out result);
        }

        decimal rounded = RoundDecimalToInteger(value, hasInexactDivision);
        try
        {
            result = TValue.CreateChecked(rounded);
            return true;
        }
        catch (OverflowException)
        {
            result = default;
            return false;
        }
    }

    private static bool TryConvertFromDouble<TValue>(double value, [MaybeNullWhen(false)] out TValue result)
        where TValue : INumberBase<TValue>
    {
        if (!double.IsFinite(value))
        {
            result = default;
            return false;
        }

        if (value == 0) value = 0;

        if (typeof(TValue) == typeof(double))
        {
            result = Unsafe.As<double, TValue>(ref value);
            return true;
        }

        if (typeof(TValue) == typeof(float))
        {
            float f = (float)value;
            if (!float.IsFinite(f))
            {
                result = default;
                return false;
            }

            if (f == 0) f = 0;
            result = Unsafe.As<float, TValue>(ref f);
            return true;
        }

        if (typeof(TValue) == typeof(decimal))
        {
            try
            {
                decimal d = NormalizeDecimal((decimal)value);
                result = Unsafe.As<decimal, TValue>(ref d);
                return true;
            }
            catch (OverflowException)
            {
                result = default;
                return false;
            }
        }

        if (NumberEditorHelper.IsFloatingPoint<TValue>())
        {
            try
            {
                result = TValue.CreateChecked(value);
                if (!double.IsFinite(double.CreateTruncating(result)))
                {
                    result = default;
                    return false;
                }

                return true;
            }
            catch (OverflowException)
            {
                result = default;
                return false;
            }
        }

        double rounded = Math.Round(value, MidpointRounding.AwayFromZero);
        try
        {
            result = TValue.CreateChecked(rounded);
            return true;
        }
        catch (OverflowException)
        {
            result = default;
            return false;
        }
    }

    // The parts of the grammar that depend on the number type. Each returns SyntaxOrMathError for what double
    // can't evaluate either, and NeedsDoubleFallback where decimal can't keep a result that double may.
    private interface IArithmetic<T>
    {
        EvalStatus ParseNumber(ReadOnlySpan<char> token, out T value);

        // op is '+' or '-'.
        EvalStatus Add(char op, T left, T right, out T value);

        // op is '*', '/' or '%'; right is not zero for '/' and '%'.
        EvalStatus Multiply(char op, T left, T right, out T value);

        EvalStatus Power(T baseValue, T exponent, out T value);
    }

    // Parses the grammar and evaluates it in T, with the operations TArithmetic supplies.
    private ref struct Parser<T, TArithmetic>(ReadOnlySpan<char> text)
        where T : INumber<T>
        where TArithmetic : struct, IArithmetic<T>
    {
        private readonly ReadOnlySpan<char> _text = text;
        private int _pos = 0;
        private int _depth = 0;
        private bool _hasExpressionSyntax = false;
        private TArithmetic _arithmetic = default;

        public readonly TArithmetic Arithmetic => _arithmetic;

        public EvalStatus TryParse(out T value)
        {
            EvalStatus status = ParseAdditive(out value);
            if (status != EvalStatus.Success)
            {
                return status;
            }

            SkipWhitespace();
            return _pos == _text.Length && _hasExpressionSyntax
                ? EvalStatus.Success
                : EvalStatus.SyntaxOrMathError;
        }

        private EvalStatus ParseAdditive(out T value)
        {
            EvalStatus status = ParseMultiplicative(out value);
            if (status != EvalStatus.Success)
            {
                return status;
            }

            while (true)
            {
                SkipWhitespace();
                if (_pos >= _text.Length || _text[_pos] is not ('+' or '-'))
                {
