using System.Reactive.Subjects;
using System.Runtime.ExceptionServices;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Extensibility;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.ProjectSystem;

namespace Beutl.Models;

/// <summary>
/// The frame and sample providers an export passes to <see cref="EncodingController.Encode"/>, built from what the
/// controller writes: a side the output format cannot hold gets an empty provider, so it neither renders nor reaches
/// the encoder.
/// </summary>
internal sealed class ExportMediaProviders : IDisposable
{
    private readonly Subject<MediaTime> _frameProgress = new();
    private readonly Subject<MediaTime> _sampleProgress = new();
    private SceneRenderer? _renderer;
    private FrameProviderImpl? _frameProvider;
    private SceneComposer? _composer;
    private SampleProviderImpl? _sampleProvider;

    private ExportMediaProviders()
    {
    }

    public IFrameProvider FrameProvider => (IFrameProvider?)_frameProvider ?? DisabledMediaProvider.Instance;

    public ISampleProvider SampleProvider => (ISampleProvider?)_sampleProvider ?? DisabledMediaProvider.Instance;

    /// <summary>Signals the time of each frame as the encoder reads it; silent when video is disabled.</summary>
    public IObservable<MediaTime> FrameProgress => _frameProgress;

    /// <summary>Signals the time of each block of samples as the encoder reads it; silent when audio is disabled.</summary>
    public IObservable<MediaTime> SampleProgress => _sampleProgress;

    internal static ExportMediaProviders Create(
        Scene scene,
        FontManager fonts,
        bool videoEnabled,
        bool audioEnabled,
        float renderScale,
        Rational frameRate,
        int sampleRate,
