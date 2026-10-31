using System.Text.Json;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Configuration;
using Beutl.Editor.Models;
using Beutl.Graphics.Rendering;
using Beutl.Logging;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.RemoteControl;
using Microsoft.Extensions.Logging;
using Bitmap = Beutl.Media.Bitmap;

namespace Beutl.PreviewStreaming;

// A scene of a loaded project, for a phone to play (#5544).
internal sealed record RemotePlaybackScene(Scene Scene, string Path, SceneRenderServices Services, UIToneMappingOperator ToneMapping);

// A phone's playback of a project (#5544): its own playhead, independent of the desktop's, and the stream that shows it.
// The scene is rendered with a renderer of its own on the render thread, as an agent's render_frame does, so the
// desktop's player, playhead and audio are untouched. Frames are rendered only while a stream is open: one when the
// paused picture changes, and while playing at the stream's frame rate.
internal sealed class RemotePlayback : IAsyncDisposable
{
    // The phone is the one viewer of its stream.
    internal const string ViewerId = "phone";
    private static readonly MediaTime s_audioBlock = MediaTime.FromSeconds(1);
    private static readonly MediaTime s_audioLookahead = MediaTime.FromSeconds(2);

    private readonly ILogger _logger = Log.CreateLogger<RemotePlayback>();
    private readonly object _gate = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _audioWake = new(0, 1);
    private readonly Action<RemotePlaybackState> _changed;
    private readonly Action<RemotePreviewSignal> _signal;
    private readonly Action<IRemoteTransport>? _acceptDataChannel;
    private readonly SemaphoreSlim _streamGate = new(1, 1);
    private readonly Task _loop;
    private readonly Task _audioLoop;
    private RemotePlaybackScene _scene;
    private bool _playing;
    // The playhead, in time from the scene's start, at _anchorClock.
    private MediaTime _anchor;
    private TimeSpan _anchorClock;
    private long _playbackId = 1;
    private RemotePlaybackResolution _resolution = RemotePlaybackResolution.Full;
    private RemotePreviewQuality _quality = RemotePreviewQuality.Full;
    private MobilePreviewServer? _server;
    private bool _disposed;
    // Used on the audio loop only; the composer is created and disposed on ComposeThread.
    private SceneComposer? _audioComposer;
    private (Scene Scene, int SampleRate, AudioChannelLayout ChannelLayout, long PlaybackId)? _audioComposerKey;
    private MediaTime _audioNext;
    private long _lastAudioPlaybackId = -1;
    private long _audioEpoch;
    private long _lastAudioEpoch = -1;
    private bool _audioActive;
    private bool _audioFailureLogged;
    // Used on the render thread only.
    private SceneRenderer? _renderer;
    private (Scene Scene, PixelSize Size, float Scale) _rendererKey;

    internal RemotePlayback(string projectId, RemotePlaybackScene scene, Action<RemotePlaybackState> changed,
        Action<RemotePreviewSignal> signal, Action<IRemoteTransport>? acceptDataChannel = null)
    {
        ProjectId = projectId;
        _scene = scene;
        _changed = changed;
        _signal = signal;
        _acceptDataChannel = acceptDataChannel;
        Attach(scene);
        _loop = Task.Run(RunAsync);
        _audioLoop = Task.Run(RunAudioAsync);
    }

    internal string ProjectId { get; }

    internal Scene Scene { get { lock (_gate) return _scene.Scene; } }

    // A frame was rendered and published at this time from the scene's start; for tests.
    internal event Action<MediaTime, Bitmap>? FrameRendered;

    // An audio block was composed at this time from the scene's start; for tests.
    internal event Action<AudioFrameSnapshot>? AudioPublished;

    // Whether the audio loop is actively composing audio now; for tests.
    internal bool IsAudioActive { get { lock (_gate) return _audioActive; } }

    // The playback ID the next audio block carries; for tests.
    internal long PlaybackId { get { lock (_gate) return _playbackId; } }

    // The stream's server once the phone has offered, for tests.
    internal MobilePreviewServer? Server { get { lock (_gate) return _server; } }

    internal string ScenePath { get { lock (_gate) return _scene.Path; } }

    internal RemotePlaybackState State()
    {
        lock (_gate) return StateLocked();
    }

    internal RemotePlaybackState SetScene(RemotePlaybackScene scene)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(scene.Scene, _scene.Scene))
            {
                Detach(_scene);
                Attach(scene);
                _playing = false;
                _anchor = MediaTime.Zero;
                _playbackId++;
                if (_server is { } server)
                {
                    server.SetPlaybackClock(_playbackId, _anchor.ToSeconds());
                    server.ClearAudio();
                }
            }
            _scene = scene;
        }
        return Changed();
    }

    internal RemotePlaybackState Play()
    {
        lock (_gate)
        {
            if (!_playing)
            {
                var position = PositionLocked();
                // Playing from the last frame starts again from the first.
                _anchor = position >= LastFrameLocked() ? MediaTime.Zero : position;
                _anchorClock = _clock.Elapsed;
                _playing = true;
                _playbackId++;
                if (_server is { } server)
                {
                    server.SetPlaybackClock(_playbackId, _anchor.ToSeconds());
                    server.ClearAudio();
                }
            }
        }
        return Changed();
    }

    internal RemotePlaybackState Pause()
    {
        lock (_gate)
        {
            bool paused = _playing;
            PauseLocked();
            if (paused) _server?.ClearAudio();
        }
        return Changed();
    }

    internal RemotePlaybackState Seek(double seconds)
    {
        if (!double.IsFinite(seconds))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The time must be a number of seconds.");
        lock (_gate)
        {
            _anchor = FrameAtOrBefore(MediaTime.FromSeconds(Math.Max(0, seconds)));
            _anchorClock = _clock.Elapsed;
            _playbackId++;
            if (_server is { } server)
            {
                server.SetPlaybackClock(_playbackId, _anchor.ToSeconds());
                server.ClearAudio();
            }
        }
        return Changed();
    }

    internal RemotePlaybackState Step(int frames)
    {
        lock (_gate)
        {
            bool wasPlaying = _playing;
            PauseLocked();
            Rational rate = _scene.Scene.GetFrameRate();
            long frame = _anchor.ToFrame(rate, MidpointRounding.ToZero) + frames;
            _anchor = FrameAtOrBefore(MediaTime.FromFrames(Math.Max(0, frame), rate));
            if (wasPlaying) _server?.ClearAudio();
        }
        return Changed();
    }

    internal RemotePlaybackState SetResolution(RemotePlaybackResolution resolution)
    {
        if (!Enum.IsDefined(resolution))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "Unknown resolution.");
        lock (_gate) _resolution = resolution;
        return Changed();
    }

    internal void SetQuality(RemotePreviewQuality quality)
    {
        if (!Enum.IsDefined(quality))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "Unknown quality.");
        lock (_gate)
        {
            if (_quality == quality) return;
            bool hadAudio = HasAudio(_quality);
            _quality = quality;
            // The server starts again from a key frame at the new settings; a playing stream also renders at its rate.
            _server?.SetQuality(ViewerId, quality);
            // A switch between two qualities with sound leaves the sound playing.
            if (hadAudio != HasAudio(quality))
            {
                _audioEpoch++;
                if (hadAudio) _server?.ClearAudio();
            }
        }
        Changed();
    }

    private static bool HasAudio(RemotePreviewQuality quality) => quality != RemotePreviewQuality.Background;

    // Starts the stream on the first offer; a later offer replaces the peer connection.
    internal async Task OfferAsync(RemotePreviewOfferParams offer, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(offer.ConnectionId) || offer.ConnectionId.Length > 64)
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The connection ID must have 1 to 64 characters.");
        if (string.IsNullOrEmpty(offer.Sdp))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The offer has no SDP.");
        var signal = JsonSerializer.SerializeToElement(new
        {
            type = "offer",
            connectionId = offer.ConnectionId,
            sdp = offer.Sdp,
            hdr = offer.Hdr,
            relayOnly = offer.RelayOnly,
            iceServers = (offer.IceServers ?? []).Select(server => new
            {
                urls = server.Urls ?? [],
                username = server.Username,
                credential = server.Credential
            })
        });
        await SignalAsync(signal, start: true, cancellationToken).ConfigureAwait(false);
        Changed();
    }

    internal Task CandidateAsync(RemotePreviewCandidateParams candidate, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(candidate.Candidate))
            throw new RemoteRpcException(RemoteErrorCodes.InvalidParams, "The candidate is empty.");
        var signal = JsonSerializer.SerializeToElement(new
        {
            type = "candidate",
            connectionId = candidate.ConnectionId,
            candidate = new { candidate = candidate.Candidate, sdpMid = candidate.SdpMid ?? "0" }
        });
        return SignalAsync(signal, start: false, cancellationToken);
    }

    private async Task SignalAsync(JsonElement signal, bool start, CancellationToken cancellationToken)
    {
        await _streamGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            MobilePreviewServer? server;
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                server = _server;
            }
            if (server is null)
            {
                // A candidate before any offer belongs to nothing.
                if (!start) return;
                server = MobilePreviewServer.StartDirect(ViewerId, (_, message) => OnServerSignal(message));
                if (_acceptDataChannel is { } accept) server.ControlTransportOpened += accept;
                bool disposed;
                lock (_gate)
                {
                    disposed = _disposed;
                    if (!disposed)
                    {
                        _server = server;
                        _audioEpoch++;
                        server.SetQuality(ViewerId, _quality);
                        if (_playing) server.SetPlaybackClock(_playbackId, PositionLocked().ToSeconds());
                    }
                }
                if (disposed)
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                    throw new ObjectDisposedException(nameof(RemotePlayback));
                }
            }
            await server.SignalAsync(ViewerId, signal, cancellationToken).ConfigureAwait(false);
        }
        finally { _streamGate.Release(); }
        // A new peer needs the paused picture.
        if (start) Wake();
    }

    // The desktop closed the project: the phone's last state shows the playback stopped, then it ends.
    internal Task EndAsync()
    {
        RemotePlaybackState state;
        lock (_gate)
        {
            bool paused = _playing;
            PauseLocked();
            if (paused) _server?.ClearAudio();
            state = StateLocked() with { IsStreaming = false };
        }
        _changed(state);
        return DisposeAsync().AsTask();
    }

    // Ends the stream; the playhead stays where it is.
    internal async Task CloseStreamAsync()
    {
        MobilePreviewServer? server;
        await _streamGate.WaitAsync().ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                server = _server;
                _server = null;
            }
            if (server is not null) await server.DisposeAsync().ConfigureAwait(false);
        }
        finally { _streamGate.Release(); }
        Changed();
    }

    private void OnServerSignal(JsonElement message)
    {
        string? Read(string name) => message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        RemotePreviewSignal? signal = Read("type") switch
        {
            "answer" => new(ProjectId, RemotePreviewSignalType.Answer, Read("connectionId"), Sdp: Read("sdp"),
                Hdr: message.TryGetProperty("hdr", out var hdr) && hdr.ValueKind == JsonValueKind.True),
            "candidate" when message.TryGetProperty("candidate", out var candidate) && candidate.ValueKind == JsonValueKind.Object
                => new(ProjectId, RemotePreviewSignalType.Candidate, Read("connectionId"),
                    Candidate: candidate.TryGetProperty("candidate", out var line) ? line.GetString() : null,
                    SdpMid: candidate.TryGetProperty("sdpMid", out var mid) ? mid.GetString() : null),
            "state" => new(ProjectId, RemotePreviewSignalType.State, Read("connectionId"), State: Read("state")),
            "error" => new(ProjectId, RemotePreviewSignalType.Error, Read("connectionId"), Message: Read("message")),
            // The browser viewer's own messages, such as control results, do not concern the phone.
            _ => null
        };
        if (signal is not null) _signal(signal);
    }

    private RemotePlaybackState Changed()
    {
        RemotePlaybackState state;
        lock (_gate) state = StateLocked();
        Wake();
        _changed(state);
        return state;
    }

    private void Attach(RemotePlaybackScene scene)
    {
        scene.Scene.Edited += OnSceneEdited;
        scene.Scene.FrameSize.ValueChanged += OnFrameSizeChanged;
        scene.Scene.Duration.ValueChanged += OnDurationChanged;
        if (scene.Services.Fonts is { } fonts) fonts.Changed += OnFontsChanged;
    }

    private void Detach(RemotePlaybackScene scene)
    {
        scene.Scene.Edited -= OnSceneEdited;
        scene.Scene.FrameSize.ValueChanged -= OnFrameSizeChanged;
        scene.Scene.Duration.ValueChanged -= OnDurationChanged;
        if (scene.Services.Fonts is { } fonts) fonts.Changed -= OnFontsChanged;
    }

    private void OnSceneEdited(object? sender, EventArgs e)
    {
        // The picture a paused stream shows changed; a playing one renders its next frame anyway.
        Wake();
    }

    // A font was put into the project or taken out of it, so a paused stream shows its text anew.
    private void OnFontsChanged(object? sender, EventArgs e) => Wake();

    // The resolutions the phone chooses from changed, and a paused stream shows the resized picture.
    private void OnFrameSizeChanged(object? sender, PropertyValueChangedEventArgs<PixelSize> e) => Changed();

    // A shorter scene can end before the paused playhead, which then shows its new last frame.
    private void OnDurationChanged(object? sender, PropertyValueChangedEventArgs<MediaTime> e)
    {
        // Kept there, so stepping starts from it and a longer scene later does not move it back.
        lock (_gate)
        {
            if (!_playing) _anchor = PositionLocked();
        }
        Changed();
    }

    private void Wake()
    {
        Wake(_wake);
        Wake(_audioWake);
