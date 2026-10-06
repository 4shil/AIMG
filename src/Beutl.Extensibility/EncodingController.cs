using Beutl.Media;
using Beutl.Media.Encoding;

namespace Beutl.Extensibility;

public abstract class EncodingController(string outputFile)
{
    public string OutputFile { get; } = outputFile;

    /// <summary>
    /// Gets the files <see cref="Encode"/> wrote, which Beutl publishes together after it returns.
    /// By default this is only <see cref="OutputFile"/>.
    /// </summary>
    /// <remarks>
    /// To write several files, such as an image sequence, write them next to <see cref="OutputFile"/> and return
    /// their paths here. That folder may be a temporary one: each file reaches the folder the user chose under
    /// its own name. A failed or cancelled export puts back, as far as it can, the files it replaced there; the
    /// export's error names any file it could not put back and, when publishing failed, the folder that keeps the
    /// new files. Files in other folders are refused.
    /// This is read after <see cref="Encode"/> returns, on any thread.
    /// </remarks>
    public virtual IReadOnlyList<string> OutputFiles => [OutputFile];

    public abstract VideoEncoderSettings VideoSettings { get; }

    public abstract AudioEncoderSettings AudioSettings { get; }

    /// <summary>Whether the selected settings and container use the graphics pass.</summary>
    public virtual bool IsVideoEnabled => true;

    /// <summary>Whether the selected settings and container use the audio pass.</summary>
    public virtual bool IsAudioEnabled => true;

    /// <summary>
    /// Optional target SDR color space when the encoder consumes premultiplied 8-bit BGRA frames directly.
