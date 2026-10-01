using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Beutl.JsonConverters;

// A time as an agent writes it: a number of seconds, as a JSON number or as a text that holds one ("8", "0.5"), or a
// TimeSpan string ("00:00:08"). TimeSpan reads a text of digits alone as days and a JSON number reads as a count of flicks,
// neither of which an agent means, so every place that reads a time an agent wrote reads it here.
internal static class AgentTime
{
    // The forms an agent may write, as an error or a description tells it.
    internal const string Forms =
        "a number of seconds such as 8 or 0.5, or a TimeSpan string such as \"00:00:08\" or \"00:00:01.500\" "
        + "(\"0:08\" is hours and minutes, so 8 minutes)";

    // A text that holds a number, as a JSON number is written, and in the invariant culture whichever culture reads. NaN and
    // the infinities are numbers to the parser; TryFromSeconds refuses them.
    internal static bool TryParseSeconds(string? text, out double seconds)
    {
        seconds = 0;
        return text is not null
               && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds);
    }

    // Seconds as the TimeSpan that "00:00:00.57" is for 0.57: the nearest tick, where a cast would take the tick below when
    // the product falls just short of it. A time past what a TimeSpan reaches is none, as are NaN and the infinities.
    internal static bool TryFromSeconds(double seconds, out TimeSpan value)
    {
        if (!double.IsFinite(seconds)
            || seconds < TimeSpan.MinValue.TotalSeconds
            || seconds > TimeSpan.MaxValue.TotalSeconds)
        {
            value = default;
            return false;
        }

        double ticks = Math.Round(seconds * TimeSpan.TicksPerSecond, MidpointRounding.AwayFromZero);
        value = ticks >= long.MaxValue ? TimeSpan.MaxValue
            : ticks <= long.MinValue ? TimeSpan.MinValue
            : TimeSpan.FromTicks((long)ticks);
        return true;
    }
