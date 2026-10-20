using System.Net;
using System.Text;

namespace Beutl.Editor.Services.Captions;

public sealed class WebVttCaptionCodec : ICaptionDecoder, ICaptionEncoder
{
    public CaptionFormatId Format => CaptionFormats.WebVtt;

    public CaptionImportResult Decode(string content)
    {
        ArgumentNullException.ThrowIfNull(content);

        string[] lines = CaptionTextUtilities.GetLines(content);
        if (!IsHeader(lines[0]))
        {
            return CaptionImportResult.Failure(
            [
                new CaptionDiagnostic(
                    CaptionDiagnosticKinds.InvalidHeader,
                    "A WebVTT document must begin with WEBVTT."),
            ]);
        }

        var cues = new List<CaptionCue>();
        var errors = new List<CaptionDiagnostic>();
        int index = 1;

        while (index < lines.Length && lines[index].Length > 0)
        {
            if (lines[index].Contains("-->", StringComparison.Ordinal))
                break;
            index++;
        }

        while (index < lines.Length)
        {
            while (index < lines.Length && lines[index].Length == 0)
                index++;

            if (index >= lines.Length)
                break;

            if (IsBlock(lines[index], "NOTE"))
            {
                SkipBlock(lines, ref index);
                continue;
            }
            if (IsBlock(lines[index], "STYLE") || IsBlock(lines[index], "REGION"))
            {
                errors.Add(new CaptionDiagnostic(
                    CaptionDiagnosticKinds.UnsupportedMarkup,
                    "WebVTT STYLE and REGION blocks cannot be represented and were removed."));
                SkipBlock(lines, ref index);
                continue;
            }

            if (!lines[index].Contains("-->", StringComparison.Ordinal))
            {
                index++;
                if (index >= lines.Length || !lines[index].Contains("-->", StringComparison.Ordinal))
                {
                    errors.Add(new CaptionDiagnostic(
                        CaptionDiagnosticKinds.InvalidStructure,
                        "The WebVTT cue identifier is not followed by a timing line."));
                    SkipBlock(lines, ref index);
                    continue;
                }
            }

            string timingLine = lines[index];
            index++;
            bool timingIsValid = TryParseTiming(
                timingLine,
                errors,
                out TimeSpan start,
                out TimeSpan end);

            int textStart = index;
            while (index < lines.Length && lines[index].Length > 0)
                index++;

            if (timingIsValid)
            {
                string payload = string.Join('\n', lines[textStart..index]);
                ParsedWebVttText parsed = ParseText(payload);
                AddUnsupportedTextDiagnostics(parsed, errors);
                CaptionMetadata metadata = parsed.Classes is null
                    ? CaptionMetadata.Empty
                    : CaptionMetadata.Empty.Set(CaptionMetadataKeys.WebVttClasses, parsed.Classes);
                cues.Add(new CaptionCue(
                    start,
                    end,
                    parsed.Text,
                    parsed.Speaker,
                    parsed.Language,
                    metadata));
            }
        }

        var document = new CaptionDocument(cues);
        return cues.Count > 0
            || errors.All(error => error.Kind == CaptionDiagnosticKinds.UnsupportedMarkup)
            ? CaptionImportResult.Imported(document, errors)
            : CaptionImportResult.Failure(errors);
    }

    public string Encode(CaptionDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);

        var builder = new StringBuilder("WEBVTT\r\n\r\n");
        for (int i = 0; i < document.Count; i++)
        {
            CaptionCue cue = document[i];
            CaptionCodecUtilities.EnsureCueCanExport(cue, i);
            CaptionCodecUtilities.EnsureNoBlankCueLines(cue.Text, i, Format);
            ValidateMetadata(cue, i);
            (TimeSpan start, TimeSpan end) = CaptionCodecUtilities.QuantizeCue(
                cue,
                i,
                TimeSpan.TicksPerMillisecond);

            builder.Append(CaptionCodecUtilities.FormatWebVttTime(start));
            builder.Append(" --> ");
            builder.Append(CaptionCodecUtilities.FormatWebVttTime(end));
            builder.Append("\r\n");
            builder.Append(EncodeText(cue).Replace("\n", "\r\n", StringComparison.Ordinal));
            builder.Append("\r\n\r\n");
        }

        return builder.ToString();
    }

    private static void AddUnsupportedTextDiagnostics(
        ParsedWebVttText parsed, List<CaptionDiagnostic> errors)
    {
        if (parsed.HasMultipleVoiceSpans)
        {
            errors.Add(new CaptionDiagnostic(
                CaptionDiagnosticKinds.UnsupportedMarkup,
                "A WebVTT cue with multiple voice spans cannot be represented by one caption speaker."));
        }
        else if (parsed.HasPartialVoiceSpan)
        {
            errors.Add(new CaptionDiagnostic(
                CaptionDiagnosticKinds.UnsupportedMarkup,
                "A WebVTT voice span that does not cover the whole cue cannot be represented by one caption speaker."));
        }
        if (parsed.HasMultipleLanguageSpans)
        {
            errors.Add(new CaptionDiagnostic(
                CaptionDiagnosticKinds.UnsupportedMarkup,
                "A WebVTT cue with multiple language spans cannot be represented by one caption language."));
        }
        else if (parsed.HasPartialLanguageSpan)
        {
            errors.Add(new CaptionDiagnostic(
                CaptionDiagnosticKinds.UnsupportedMarkup,
                "A WebVTT language span that does not cover the whole cue cannot be represented by one caption language."));
        }
        if (parsed.HasUnsupportedInlineMarkup)
        {
            errors.Add(new CaptionDiagnostic(
                CaptionDiagnosticKinds.UnsupportedMarkup,
                "WebVTT inline formatting, ruby, and timestamp tags cannot be represented by a plain caption cue."));
        }
    }

    private static ParsedWebVttText ParseText(string payload)
    {
        ReadLeadingAnnotations(payload, out string? speaker, out string? language, out string? style);

        var plainText = new StringBuilder(payload.Length);
        int voiceSpanCount = 0;
        int voiceDepth = 0;
        bool hasTextOutsideVoiceSpan = false;
        int languageSpanCount = 0;
        int languageDepth = 0;
        bool hasTextOutsideLanguageSpan = false;
        bool hasUnsupportedInlineMarkup = false;
        for (int i = 0; i < payload.Length; i++)
        {
            if (payload[i] == '<')
            {
                int close = payload.IndexOf('>', i + 1);
                ReadOnlySpan<char> tagSpan = close >= 0
                    ? payload.AsSpan(i + 1, close - i - 1)
                    : [];
                if (close >= 0 && IsRecognizedCueTag(tagSpan))
                {
                    hasUnsupportedInlineMarkup |= IsUnsupportedInlineCueTag(tagSpan);
                    string tag = TrimWebVttWhitespace(tagSpan.ToString());
                    if (TryGetAnnotation(tag, "v", out string voiceAnnotation))
                    {
                        voiceSpanCount++;
                        if (voiceSpanCount == 1 && !hasTextOutsideVoiceSpan && speaker is null)
                        {
                            speaker = CanonicalizeVoiceAnnotation(
                                WebUtility.HtmlDecode(voiceAnnotation));
                        }
                        voiceDepth++;
                    }
                    else if (IsClosingTag(tag, "v") && voiceDepth > 0)
                    {
                        voiceDepth--;
                    }
                    else if (TryGetAnnotation(tag, "lang", out string languageAnnotation))
                    {
                        languageSpanCount++;
                        if (languageSpanCount == 1
                            && !hasTextOutsideLanguageSpan
                            && language is null)
                        {
                            language = WebUtility.HtmlDecode(
                                TrimWebVttWhitespace(languageAnnotation));
                        }
                        languageDepth++;
                    }
                    else if (IsClosingTag(tag, "lang") && languageDepth > 0)
                    {
                        languageDepth--;
                    }
                    i = close;
                    continue;
                }
            }

            plainText.Append(payload[i]);
            if (voiceDepth == 0)
                hasTextOutsideVoiceSpan = true;
            if (languageDepth == 0)
                hasTextOutsideLanguageSpan = true;
        }

        return new ParsedWebVttText(
            WebUtility.HtmlDecode(plainText.ToString()),
            EmptyToNull(speaker),
            EmptyToNull(language),
            EmptyToNull(style),
            voiceSpanCount > 1,
            voiceSpanCount > 0
                && (string.IsNullOrEmpty(speaker) || hasTextOutsideVoiceSpan),
            languageSpanCount > 1,
            languageSpanCount > 0
                && (string.IsNullOrEmpty(language) || hasTextOutsideLanguageSpan),
            hasUnsupportedInlineMarkup);
    }

    // Only the annotations before the first text or unknown tag are read here; the caller
    // rescans the whole payload, so the cursor is not returned.
    private static void ReadLeadingAnnotations(
        string payload, out string? speaker, out string? language, out string? style)
    {
        speaker = null;
        language = null;
        style = null;
        int position = 0;
        while (position < payload.Length && payload[position] == '<')
        {
            int close = payload.IndexOf('>', position + 1);
            if (close < 0)
                break;

            string tag = TrimWebVttWhitespace(payload[(position + 1)..close]);
            if (TryGetAnnotation(tag, "v", out string voiceAnnotation))
            {
                speaker ??= CanonicalizeVoiceAnnotation(WebUtility.HtmlDecode(voiceAnnotation));
            }
            else if (TryGetAnnotation(tag, "lang", out string languageAnnotation))
            {
                language ??= WebUtility.HtmlDecode(TrimWebVttWhitespace(languageAnnotation));
            }
            else if (tag.StartsWith("c.", StringComparison.OrdinalIgnoreCase))
            {
                style ??= WebUtility.HtmlDecode(tag[2..].Trim());
            }
            else
            {
                break;
