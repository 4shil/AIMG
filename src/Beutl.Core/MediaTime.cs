using System.Globalization;
using System.Numerics;
using System.Text.Json.Serialization;
using Beutl.JsonConverters;

namespace Beutl;

// A time or a duration as a whole number of flicks (1/705,600,000 s). Frames at the common rates (23.976 to
// 60 fps) and samples at 44.1, 48 and 96 kHz are whole numbers of flicks, so their conversions are exact.
[JsonConverter(typeof(MediaTimeJsonConverter))]
public readonly struct MediaTime(long flicks)
    : IEquatable<MediaTime>,
      IComparable<MediaTime>,
      IComparable,
      IComparisonOperators<MediaTime, MediaTime, bool>,
      IAdditionOperators<MediaTime, MediaTime, MediaTime>,
      ISubtractionOperators<MediaTime, MediaTime, MediaTime>,
      IUnaryNegationOperators<MediaTime, MediaTime>
{
    public const long FlicksPerSecond = 705_600_000;

    // A TimeSpan tick is 70.56 flicks.
    private const long FlicksPerTickNumerator = 1764;
    private const long FlicksPerTickDenominator = 25;

    public static MediaTime Zero => default;

    public static MediaTime MinValue => new(long.MinValue);

    public static MediaTime MaxValue => new(long.MaxValue);

    public long Flicks { get; } = flicks;

    // Exact when a frame is a whole number of flicks; otherwise the nearest flick.
    public static MediaTime FromFrames(long frame, Rational rate)
    {
        (Int128 numerator, Int128 denominator) = GetPositiveRate(rate);
        return new MediaTime(checked((long)UnitsToFlicks(frame, numerator, denominator)));
    }

    public long ToFrame(Rational rate, MidpointRounding rounding)
    {
        (Int128 numerator, Int128 denominator) = GetPositiveRate(rate);
        return ToUnits(numerator, denominator, rounding);
    }

    // The time of the frame that ToFrame picks.
    public MediaTime RoundToFrame(Rational rate, MidpointRounding rounding) => FromFrames(ToFrame(rate, rounding), rate);

    public static MediaTime FromSamples(long sample, int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        return new MediaTime(checked((long)UnitsToFlicks(sample, sampleRate, 1)));
    }

    public long ToSamples(int sampleRate, MidpointRounding rounding)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        return ToUnits(sampleRate, 1, rounding);
    }

    public static MediaTime FromTimeSpan(TimeSpan value)
    {
        Int128 flicks = RoundDivide(
            (Int128)value.Ticks * FlicksPerTickNumerator, FlicksPerTickDenominator, MidpointRounding.AwayFromZero);
        return new MediaTime(checked((long)flicks));
