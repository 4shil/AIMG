using System.Collections;
using System.Diagnostics.CodeAnalysis;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shaders;

namespace Beutl.Graphics.Rendering.Requests;

internal static class RenderMaterializationDemandResolver
{
    internal static readonly IReadOnlySet<RenderFragmentReference> EmptyReferences =
        new HashSet<RenderFragmentReference>(ReferenceEqualityComparer.Instance);

    private const byte FlagHasResult = 1;
    private const byte FlagHasReplayDemand = 2;
    private const byte FlagHasMaterializedDemand = 4;
    private const byte FlagMaterializedUse = 8;
    private const byte FlagEffectClassUse = 16;
    private const byte FlagOtherUse = 32;

    private enum DemandUse : byte
    {
        ReplayTarget,
        MaterializeValue,
    }

    private readonly record struct PendingDemand(
        RenderFragmentReference Fragment,
        float Demand,
        DemandUse Use,
        bool UseSupplyFallback,
        bool? IsEffectClassConsumer);

    public static RenderMaterializationDemandResolution Resolve(
        IReadOnlyList<RenderFragmentReference> roots,
        float outputScale,
        float maxWorkingScale,
        IReadOnlySet<RenderFragmentReference> cacheBoundaries,
        RecordedRenderGraph graph)
    {
        ArgumentNullException.ThrowIfNull(roots);
        ArgumentNullException.ThrowIfNull(graph);
        if (!float.IsFinite(outputScale) || outputScale <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(outputScale),
                outputScale,
                "The output density must be finite and positive.");
        }

        int n = graph.Fragments.Length;
        if (n == 0 || roots.Count == 0)
        {
            return new RenderMaterializationDemandResolution(
                DenseFragmentReferenceScaleMap.Empty,
                EmptyReferences);
        }

        float sanitizedMaxWorkingScale = RenderScaleUtilities.SanitizeMaxWorkingScale(maxWorkingScale);
        float rootDemand = MathF.Min(outputScale, sanitizedMaxWorkingScale);
        bool hasCacheBoundaries = cacheBoundaries.Count > 0;

        var resultValues = new EffectiveScale[n];
        var replayDemands = new float[n];
        var materializedDemands = new float[n];
        var flags = new byte[n];
        int resultCount = 0;
        bool anyEffectClassUse = false;

        var pending = new Stack<PendingDemand>(Math.Max(roots.Count, 16));
        for (int index = roots.Count - 1; index >= 0; index--)
        {
            pending.Push(new PendingDemand(
                roots[index],
                rootDemand,
                DemandUse.ReplayTarget,
                UseSupplyFallback: false,
                IsEffectClassConsumer: null));
        }

        while (pending.TryPop(out var item))
        {
            RenderFragmentReference fragment = item.Fragment;
            if (hasCacheBoundaries
                && item.Use == DemandUse.ReplayTarget
                && cacheBoundaries.Contains(fragment))
            {
                pending.Push(new PendingDemand(
                    fragment,
                    item.Demand,
                    DemandUse.MaterializeValue,
                    item.UseSupplyFallback,
                    IsEffectClassConsumer: false));
                continue;
            }

            int idx = checked((int)fragment.Id!.Value.Value - 1);
            float demand = ResolveDemand(
                fragment,
                item.Demand,
                item.UseSupplyFallback,
                sanitizedMaxWorkingScale);

            byte f = flags[idx];
            bool outputDemandChanged;
            if ((f & FlagHasResult) == 0)
            {
                f |= FlagHasResult;
                resultValues[idx] = EffectiveScale.At(demand);
                resultCount++;
                outputDemandChanged = true;
            }
            else if (resultValues[idx].Value < demand)
            {
                resultValues[idx] = EffectiveScale.At(demand);
                outputDemandChanged = true;
            }
            else
            {
                outputDemandChanged = false;
            }

            if (outputDemandChanged && (f & FlagMaterializedUse) != 0)
            {
                pending.Push(new PendingDemand(
                    fragment,
                    demand,
                    DemandUse.MaterializeValue,
                    UseSupplyFallback: false,
                    IsEffectClassConsumer: null));
            }

            if (item.Use == DemandUse.MaterializeValue)
            {
                f |= FlagMaterializedUse;
                if (item.IsEffectClassConsumer is true)
                {
                    f |= FlagEffectClassUse;
                    anyEffectClassUse = true;
                }
                else if (item.IsEffectClassConsumer is false)
                {
                    f |= FlagOtherUse;
                }

                float selectedDemand = resultValues[idx].Value;
                if ((f & FlagHasMaterializedDemand) != 0 && materializedDemands[idx] >= selectedDemand)
                {
                    flags[idx] = f;
                    continue;
                }

                f |= FlagHasMaterializedDemand;
                flags[idx] = f;
                materializedDemands[idx] = selectedDemand;

                EnqueueMaterializedInputs(
                    fragment,
                    selectedDemand,
                    sanitizedMaxWorkingScale,
                    pending);
                continue;
            }

            if ((f & FlagHasReplayDemand) != 0 && replayDemands[idx] >= item.Demand)
            {
                flags[idx] = f;
                continue;
            }

            f |= FlagHasReplayDemand;
            flags[idx] = f;
            replayDemands[idx] = item.Demand;

            EnqueueReplayInputs(fragment, item.Demand, sanitizedMaxWorkingScale, pending);
        }

        IReadOnlySet<RenderFragmentReference> previewDropEligible = EmptyReferences;
        if (anyEffectClassUse)
        {
            HashSet<RenderFragmentReference>? set = null;
            for (int i = 0; i < n; i++)
            {
                if ((flags[i] & (FlagEffectClassUse | FlagOtherUse)) == FlagEffectClassUse)
                {
                    (set ??= new HashSet<RenderFragmentReference>(ReferenceEqualityComparer.Instance))
                        .Add(graph.Fragments[i]);
                }
            }
            if (set is not null)
                previewDropEligible = set;
        }

        return new RenderMaterializationDemandResolution(
            new DenseFragmentReferenceScaleMap(graph, resultValues, flags, resultCount),
            previewDropEligible);
    }

    private sealed class DenseFragmentReferenceScaleMap : IReadOnlyDictionary<RenderFragmentReference, EffectiveScale>
    {
        public static readonly DenseFragmentReferenceScaleMap Empty = new();

        private readonly RecordedRenderGraph? _graph;
        private readonly EffectiveScale[] _values;
        private readonly byte[] _flags;
        private readonly int _count;

        private DenseFragmentReferenceScaleMap()
        {
            _values = [];
            _flags = [];
        }

        public DenseFragmentReferenceScaleMap(
            RecordedRenderGraph graph,
            EffectiveScale[] values,
            byte[] flags,
            int count)
        {
            _graph = graph;
            _values = values;
            _flags = flags;
            _count = count;
        }

        public int Count => _count;

        public EffectiveScale this[RenderFragmentReference key]
            => TryGetValue(key, out EffectiveScale value)
                ? value
                : throw new KeyNotFoundException("Fragment reference not found in materialization demands.");

        public bool ContainsKey(RenderFragmentReference key) => TryGetValue(key, out _);

        public bool TryGetValue(RenderFragmentReference key, [MaybeNullWhen(false)] out EffectiveScale value)
        {
            if (_graph is not null && key is not null && key.Id is { } id && id.RequestId == _graph.RequestId)
            {
                int idx = (int)(id.Value - 1L);
                if ((uint)idx < (uint)_values.Length
                    && (_flags[idx] & FlagHasResult) != 0
                    && ReferenceEquals(_graph.Fragments[idx], key))
                {
                    value = _values[idx];
                    return true;
                }
            }

            value = default;
            return false;
        }

        public IEnumerable<RenderFragmentReference> Keys
        {
            get
            {
                if (_graph is null)
                    yield break;
                for (int i = 0; i < _flags.Length; i++)
                {
                    if ((_flags[i] & FlagHasResult) != 0)
                        yield return _graph.Fragments[i];
                }
            }
        }

        public IEnumerable<EffectiveScale> Values
        {
            get
            {
                for (int i = 0; i < _flags.Length; i++)
                {
                    if ((_flags[i] & FlagHasResult) != 0)
                        yield return _values[i];
                }
            }
        }

        public IEnumerator<KeyValuePair<RenderFragmentReference, EffectiveScale>> GetEnumerator()
        {
            if (_graph is null)
                yield break;
            for (int i = 0; i < _flags.Length; i++)
            {
                if ((_flags[i] & FlagHasResult) != 0)
                    yield return new KeyValuePair<RenderFragmentReference, EffectiveScale>(_graph.Fragments[i], _values[i]);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private static float ResolveDemand(
        RenderFragmentReference fragment,
        float requestedDemand,
        bool useSupplyFallback,
        float maxWorkingScale)
    {
        if (!fragment.EffectiveScale.IsUnbounded)
            return fragment.EffectiveScale.Value;
