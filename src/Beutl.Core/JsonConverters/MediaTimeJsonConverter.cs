using System.Reactive.Disposables;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Beutl.Serialization;

namespace Beutl.JsonConverters;

// Files hold times as flick counts. A TimeSpan string, as earlier versions wrote and agent documents still use, reads
// rounded up to a flick, and on the frame grid of the project whose files are read. An agent writes a time as a number of
// seconds instead, which reads that way only while an agent's document is read (ReadNumbersAsSeconds), so that a file
// keeps its flick counts.
internal sealed class MediaTimeJsonConverter : JsonConverter<MediaTime>
{
    [ThreadStatic]
    private static int t_stringScopes;

    [ThreadStatic]
    private static bool t_numbersAreSeconds;

    // The frame rate of the project whose files are read. Async-local, as a scene reads its element files in parallel.
    private static readonly AsyncLocal<Rational?> s_frameGrid = new();

    internal static bool ReadsOnFrameGrid => s_frameGrid.Value is not null;

    // While a project's files are read, a time less than two ticks from one of its frames reads as that frame.
    internal static IDisposable ReadOnFrameGrid(Rational rate)
    {
        Rational? previous = s_frameGrid.Value;
        s_frameGrid.Value = rate;
        return Disposable.Create(() => s_frameGrid.Value = previous);
    }

    // Ticks from a file read as the frame of `rate` less than two ticks from them, or else rounded up to a flick.
    internal static MediaTime FromFileTicks(long ticks, Rational? rate)
        => rate is { } grid && TryGetFrameNearTicks(ticks, grid, out MediaTime frame)
            ? frame
            : MediaTime.FromTicks(ticks, MidpointRounding.ToPositiveInfinity);

    // The frame of `rate` less than two ticks from the ticks, as a time from a file or typed as TimeSpan text snaps to.
    internal static bool TryGetFrameNearTicks(long ticks, Rational rate, out MediaTime frame)
    {
        if (!TryRoundToFrame(MediaTime.FromTicks(ticks, MidpointRounding.ToPositiveInfinity), rate, out frame))
            return false;

        long below = frame.ToTicks(MidpointRounding.ToNegativeInfinity);
        long above = frame.ToTicks(MidpointRounding.ToPositiveInfinity);
        return below == above
            ? Math.Abs(ticks - below) <= 1
            : ticks >= below - 1 && ticks <= above + 1;
    }

    // Agent documents show times as TimeSpan strings; the scope is the thread's, so it must not span an await.
    internal static IDisposable WriteTimeSpanStrings()
    {
        t_stringScopes++;
        return Disposable.Create(static () => t_stringScopes--);
    }

    // Whether a JSON number, and a text that holds one, reads as seconds: while a document an agent wrote is read.
    internal static bool ReadsNumbersAsSeconds => t_numbersAreSeconds;

    // An agent writes a time as seconds, as a number or as a text that holds one, where a file holds a count of flicks, so
    // a document an agent wrote is read in this scope and nothing else is. The scope is the thread's, so it must not span
    // an await. A file read inside it is still read as flicks (ReadNumbersAsFlicks).
    internal static IDisposable ReadNumbersAsSeconds() => SetNumbersAreSeconds(true);

    // Files hold flicks whatever is read around them, such as a file an agent's document names.
    internal static IDisposable ReadNumbersAsFlicks() => SetNumbersAreSeconds(false);

    private static IDisposable SetNumbersAreSeconds(bool value)
