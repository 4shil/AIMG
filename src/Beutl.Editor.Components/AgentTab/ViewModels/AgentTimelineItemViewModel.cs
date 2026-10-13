using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using Beutl.Agents;
using Beutl.Editor.Components.VersionControlTab.ViewModels;
using FluentAvalonia.UI.Controls;
using FluentIcons.Common;
using LiveMarkdown.Avalonia;
using PixelSize = Beutl.Media.PixelSize;

namespace Beutl.Editor.Components.AgentTab.ViewModels;

internal abstract class AgentTimelineItemViewModel(Guid? turnId) : AgentBindable
{
    public Guid? TurnId { get; } = turnId;
}

internal static class AgentTimelineItems
{
    // Takes out and puts in only what differs between the two ends that they share, so that what stays is left alone.
    public static void SyncWith(
        this ObservableCollection<AgentTimelineItemViewModel> current, IReadOnlyList<AgentTimelineItemViewModel> updated)
    {
        int sharedStart = 0;
        while (sharedStart < current.Count && sharedStart < updated.Count && current[sharedStart] == updated[sharedStart])
            sharedStart++;
        int oldEnd = current.Count;
        int newEnd = updated.Count;
        while (oldEnd > sharedStart && newEnd > sharedStart && current[oldEnd - 1] == updated[newEnd - 1])
        {
            oldEnd--;
            newEnd--;
        }
        for (int i = oldEnd - 1; i >= sharedStart; i--)
            current.RemoveAt(i);
        for (int i = sharedStart; i < newEnd; i++)
            current.Insert(i, updated[i]);
    }
}

internal abstract class AgentMessageItem(Guid? turnId, DateTimeOffset timestamp) : AgentTimelineItemViewModel(turnId)
{
    public DateTimeOffset Timestamp { get; } = timestamp;
    public string TimeLabel => Timestamp.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture);
    public string TimeDetail => Timestamp.ToLocalTime().ToString("F", CultureInfo.CurrentCulture);
    public bool HasTurn => TurnId.HasValue;
    public abstract string Text { get; }
}

internal sealed class AgentUserItem(AgentUserMessage entry) : AgentMessageItem(entry.TurnId, entry.Timestamp), IDisposable
{
    public AgentUserMessage Entry { get; } = entry;
    public override string Text => Entry.Text;
    public bool HasText => !string.IsNullOrWhiteSpace(Text);
    public IReadOnlyList<AgentMessageAttachmentItem> Attachments { get; } =
        entry.Attachments?.Select(attachment => new AgentMessageAttachmentItem(attachment)).ToArray() ?? [];
    public IReadOnlyList<AgentReviewNoteItem> Notes { get; } =
        entry.Notes?.Select((note, index) => new AgentReviewNoteItem(note, index + 1)).ToArray() ?? [];
    public string CopiedText => string.Join('\n', Notes.Select(note =>
        $"{note.Number}. {note.Detail}{(note.HasText ? $": {note.Text}" : "")}").Prepend(Text));

    public void Dispose()
    {
        foreach (var attachment in Attachments)
            attachment.RemoveUnavailablePreview();
        foreach (var note in Notes)
            note.Dispose();
    }
}

internal sealed class AgentMessageAttachmentItem(AgentUserAttachment entry) : AgentBindable
{
    public string Label => entry.Label;
    public string Path => entry.Path;
    public string? Detail => entry.Detail;
    public AgentImagePreview? Preview { get; private set => Set(ref field, value); } =
        entry.IsImage ? AgentImagePreview.FromFile(entry.Path, entry.Label) : null;

    // Header validation alone accepts a truncated file whose pixels cannot be decoded. Decode the thumbnail the view
    // would show before choosing the image tile, so such a file falls back to its file chip instead of a blank tile.
    public bool HasPreview => Preview?.HasThumbnail == true;
    public Icon Icon => entry.IsImage ? Icon.Image : Icon.Document;

    public void RemoveUnavailablePreview()
    {
        if (Preview is not { } preview)
            return;
        Preview = null;
        Notify(nameof(HasPreview));
        preview.Dispose();
    }
}

internal sealed class AgentAssistantItem(Guid? turnId, DateTimeOffset timestamp, string? projectDirectory)
    : AgentMessageItem(turnId, timestamp), IDisposable
{
    public ObservableStringBuilder Markdown { get; } = new();
    public override string Text => Markdown.ToString();
    public bool ReceivedCompletion { get; private set; }
    public bool IsFinalTurnResponse { get; private set => Set(ref field, value); }
    public bool CanCopy => IsFinalTurnResponse && !string.IsNullOrWhiteSpace(Text);
    // Whether a message began the turn, which can be sent again.
    public bool CanRetry { get; private set => Set(ref field, value); }
    public IReadOnlyList<AgentImagePreview> Images { get; private set => Set(ref field, value); } = [];

    public void Append(string text)
    {
        Markdown.Append(text);
        Notify(nameof(Text));
    }

    public void Complete(string text)
    {
        bool refreshImages = !ReceivedCompletion || Text != text;
        ReceivedCompletion = true;
        if (Text != text)
        {
            Markdown.Clear();
            Append(text);
        }
        if (refreshImages)
            UpdateImages(text);
    }

    public void MarkFinal(bool canRetry = true)
    {
        if (!ReceivedCompletion)
            UpdateImages(Text);
        CanRetry = canRetry && HasTurn;
        IsFinalTurnResponse = true;
        Notify(nameof(CanCopy));
    }

    private void UpdateImages(string text)
    {
        Dispose();
        Images = AgentMarkdownImages.GetPreviews(text, projectDirectory);
    }

    public void Dispose()
    {
        var images = Images;
        Images = [];
        foreach (var image in images)
            image.Dispose();
    }
}

internal sealed partial class AgentReasoningItem(Guid? turnId, DateTimeOffset startedAt) : AgentTimelineItemViewModel(turnId)
{
    // A summary of thoughts comes in paragraphs that begin with a bold line, and often are no more than that.
    [GeneratedRegex(@"^\*\*((?:(?!\*\*).)+)\*\*[ \t]*\r?$", RegexOptions.Multiline)]
    private static partial Regex HeadingPattern();

    internal AgentToolGroupItem? Group { get; set; }
    public string Summary { get; private set => Set(ref field, value); } = AgentStrings.Thinking;
    public bool IsFinished { get; private set => Set(ref field, value); }
    public bool CanGroup => TurnId.HasValue && IsFinished;
    public bool IsExpanded { get; set => Set(ref field, value); }

    // What the row of a thought in the timeline says: what it is about, if a summary tells, and how long the agent has had it,
    // as the live status said before it, and then how long it took.
    public string Title => IsFinished ? Summary : Heading is null ? ThinkingFor(Elapsed)
        : string.Format(CultureInfo.CurrentCulture, AgentStrings.ThinkingAboutForSeconds, Heading, Math.Floor(Elapsed.TotalSeconds));

    private TimeSpan Elapsed => DateTimeOffset.UtcNow - startedAt;

    // The latest heading of a summary.
    public string? Heading { get; private set; }

    public string Text
    {
        get;
        set
        {
            if (!Set(ref field, value))
                return;
            Heading = value.StartsWith("**", StringComparison.Ordinal) ? HeadingPattern().Matches(value).LastOrDefault()?.Groups[1].Value : null;
            Notify(nameof(PlainText), nameof(Title));
        }
    } = "";

    // As the view shows it, which knows no Markdown.
    public string PlainText => (Heading is null ? Text : HeadingPattern().Replace(Text, "$1")).TrimEnd();

    internal static string ThinkingFor(TimeSpan elapsed) => elapsed >= TimeSpan.FromSeconds(1)
        ? string.Format(CultureInfo.CurrentCulture, AgentStrings.ThinkingForSeconds, Math.Floor(elapsed.TotalSeconds))
        : AgentStrings.ThinkingInProgress;

    public void RefreshElapsed() => Notify(nameof(Title));

    public void Finish(DateTimeOffset timestamp)
    {
        if (IsFinished)
            return;
        Summary = string.Format(CultureInfo.CurrentCulture, AgentStrings.ThoughtForSeconds,
            Math.Max(0, (timestamp - startedAt).TotalSeconds));
        IsFinished = true;
        Notify(nameof(Title));
    }
}

internal sealed class AgentTurnStatsItem(Guid? turnId, DateTimeOffset startedAt, int segment = 0) : AgentTimelineItemViewModel(turnId)
{
    private AgentTurnCompleted? _completed;
    private long? _elapsedMs;

    public int Segment { get; } = segment;
    public bool IsRunning => _elapsedMs is null;
    public string WorkTime => Duration is { } duration
        ? string.Format(CultureInfo.CurrentCulture, AgentStrings.TurnWorkedFor, duration)
        : string.Format(CultureInfo.CurrentCulture, AgentStrings.TurnWorkingFor,
            AgentTurnTime.Format((long)(DateTimeOffset.UtcNow - startedAt).TotalMilliseconds));

    public void RefreshElapsed() => Notify(nameof(WorkTime));

    public void Finish(AgentTimelineEvent entry)
    {
        _completed = entry as AgentTurnCompleted;
        _elapsedMs = (Segment == 0 ? _completed?.DurationMs : null) ?? (long)(entry.Timestamp - startedAt).TotalMilliseconds;
        Notify(null);
    }

    public string Detail => string.Join(Environment.NewLine, new[]
    {
        Duration,
        FormatCount(_completed?.InputTokens, AgentStrings.TurnInputTokens),
        FormatCount(_completed?.OutputTokens, AgentStrings.TurnOutputTokens),
        FormatCount(_completed?.CachedInputTokens, AgentStrings.TurnCachedInputTokens)
    }.Where(value => !string.IsNullOrWhiteSpace(value)));

    private string? Duration => _elapsedMs is { } milliseconds
        ? AgentTurnTime.Format(milliseconds, fractionalSeconds: true) : null;

    private static string? FormatCount(long? count, string format) => count is { } value
        ? string.Format(CultureInfo.CurrentCulture, format, value.ToString("N0", CultureInfo.CurrentCulture)) : null;
}

internal static class AgentTurnTime
{
    public static string Format(long milliseconds, bool fractionalSeconds = false)
    {
        long elapsed = Math.Max(0, milliseconds);
        long seconds = elapsed / 1000;
        var culture = CultureInfo.CurrentCulture;
        if (seconds >= 3600)
            return string.Format(culture, AgentStrings.TurnDurationHours, seconds / 3600, seconds / 60 % 60, seconds % 60);
