using System.Globalization;
using System.Numerics;
using System.Text;

using static Beutl.Utilities.MathUtilities;

namespace Beutl;

public readonly partial struct Rational(long numerator, long denominator)
    : IEquatable<Rational>,
      IEqualityOperators<Rational, Rational, bool>,
      IMultiplyOperators<Rational, Rational, Rational>,
      IDivisionOperators<Rational, Rational, Rational>,
      IUnaryNegationOperators<Rational, Rational>,
      IAdditionOperators<Rational, Rational, Rational>,
      ISubtractionOperators<Rational, Rational, Rational>
{
    public Rational(long value)
      : this(value, 1)
    {
    }

    public long Numerator { get; } = numerator;

    public long Denominator { get; } = denominator;

    public override bool Equals(object? obj)
    {
        return obj is Rational rational && Equals(rational);
    }

    public bool Equals(Rational other)
    {
        return (Numerator == other.Numerator && Denominator == other.Denominator)
            || (ToDouble() == other.ToDouble());
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Numerator, Denominator);
    }

    public override string ToString()
    {
        return ToString(CultureInfo.InvariantCulture);
    }

    public string ToString(IFormatProvider? provider)
    {
        if (IsNaN(this))
        {
            return "[ Indeterminate ]";
        }

        if (IsPositiveInfinity(this))
        {
            return "[ PositiveInfinity ]";
        }

        if (IsNegativeInfinity(this))
        {
            return "[ NegativeInfinity ]";
        }

        if (IsZero(this))
        {
            return "0";
        }

        if (Denominator == 1)
        {
            return Numerator.ToString(provider);
        }

        // An unreduced whole value such as 60/2 is written as its value, so it reads back the same.
        if (IsWhole(this))
        {
            return (Numerator / Denominator).ToString(provider);
        }

        var sb = new StringBuilder();
        sb.Append(Numerator.ToString(provider));
        sb.Append('/');
        sb.Append(Denominator.ToString(provider));
        return sb.ToString();
    }

    public string ToString(string? format, IFormatProvider? formatProvider)
    {
        return ToString(formatProvider);
    }

    public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
