using System.Runtime.CompilerServices;
using Beutl.Animation;
using Beutl.Audio.Composing;
using Beutl.Audio.Effects;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.Serialization;
using Beutl.Threading;

namespace Beutl.Audio;

public sealed partial class SourceSound : IThumbnailsProvider
{
    // Waveforms are composed on one thread. Bound the strips, including decoder initialization,
    // so scrolling through short clips does not keep a decoder open for every visible element.
    internal static ThumbnailStripGate WaveformGate { get; } = new(2);

    private EventHandler? _thumbnailHandler;

    public ThumbnailsKind ThumbnailsKind => ThumbnailsKind.Audio;

    public event EventHandler? ThumbnailsInvalidated;

    protected override void OnAttachedToHierarchy(in HierarchyAttachmentEventArgs args)
    {
        base.OnAttachedToHierarchy(args);
        _thumbnailHandler = (_, _) => ThumbnailsInvalidated?.Invoke(this, EventArgs.Empty);
        Edited += _thumbnailHandler;
    }

    protected override void OnDetachedFromHierarchy(in HierarchyAttachmentEventArgs args)
    {
        base.OnDetachedFromHierarchy(args);
        if (_thumbnailHandler != null)
            Edited -= _thumbnailHandler;
        _thumbnailHandler = null;
    }

    public string? GetThumbnailsCacheKey()
    {
        string key = ThumbnailsCacheKey.Compute(
            CoreSerializer.SerializeToJsonObject(this),
            ["Source", "ChannelMap", "OffsetPosition", "Gain", "Pan", "Speed", "Effect"]);
        return RequiresResampledRangePreview(startChanges: true)
            ? $"{key}|start:{TimeRange.Value.Start.Flicks}|duration:{TimeRange.Value.Duration.Flicks}"
            : key;
    }

    // A slip moves the source offset while the clip's processing still runs on the same clock.
    internal bool RequiresResampledSlipPreview
        => Properties.Any(AnimationSampler.IsAnimated) || HasEnabledEffect(Effect.Value);

    internal bool RequiresResampledTrimPreview
        => Properties.Any(property => AnimationSampler.RequiresPreviewResampling(property, keyFrameGlobalClock: false))
            || HasEnabledEffect(Effect.Value);

    internal bool RequiresResampledRangePreview(bool startChanges)
        => Properties.Any(property => AnimationSampler.RequiresPreviewResampling(property, startChanges ? true : null))
            || HasEnabledEffect(Effect.Value);

    private static bool HasEnabledEffect(AudioEffect? effect)
        => effect is { IsEnabled.Value: true }
            && (effect is not AudioEffectGroup group || group.Children.Any(HasEnabledEffect));

    public async IAsyncEnumerable<(int Index, int Count, Bitmap Thumbnail)> GetThumbnailStripAsync(
        FontManager fonts,
        DecoderRegistry decoders,
        int maxWidth,
        int maxHeight,
        IThumbnailCacheService? cacheService,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        int startIndex = 0,
        int endIndex = -1)
    {
        await Task.CompletedTask;
        yield break;
    }

    public IAsyncEnumerable<WaveformChunk> GetWaveformChunksAsync(
        DecoderRegistry decoders, int chunkCount, int samplesPerChunk, IThumbnailCacheService? cacheService,
        CancellationToken cancellationToken = default)
        => GetWaveformChunksAsync(chunkCount, samplesPerChunk, cacheService, null, cancellationToken, decoders);

    internal async IAsyncEnumerable<WaveformChunk> GetWaveformChunksAsync(
        int chunkCount, int samplesPerChunk, IThumbnailCacheService? cacheService, IReadOnlyList<int>? indices,
        [EnumeratorCancellation] CancellationToken cancellationToken, DecoderRegistry? decoders)
    {
        TimeRange range = TimeRange.Value;
        if (chunkCount <= 0 || samplesPerChunk <= 0 || range.Duration <= MediaTime.Zero
            || indices is { Count: 0 } || !await WaveformGate.TryEnterAsync(cancellationToken).ConfigureAwait(false))
            yield break;

        try
        {
            bool stateful = HasEnabledEffect(Effect.Value) || Speed.Value != 100 || AnimationSampler.IsAnimated(Speed);
            bool canCache = cacheService != null && IsEnabled.Value && !Properties.Any(AnimationSampler.IsAnimated) && !HasEnabledEffect(Effect.Value);
            ProxyFingerprint? sourceFile = await GetSourceFingerprintAsync(cancellationToken).ConfigureAwait(false);

            string? key = canCache && decoders != null && sourceFile is { } identity
                ? FormattableString.Invariant(
                    $"{GetThumbnailsCacheKey()}|{decoders.CacheId}|{decoders.Version}|{identity.FileSizeBytes}|{identity.MtimeUtc.Ticks}|{range.Duration.Flicks}|{chunkCount}|{samplesPerChunk}")
                : null;
            IEnumerable<int> requested = indices == null
                ? Enumerable.Range(0, chunkCount)
                : indices.Where(i => i >= 0 && i < chunkCount).Distinct().Order();
            var misses = new List<int>();
            foreach (int index in requested)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (key != null && cacheService!.TryGetWaveform(key, new MediaTime(index), MediaTime.Zero, out float min, out float max))
                    yield return new WaveformChunk(index, min, max);
                else
                    misses.Add(index);
            }

            if (misses.Count == 0)
                yield break;

            if (decoders != null && sourceFile is { } fingerprint && CanUseAudioPeaks())
            {
                var remaining = new List<int>();
                var layout = new TimeRange(MediaTime.Zero, range.Duration);
                await foreach (var result in ReadPeaksAsync(decoders, fingerprint, layout, MediaTime.Zero, chunkCount, misses, cancellationToken)
                                   .ConfigureAwait(false))
                {
                    if (result.Peak is { } chunk)
                    {
                        Save(chunk);
                        yield return chunk;
                    }
                    else
                        remaining.Add(result.Index);
                }
                misses = remaining;
            }

            if (misses.Count == 0)
                yield break;

            using var resource = await ComposeThread.Dispatcher.InvokeAsync(
                () => ToResource(new CompositionContext(range.Start) { Decoders = decoders, IsThumbnail = true }),
                DispatchPriority.Low, cancellationToken).ConfigureAwait(false);
            if (cancellationToken.IsCancellationRequested
                || resource.Source is not { SampleRate: > 0, Duration: var sourceDuration } || sourceDuration <= MediaTime.Zero)
                yield break;

            int sampleRate = resource.Source.SampleRate;
            long totalSamples = range.Duration.ToSamples(sampleRate, MidpointRounding.ToZero);
            using var composer = new Composer { SampleRate = sampleRate };
            var frame = new CompositionFrame([resource], range, default, new CompositionEligibility([this]));
            var wanted = misses.ToHashSet();

            IEnumerable<int> work = stateful && totalSamples / chunkCount <= samplesPerChunk
                ? ContiguousWork()
                : misses;
            int largestChunk = (int)Math.Min(totalSamples / chunkCount, samplesPerChunk - 1) + 1;
            int batchSize = Math.Clamp(sampleRate / largestChunk, 1, 64);
            foreach (int[] batch in work.Chunk(batchSize))
            {
                var chunks = await ComposeThread.Dispatcher.InvokeAsync(() =>
                {
                    var values = new List<WaveformChunk>(batch.Length);
                    foreach (int index in batch)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        long start = Position(index);
                        int count = (int)Math.Min(Position(index + 1) - start, samplesPerChunk);
                        if (count == 0)
                            continue;

                        MediaTime time = range.Start + MediaTime.FromSamples(start, sampleRate);
                        if (Source.HasExpression || ChannelMap.HasExpression)
                        {
                            bool versionBumped = false;
                            resource.Reconcile(this, new CompositionContext(time) { Decoders = decoders, IsThumbnail = true }, ref versionBumped);
                        }

                        using var reads = new AudioReadScope();
                        using var buffer = composer.Compose(
                            new TimeRange(time, AudioProcessContext.GetDurationForSampleCount(count, sampleRate)), frame);
                        if (wanted.Contains(index) && buffer is { SampleCount: > 0 })
                        {
                            var (min, max) = MeasureMonoRange(buffer, count);
                            var chunk = new WaveformChunk(index, min, max);
                            if (!reads.HasFailures)
                                Save(chunk);
                            values.Add(chunk);
                        }
                    }
                    return values;
                }, DispatchPriority.Low, cancellationToken).ConfigureAwait(false);

                foreach (var chunk in chunks)
                    yield return chunk;
            }

            long Position(int index) => GetWaveformChunkSamplePosition(index, totalSamples, chunkCount);

            IEnumerable<int> ContiguousWork()
            {
                // Stateful processing resumes from the most recent seek made by the normal waveform.
                // A cached or invisible slot still supplies history when a later slot needs processing.
                int last = -1;
                foreach (int index in misses)
                {
                    int first = index;
                    while (first > last + 1 && Position(first) - Position(first - 1) <= samplesPerChunk)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        first--;
                    }
                    for (int i = first; i <= index; i++)
                        yield return i;
                    last = index;
                }
            }

            void Save(WaveformChunk chunk)
            {
                if (key != null)
                    cacheService!.SaveWaveform(key, new MediaTime(chunk.Index), chunk.MinValue, chunk.MaxValue);
            }
        }
        finally
        {
            WaveformGate.Release();
        }
    }

    private bool CanUseAudioPeaks()
        // Non-unity speed goes through the sinc resampler. Its interpolated peaks and
        // seek history cannot be recovered from unresampled extrema.
        => IsEnabled.Value && Speed.Value == 100 && !HasEnabledEffect(Effect.Value)
            && !Properties.Any(AnimationSampler.IsAnimated);

    private Task<ProxyFingerprint?> GetSourceFingerprintAsync(CancellationToken cancellationToken)
        => Source.Value is { HasUri: true } source
            ? Task.Run(() => ProxyFingerprint.TryFromFile(source.Uri.LocalPath, out var fingerprint)
                ? fingerprint : (ProxyFingerprint?)null, cancellationToken)
            : Task.FromResult<ProxyFingerprint?>(null);

    // The chunks' peaks from the peak reader of file, in order. A chunk it cannot measure comes back without a peak, and
    // so does every chunk when the file has no usable length.
    private async IAsyncEnumerable<(int Index, WaveformChunk? Peak)> ReadPeaksAsync(
        DecoderRegistry decoders, ProxyFingerprint file, TimeRange layout, MediaTime offsetDelta, int chunkCount,
        IReadOnlyList<int> indices, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var peaks = new AudioPeakReader(decoders, file, new AudioPeakReader.Mix(ChannelMap.Value, Gain.Value, Pan.Value));
        var metadata = await Task.Run(peaks.GetMetadata, cancellationToken).ConfigureAwait(false);
        if (metadata is not { Rate: > 0, Samples: > 0 and <= int.MaxValue })
        {
            foreach (int index in indices)
                yield return (index, null);
            yield break;
        }

        await foreach (var result in ReadPeakChunksAsync(
                           peaks, layout, OffsetPosition.Value + offsetDelta, metadata, chunkCount, indices, cancellationToken)
                           .ConfigureAwait(false))
            yield return result;
    }

    private static async IAsyncEnumerable<(int Index, WaveformChunk? Peak)> ReadPeakChunksAsync(
        AudioPeakReader peaks, TimeRange layout, MediaTime offset, (int Rate, long Samples) metadata,
        int chunkCount, IReadOnlyList<int> indices, [EnumeratorCancellation] CancellationToken ct)
    {
        var (sampleRate, sourceSamples) = metadata;
        long totalSamples = layout.Duration.ToSamples(sampleRate, MidpointRounding.ToZero);
        long origin = layout.Start.ToSamples(sampleRate, MidpointRounding.ToZero);
        int batchSize = Math.Clamp((int)(sampleRate / Math.Max(1, totalSamples / chunkCount)), 1, 64);
        foreach (int[] batch in indices.Chunk(batchSize))
        {
            var chunks = await Task.Run(() =>
            {
                var result = new (int Index, WaveformChunk? Peak)[batch.Length];
                for (int i = 0; i < batch.Length; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    int index = batch[i];
                    long first = ChunkSamplePosition(index, totalSamples, chunkCount);
