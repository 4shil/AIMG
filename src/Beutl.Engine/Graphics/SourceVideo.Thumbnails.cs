using System.Runtime.CompilerServices;
using Beutl.Animation;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.Media.Source;
using Beutl.Serialization;
using SkiaSharp;

namespace Beutl.Graphics;

public partial class SourceVideo : IThumbnailsProvider
{
    // Bound decoder and CPU load when many clips enter the viewport together.
    internal static ThumbnailStripGate StripGate { get; } = new(2);

    private EventHandler? _thumbnailHandler;

    public ThumbnailsKind ThumbnailsKind => ThumbnailsKind.Video;

    public event EventHandler? ThumbnailsInvalidated;

    // Strip entries are stored under baseKey + suffix per preview-source mode; Invalidate(baseKey)
    // alone never hits them because nothing is stored under the unsuffixed key.
    public const string ProxyThumbnailCacheKeySuffix = "|proxy";
    public const string OriginalThumbnailCacheKeySuffix = "|original";

    public static void InvalidateThumbnailCacheKeys(IThumbnailCacheService cacheService, string? baseKey)
    {
        if (baseKey is null)
            return;
        foreach (ProxyPreset preset in Enum.GetValues<ProxyPreset>())
        {
            cacheService.Invalidate(baseKey + GetProxyThumbnailCacheKeySuffix(preset));
        }

        cacheService.Invalidate(baseKey + OriginalThumbnailCacheKeySuffix);
    }

    internal static string GetProxyThumbnailCacheKeySuffix(ProxyPreset preferredProxyPreset)
        => $"{ProxyThumbnailCacheKeySuffix}:{preferredProxyPreset}";

    // Edits to these change the frames that a strip shows.
    private IProperty[] GetThumbnailProperties()
        => [Source, TransferInterpretation, DeinterlaceMode, DeinterlaceFieldOrder, DeinterlaceMethod, DeinterlaceFrameRateMode,
            OffsetPosition, Speed, IsLoop];

    protected override void OnAttachedToHierarchy(in HierarchyAttachmentEventArgs args)
    {
        base.OnAttachedToHierarchy(args);
        _thumbnailHandler = (_, _) => ThumbnailsInvalidated?.Invoke(this, EventArgs.Empty);
        foreach (IProperty property in GetThumbnailProperties())
            property.Edited += _thumbnailHandler;
    }

    protected override void OnDetachedFromHierarchy(in HierarchyAttachmentEventArgs args)
    {
        base.OnDetachedFromHierarchy(args);
        if (_thumbnailHandler != null)
        {
            foreach (IProperty property in GetThumbnailProperties())
                property.Edited -= _thumbnailHandler;
        }
        _thumbnailHandler = null;
    }

    public string? GetThumbnailsCacheKey()
    {
        string[] properties = [nameof(Source), nameof(OffsetPosition), nameof(Speed), nameof(IsLoop), nameof(TransferInterpretation)];
        if (GetDeinterlaceOptions() != VideoDeinterlaceOptions.Default)
        {
            properties = [.. properties, nameof(DeinterlaceMode), nameof(DeinterlaceFieldOrder), nameof(DeinterlaceMethod),
                nameof(DeinterlaceFrameRateMode)];
        }

        string key = ThumbnailsCacheKey.Compute(CoreSerializer.SerializeToJsonObject(this), properties);
        if (TransferInterpretation.Value != VideoTransferInterpretation.Auto)
            key += "|icc-transfer";

        return RequiresResampledRangePreview(startChanges: true)
            ? $"{key}|start:{TimeRange.Value.Start.Flicks}|duration:{TimeRange.Value.Duration.Flicks}"
            : key;
    }

    internal bool RequiresResampledRangePreview(bool startChanges)
    {
        bool? keyFrameGlobalClock = startChanges ? true : null;
        return AnimationSampler.RequiresPreviewResampling(Speed, keyFrameGlobalClock)
            || AnimationSampler.RequiresPreviewResampling(OffsetPosition, keyFrameGlobalClock)
            || AnimationSampler.RequiresPreviewResampling(Source, keyFrameGlobalClock)
            || AnimationSampler.RequiresPreviewResampling(IsLoop, keyFrameGlobalClock);
    }

    internal bool RequiresResampledSlipPreview
        => Speed.HasExpression || Speed.GetKeyFrameAnimation() is { KeyFrames.Count: > 0 };

    // A trim keeps the global clock at the same absolute times, while the local clock restarts at the new in-point.
    internal bool RequiresResampledTrimPreview
        => Speed.GetKeyFrameAnimation() is { KeyFrames.Count: > 0, UseGlobalClock.Value: false };

    public async IAsyncEnumerable<(int Index, int Count, Bitmap Thumbnail)> GetThumbnailStripAsync(
        FontManager fonts,
        DecoderRegistry decoders,
        int maxWidth,
        int maxHeight,
        IThumbnailCacheService? cacheService = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        int startIndex = 0,
        int endIndex = -1)
    {
        await foreach (var (index, count, thumbnail) in GetThumbnailStripCoreAsync(
                           fonts, maxWidth, maxHeight, cacheService, cancellationToken, startIndex, endIndex,
                           preferProxy: false, ProxyPreset.Quarter, decoders))
        {
            using (thumbnail)
            {
                if (thumbnail != null)
                    yield return (index, count, thumbnail.Value.Clone());
            }
        }
    }

    internal IAsyncEnumerable<(int Index, int Count, Ref<Bitmap>? Thumbnail)> GetPreviewThumbnailLeasesAsync(
        FontManager fonts, int count, int height, IReadOnlyList<int> indices, IThumbnailCacheService? cache,
        CancellationToken ct, bool preferProxy, ProxyPreset preset, DecoderRegistry? decoders,
        MediaTime offsetDelta, TimeRange previewLayout, MediaTime startDelta, MediaTime durationDelta)
        => GetThumbnailStripCoreAsync(fonts, 0, height, cache, ct, 0, -1, preferProxy, preset, decoders,
            selectIndices: _ => ValueTask.FromResult(indices), previewCount: count, offsetDelta: offsetDelta,
            previewLayout: previewLayout, startDelta: startDelta, durationDelta: durationDelta);

    internal IAsyncEnumerable<(int Index, int Count, Ref<Bitmap>? Thumbnail)> GetVisibleThumbnailLeasesAsync(
        FontManager fonts, int width, int height, IThumbnailCacheService cache, CancellationToken ct,
        bool preferProxy, ProxyPreset preset, DecoderRegistry? decoders,
        Func<int, ValueTask<IReadOnlyList<int>>> selectIndices)
        => GetThumbnailStripCoreAsync(fonts, width, height, cache, ct, 0, -1, preferProxy, preset, decoders, selectIndices);

    private async IAsyncEnumerable<(int Index, int Count, Ref<Bitmap>? Thumbnail)> GetThumbnailStripCoreAsync(
        FontManager fonts, int maxWidth, int maxHeight, IThumbnailCacheService? cacheService,
        [EnumeratorCancellation] CancellationToken cancellationToken, int startIndex, int endIndex,
        bool preferProxy, ProxyPreset preferredProxyPreset, DecoderRegistry? decoders,
        Func<int, ValueTask<IReadOnlyList<int>>>? selectIndices = null, int previewCount = 0,
        MediaTime offsetDelta = default, TimeRange? previewLayout = null, MediaTime startDelta = default,
        MediaTime durationDelta = default)
    {
        if (maxHeight <= 0 || !await StripGate.TryEnterAsync(cancellationToken).ConfigureAwait(false))
            yield break;

        Resource? resource = null;
        try
        {
            int height = GetThumbnailHeightBucket(maxHeight);
            var conditions = CompositionConditions.Default with
            {
                Fonts = fonts,
                Decoders = decoders,
                PreferProxy = preferProxy,
                PreferredProxyPreset = preferredProxyPreset,
            };
            var duration = previewLayout?.Duration ?? TimeRange.Value.Duration;
            bool preview = previewLayout.HasValue;
            bool canUseKeyframes = !preview && selectIndices != null && !AnimationSampler.IsAnimated(Speed)
                && !AnimationSampler.IsAnimated(OffsetPosition) && !AnimationSampler.IsAnimated(Source)
                && !AnimationSampler.IsAnimated(IsLoop);

            CompositionContext ContextAt(MediaTime time) => CreateThumbnailContext(time, startDelta, conditions, durationDelta, height);

            resource = await Task.Run(() => ToResource(ContextAt(MediaTime.Zero)), cancellationToken).ConfigureAwait(false);

            // Slot geometry still uses the actual row height. Only the decoded bitmap is bucketed.
            var initialSize = resource.Source?.LogicalFrameSize ?? default;
            if (initialSize == default && AnimationSampler.IsAnimated(Source))
                initialSize = new PixelSize(16, 9);
            int count = preview ? previewCount : GetVideoThumbnailCount(initialSize, maxWidth, maxHeight);
            if (count <= 0)
                yield break;

            int first = Math.Max(0, startIndex);
            int last = endIndex < 0 ? count - 1 : Math.Min(endIndex, count - 1);
            IEnumerable<int> indices = selectIndices != null
                ? await selectIndices(count).ConfigureAwait(false)
                : Enumerable.Range(first, Math.Max(0, last - first + 1));
            double interval = duration.ToSeconds() / count;
            VideoSource.Resource? previousSource = null;
            int sourceVersion = -1;
            string? sourceKey = null;

            foreach (int[] batch in indices.Chunk(4))
            {
                var frames = await Task.Run(() =>
                {
                    var result = new Ref<Bitmap>?[batch.Length];
                    try
                    {
                        for (int j = 0; j < batch.Length; j++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            result[j] = ReadSlot(batch[j]);
                        }
                        return result;
                    }
                    catch
                    {
                        foreach (var frame in result) frame?.Dispose();
                        throw;
                    }
                }, cancellationToken).ConfigureAwait(false);

                try
                {
                    for (int j = 0; j < batch.Length; j++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var thumbnail = frames[j];
                        frames[j] = null;
