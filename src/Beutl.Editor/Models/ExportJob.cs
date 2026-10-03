using Beutl.Editor;
using Beutl.Extensibility;
using Beutl.IO;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Models;

/// <summary>
/// One export of a scene with one encoder, without any UI: stages the output beside the destination, lets the caller
/// set up the controller, builds the providers from what the controller writes, encodes, and publishes the result.
/// The caller keeps what differs between exports, such as how settings are chosen, how progress is shown and which
/// encoder to fall back to.
/// </summary>
internal sealed class ExportJob(Scene scene, FontManager fonts, DecoderRegistry decoders)
{
    public Scene Scene { get; } = scene ?? throw new ArgumentNullException(nameof(scene));

    public required Rational FrameRate { get; init; }

    public required int SampleRate { get; init; }

    public float RenderScale { get; init; } = 1f;

    /// <summary>Called with the rendered scene after each frame; see <see cref="ExportMediaProviders"/>.</summary>
    public Action<Scene>? OnFrameRendered { get; init; }

    /// <summary>
    /// Sets up the controller before anything renders: its settings, and any check that should fail the export up
    /// front. <see cref="EncodingController.IsVideoEnabled"/> and <see cref="EncodingController.IsAudioEnabled"/> are
    /// read after it returns.
    /// </summary>
    public Func<EncodingController, CancellationToken, ValueTask>? PrepareAsync { get; init; }

