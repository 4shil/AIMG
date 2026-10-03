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
