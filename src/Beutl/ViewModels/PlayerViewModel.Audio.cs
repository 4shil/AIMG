using System.Runtime.Versioning;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Platforms.AVFoundation;
using Beutl.Audio.Platforms.XAudio2;
using Beutl.Editor.Models;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using AudioContext = Beutl.Audio.Platforms.OpenAL.AudioContext;

namespace Beutl.ViewModels;

public partial class PlayerViewModel
{
    internal void PublishAudioSnapshot(AudioBuffer? audio, MediaTime startTime)
    {
        // An abandoned audio task may still publish after disposal begins.
        if (audio == null || _isDisposing) return;

        // Always publish so the ReplaySubject retains the latest snapshot — a
        // visualizer tab opened after this point can replay it on subscribe.
        var interleaved = new float[audio.SampleCount * audio.ChannelCount];
        AudioConversion.Interleave(audio, interleaved);
        // Teardown completes the subject so a racing publish is ignored.
        _audioFramePushed.OnNext(new AudioFrameSnapshot(interleaved, audio.SampleRate, audio.ChannelCount, startTime)
        {
            PlaybackId = Interlocked.Read(ref _previewPlaybackId)
        });
    }

    private void PublishPlaybackAudio(AudioBuffer audio, MediaTime start, MediaTime playbackStart, LoopPlayback? loop)
    {
        if (loop == null)
        {
            PublishAudioSnapshot(audio, start);
            return;
        }

        if (_isDisposing) return;
        long sample = (start - playbackStart).ToSamples(audio.SampleRate, MidpointRounding.AwayFromZero);
        int channels = audio.ChannelCount;
        var interleaved = new float[audio.SampleCount * channels];
        AudioConversion.Interleave(audio, interleaved);
        int offset = 0;
        while (offset < audio.SampleCount && loop.TryGetAudioSlice(sample + offset, audio.SampleCount - offset,
                   out TimeRange range, out int length))
        {
            float[] samples = offset == 0 && length == audio.SampleCount
                ? interleaved
                : interleaved[(offset * channels)..((offset + length) * channels)];
            _audioFramePushed.OnNext(new AudioFrameSnapshot(samples, audio.SampleRate, channels, range.Start)
            {
                PlaybackId = Interlocked.Read(ref _previewPlaybackId),
                OutputTime = playbackStart + MediaTime.FromSamples(sample + offset, audio.SampleRate)
            });
            offset += length;
        }
    }

    Task<AudioFrameSnapshot?> IPreviewPlayer.ComposeAudioAsync(MediaTime start, MediaTime duration, CancellationToken ct)
        => ComposeAudioCoreAsync(start, duration, window: false, ct);

    // The editor's composer reads on to the scene end, rebuilding every sound there for a window that jumps (#4929).
    Task<AudioFrameSnapshot?> IPreviewPlayer.ComposeAudioWindowAsync(MediaTime start, MediaTime duration, CancellationToken ct)
        => ComposeAudioCoreAsync(start, duration, window: true, ct);

    private async Task<AudioFrameSnapshot?> ComposeAudioCoreAsync(MediaTime start, MediaTime duration, bool window, CancellationToken ct)
    {
        // Admit auxiliary composition alongside history mutations on the UI thread.
        return await await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() =>
        {
            lock (_renderRequestLock)
            {
                if (_isDisposing || _isPausing)
                    return Task.FromResult<AudioFrameSnapshot?>(null);

                SceneComposer? composer = EditViewModel.Composer.Value;
                if (composer == null || composer.IsDisposed)
                    return Task.FromResult<AudioFrameSnapshot?>(null);

                return ComposeThread.Dispatcher.InvokeAsync(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (_isDisposing || _isPausing || composer.IsDisposed)
                        return (AudioFrameSnapshot?)null;

                    SceneCompositor compositor = composer.Compositor;
                    Scene scene = compositor.Scene;
                    // Choose the graph on the compose thread because playback may have started
                    // while this request was queued. Its input cursor and decoders stay independent.
                    using SceneComposer? auxiliary = window || IsPlaybackActive
                        ? new SceneComposer(scene, compositor.Services, disableResourceShare: true,
                            forceOriginalSource: compositor.ForceOriginalSource)
                        {
                            SampleRate = composer.SampleRate,
                            ChannelLayout = composer.ChannelLayout,
                        }
                        : null;

                    AudioBuffer? audio;
                    try
                    {
                        MediaTime sceneEnd = scene.Start.Value + scene.Duration.Value;
                        audio = window
                            ? auxiliary!.ComposeWindow(new TimeRange(start, duration), sceneEnd)
                            : (auxiliary ?? composer).ComposePlayback(new TimeRange(start, duration), sceneEnd);
                    }
                    catch (ObjectDisposedException)
                    {
                        // TOCTOU: the UI thread can dispose the composer between the IsDisposed re-check above
                        // and this call (lockless rebuild-by-replacement on a frame-size change). Degrade to
                        // "no audio" rather than surfacing the race as a throw on a throwaway background compose.
                        return (AudioFrameSnapshot?)null;
                    }

                    using (audio)
                    {
                        if (audio == null) return (AudioFrameSnapshot?)null;

                        var interleaved = new float[audio.SampleCount * audio.ChannelCount];
                        AudioConversion.Interleave(audio, interleaved);
                        return (AudioFrameSnapshot?)new AudioFrameSnapshot(interleaved, audio.SampleRate, audio.ChannelCount, start);
                    }
                }, ct: ct);
            }
        }, Avalonia.Threading.DispatcherPriority.Normal, ct);
    }

    private async Task PlayAudio(
        Scene scene,
        AudioPlaybackClock clock,
        MediaTime startTime,
        int sampleRate,
        int generation,
        CancellationToken playbackToken,
        LoopPlayback? loop)
    {
        try
        {
            playbackToken.ThrowIfCancellationRequested();
            AudioChannelLayout projectLayout = EditViewModel.Composer.Value.ChannelLayout;
            bool useMultichannelBackend = AudioPlaybackOutput.UseMultichannelBackend(projectLayout);
            if (OperatingSystem.IsWindows())
            {
                using var audioContext = new XAudioContext(useDeviceDefaults: useMultichannelBackend);
                await PlayWithXA2(audioContext, projectLayout, useMultichannelBackend,
                    scene, clock, startTime, sampleRate, generation, playbackToken, loop).ConfigureAwait(false);
            }
            else
            {
                await Task.Run(async () =>
                {
                    playbackToken.ThrowIfCancellationRequested();
                    if (OperatingSystem.IsMacOS() && useMultichannelBackend)
                    {
                        using var renderer = AudioPlaybackOutput.TryCreateAVSampleBufferRenderer(
                            projectLayout, isMacOS: true,
                            () => OperatingSystem.IsMacOS()
                                ? new AVSampleBufferAudioRenderer(projectLayout, sampleRate)
                                : throw new PlatformNotSupportedException(), _logger);
                        if (renderer != null)
                        {
                            try
                            {
                                await PlayWithAVSampleBufferRenderer(renderer, scene, clock, startTime,
                                    sampleRate, projectLayout.ChannelCount, generation, playbackToken, loop).ConfigureAwait(false);
                                return;
                            }
                            catch (AVSampleBufferAudioRendererException ex) when (!clock.StartedTask.IsCompleted)
                            {
                                // Only failures before startup is signaled fall back; later failures use PlayAudio's error handler.
                                _logger.LogWarning(ex, "AVSampleBufferAudioRenderer failed; falling back to OpenAL Soft.");
                            }
                        }

                        playbackToken.ThrowIfCancellationRequested();
                        if (!IsPlaying.Value || !_sessionGuard.Owns(generation)) return;
                    }

                    using var audioContext = new AudioContext(soft: useMultichannelBackend);
                    await PlayWithOpenAL(audioContext, projectLayout,
                        scene, clock, startTime, sampleRate, generation, playbackToken, loop);
                }, playbackToken);
            }
        }
        catch (OperationCanceledException) when (playbackToken.IsCancellationRequested || !_sessionGuard.Owns(generation))
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception occurred during audio playback.");
            // On the UI thread, like the other playback state changes.
            await TryApplyOnUIThreadAsync(generation, () =>
            {
                EditViewModel.GetRequiredService<INotificationService>().ShowError(MessageStrings.UnexpectedError,
                    MessageStrings.AudioPlaybackException);
                IsPlaying.Value = false;
            });
        }
        finally
        {
            loop?.FinishAudio();
            clock.Pause();
        }
    }

    private async Task CancelPlaybackAsync(CancellationTokenSource source)
    {
        try
        {
            // CancelAsync sets the token immediately, but runs native Stop callbacks off the UI
            // thread. The backend deadline must also cover a Stop callback that never returns.
            await source.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An exception occurred while cancelling audio playback.");
        }
    }

    internal (AudioBuffer? Audio, MediaTime SceneEnd) FillAudioData(
        MediaTime time, Scene scene, int generation, CancellationToken playbackToken)
    {
        return ComposeThread.Dispatcher.Invoke(() =>
        {
            // This check must be inside the dispatch: a buffer queued before Pause can execute
            // after its drain barrier. A stopping or retired session must not read scene state,
            // including the interval before a queued PauseCore has retired the generation.
            if (_isPausing || playbackToken.IsCancellationRequested || !_sessionGuard.Owns(generation))
                return ((AudioBuffer?)null, MediaTime.Zero);

            MediaTime sceneEnd = GetPlaybackEnd(scene);
