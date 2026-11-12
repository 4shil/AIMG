using System.Collections.Immutable;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Effects;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Serialization;

using static Beutl.Audio.Effects.NoiseReductionParameters;
using static Beutl.UnitTests.Engine.Audio.AudioEffectAssertions;
using static Beutl.UnitTests.Engine.Audio.AudioTestWaves;
using static Beutl.UnitTests.Engine.Audio.SpectralNoiseReducerTests;

namespace Beutl.UnitTests.Engine.Audio;

[TestFixture]
public class NoiseReductionEffectTests
{
    private const int SampleRate = 48000;

    private static readonly float[] s_noise = Noise(SampleRate * 8, 0.05, 21);
    private static readonly float[] s_signal = Add(s_noise, ToneBursts(SampleRate * 8, 0.3f));

    [Test]
    public void CreateNode_WiresEveryPropertyAndConnectsTheInput()
    {
        var effect = new NoiseReductionEffect();
        using var context = new AudioContext(SampleRate, 2);
        var input = context.AddNode(new SignalSource(s_signal));

        var node = (NoiseReductionNode)effect.CreateNode(context, input);

        Assert.That(node.Reduction, Is.SameAs(effect.Reduction));
        Assert.That(node.Sensitivity, Is.SameAs(effect.Sensitivity));
        Assert.That(node.Smoothing, Is.SameAs(effect.Smoothing));
        Assert.That(node.Adaptation, Is.SameAs(effect.Adaptation));
        Assert.That(node.Inputs, Is.EqualTo(new[] { input }));
    }

    [Test]
    public void CreateNode_ReusesTheNodeAcrossGraphUpdates()
    {
        var effect = new NoiseReductionEffect();
        var input = new SignalSource(s_signal);
        using var context = new AudioContext(SampleRate, 2);
        AudioNode node = effect.CreateNode(context, input);
        using (node.Process(Context(0, SampleRate / 2))) { }

        context.BeginUpdate(context.Nodes.ToArray());
        AudioNode reused = effect.CreateNode(context, input);
        AudioNode other = new NoiseReductionEffect().CreateNode(context, input);
        context.EndUpdate();

        Assert.That(reused, Is.SameAs(node));
        Assert.That(other, Is.Not.SameAs(node));
    }

    [Test]
    public void GraphUpdate_RefetchesAudioReadAheadOfTheOutput()
    {
        var effect = new NoiseReductionEffect();
        effect.Reduction.Value = 0;
        var source = new SignalSource(s_signal);
        using var context = new AudioContext(SampleRate, 2);
        AudioNode node = effect.CreateNode(context, source);
        using (node.Process(Context(0, SampleRate / 4))) { }

        // The reused upstream node now produces quieter audio, as after a gain edit.
        source.Gain = 0.5f;
        context.BeginUpdate(context.Nodes.ToArray());
        AudioNode reused = effect.CreateNode(context, source);
        context.EndUpdate();
        using AudioBuffer output = reused.Process(Context(SampleRate / 4, SampleRate / 4));

        Assert.That(reused, Is.SameAs(node));
        Assert.That(output.GetChannelData(0).ToArray(),
            Is.EqualTo(s_signal.AsSpan(SampleRate / 4, SampleRate / 4).ToArray().Select(value => value * 0.5f)),
            "Audio read ahead before the update must not play with the old upstream values.");
    }

    [Test]
    public void GraphUpdate_RelearnsTheNoiseFloorOfTheUpdatedUpstream()
    {
        var effect = new NoiseReductionEffect();
        var source = new SignalSource(s_noise);
        using var context = new AudioContext(SampleRate, 2);
        AudioNode node = effect.CreateNode(context, source);
        using (node.Process(Context(0, SampleRate * 2))) { }

        // The reused upstream now plays the same noise 12 dB louder.
        source.Gain = 4;
        context.BeginUpdate(context.Nodes.ToArray());
        AudioNode reused = effect.CreateNode(context, source);
        context.EndUpdate();
        using AudioBuffer output = reused.Process(Context(SampleRate * 2, SampleRate / 2));

        float[] louder = s_noise.AsSpan(SampleRate * 2, SampleRate / 2).ToArray().Select(value => value * 4).ToArray();
        Assert.That(Decibels(Power(output.GetChannelData(0).ToArray(), 0, louder.Length) / Power(louder, 0, louder.Length)),
            Is.LessThan(-9), "The louder noise must not pass as signal while the old floor ages out.");
    }

    [Test]
    public void GraphUpdate_ForOwnControlsKeepsTheStreamAndTheNoiseFloor()
    {
        var effect = new NoiseReductionEffect();
        var source = new SignalSource(s_signal);
        using var context = new AudioContext(SampleRate, 2);
        AudioNode node = effect.CreateNode(context, source);
        using (node.Process(Context(0, SampleRate))) { }
        long readEnd = source.LastReadEnd;
        int requests = source.Starts.Count;

        effect.Reduction.Value = 6;
        context.BeginUpdate(context.Nodes.ToArray());
        AudioNode reused = effect.CreateNode(context, source);
        context.EndUpdate();
        using (reused.Process(Context(SampleRate, SampleRate / 2))) { }

        // The upstream audio did not change, so nothing is reread from before what was already read.
        Assert.That(source.Starts.Skip(requests), Is.All.GreaterThanOrEqualTo(readEnd));
    }

    [Test]
    public void Properties_StartAtTheirDefaults()
    {
        var effect = new NoiseReductionEffect();

        Assert.That(effect.Reduction.Value, Is.EqualTo(DefaultReductionDb));
        Assert.That(effect.Sensitivity.Value, Is.EqualTo(DefaultSensitivityDb));
        Assert.That(effect.Smoothing.Value, Is.EqualTo(DefaultSmoothing));
        Assert.That(effect.Adaptation.Value, Is.EqualTo(DefaultAdaptationSeconds));
    }

    [Test]
    public void ScanProperties_RegistersNamesAndRanges()
    {
        var effect = new NoiseReductionEffect();

        AssertNameAndRange(effect.Reduction, nameof(effect.Reduction), MinReductionDb, MaxReductionDb);
        AssertNameAndRange(effect.Sensitivity, nameof(effect.Sensitivity), MinSensitivityDb, MaxSensitivityDb);
        AssertNameAndRange(effect.Smoothing, nameof(effect.Smoothing), MinSmoothing, MaxSmoothing);
        AssertNameAndRange(effect.Adaptation, nameof(effect.Adaptation), MinAdaptationSeconds, MaxAdaptationSeconds);
    }

    private static IEnumerable<TestCaseData> ParameterRanges()
    {
        yield return new TestCaseData(MinReductionDb, DefaultReductionDb, MaxReductionDb).SetName("Reduction");
        yield return new TestCaseData(MinSensitivityDb, DefaultSensitivityDb, MaxSensitivityDb).SetName("Sensitivity");
        yield return new TestCaseData(MinSmoothing, DefaultSmoothing, MaxSmoothing).SetName("Smoothing");
        yield return new TestCaseData(MinAdaptationSeconds, DefaultAdaptationSeconds, MaxAdaptationSeconds).SetName("Adaptation");
    }

    [TestCaseSource(nameof(ParameterRanges))]
    public void NoiseReductionParameters_RangeIsConsistent(float min, float def, float max)
        => AssertRangeIsConsistent(min, def, max);

    [Test]
    public void Normalize_ReplacesNonFiniteValuesAndClamps()
    {
        NoiseReductionSettings settings = Normalize(float.NaN, float.PositiveInfinity, -50, 1000);

        Assert.That(settings, Is.EqualTo(new NoiseReductionSettings(
            DefaultReductionDb, DefaultSensitivityDb, MinSmoothing, MaxAdaptationSeconds)));
    }

    [Test]
    public void Latency_IsNotReported()
    {
        var effect = new NoiseReductionEffect();
        var input = new SignalSource(s_signal, latency: 120);
        using var context = new AudioContext(SampleRate, 2);
        AudioNode node = effect.CreateNode(context, input);

        Assert.That(effect.GetLatencySamples(SampleRate), Is.Zero);
        Assert.That(node.GetLatencySamples(SampleRate), Is.Zero);
        Assert.That(node.GetTotalLatencySamples(SampleRate), Is.EqualTo(120));
        Assert.That(node.GetDrainLatencySamples(SampleRate), Is.EqualTo(120));
    }

    [Test]
    public void ZeroReduction_IsTransparentAcrossChunksAndSeeks()
    {
        var source = new SignalSource(s_signal);
        NoiseReductionNode node = CreateNode(source, reduction: 0);

        foreach (var (start, count) in new[] { (0, 1000), (1000, 4000), (5000, 1), (5001, 48000), (200000, 9600), (100, 2000) })
        {
            using AudioBuffer output = node.Process(Context(start, count));

            Assert.That(output.GetChannelData(0).ToArray(), Is.EqualTo(s_signal.AsSpan(start, count).ToArray()),
                $"The output must be the input at [{start}, {start + count}) without any delay.");
            Assert.That(output.GetChannelData(1).ToArray(), Is.EqualTo(s_signal.AsSpan(start, count).ToArray()));
        }
    }

    [Test]
    public void Process_ReducesNoiseWithoutMovingTheBursts()
    {
        NoiseReductionNode node = CreateNode(new SignalSource(s_signal));

        using AudioBuffer output = node.Process(Context(0, SampleRate * 4));

        float[] left = output.GetChannelData(0).ToArray();
        float[] input = s_signal.AsSpan(0, SampleRate * 4).ToArray();
        float[] bursts = ToneBursts(SampleRate * 4, 0.3f);

        // Subtracting the clean bursts leaves only noise when the output is aligned; a two-sample shift
        // of the 1 kHz bursts alone would leave more than the input noise.
        Assert.That(Decibels(Power(Subtract(left, bursts), SampleRate, SampleRate * 4)
                             / Power(Subtract(input, bursts), SampleRate, SampleRate * 4)),
            Is.LessThan(-6));
    }

    [Test]
    public void Restart_MapsAFractionalStartToTheUpstreamSample()
    {
        NoiseReductionNode node = CreateNode(new SignalSource(s_signal), reduction: 0);

        // 313 ticks are 1.5 samples at 48 kHz; upstream nodes truncate this start to sample 1.
        var context = new AudioProcessContext(
            new TimeRange(MediaTime.FromTimeSpan(TimeSpan.FromTicks(313)), AudioProcessContext.GetDurationForSampleCount(4800, SampleRate)),
            SampleRate, new AnimationSampler(), null);
        using AudioBuffer output = node.Process(context);
        using AudioBuffer expected = new SignalSource(s_signal).Process(context);

        Assert.That(output.GetChannelData(0).ToArray(), Is.EqualTo(expected.GetChannelData(0).ToArray()));
    }

    [Test]
    public void Process_ContinuousChunksMatchASingleRender()
    {
        NoiseReductionNode whole = CreateNode(new SignalSource(s_signal));
        NoiseReductionNode chunked = CreateNode(new SignalSource(s_signal));

        using AudioBuffer expected = whole.Process(Context(0, SampleRate * 3));
        var actual = new List<float>();
        int position = 0;
        foreach (int count in new[] { 1, 37, 4800, 16384, 47999, 48000, 26779 })
        {
            using AudioBuffer output = chunked.Process(Context(position, count));
            actual.AddRange(output.GetChannelData(0).ToArray());
            position += count;
        }

        Assert.That(position, Is.EqualTo(SampleRate * 3));
        Assert.That(actual, Is.EqualTo(expected.GetChannelData(0).ToArray()));
    }

    [Test]
    public void Process_SeekRestartsIndependentlyOfEarlierAudio()
    {
        NoiseReductionNode seeking = CreateNode(new SignalSource(s_signal));
        NoiseReductionNode fresh = CreateNode(new SignalSource(s_signal));

        using (seeking.Process(Context(0, SampleRate))) { }
        using AudioBuffer afterSeek = seeking.Process(Context(SampleRate * 3, SampleRate));
        using AudioBuffer expected = fresh.Process(Context(SampleRate * 3, SampleRate));

        Assert.That(afterSeek.GetChannelData(0).ToArray(), Is.EqualTo(expected.GetChannelData(0).ToArray()));
    }

    [Test]
    public void Process_DoesNotReadPastTheClipEnd()
    {
        const int duration = SampleRate;
        float[] trimmed = s_signal.AsSpan(0, duration).ToArray();
        var loudAfterEnd = new SignalSource(s_signal.Select((value, index) => index < duration ? value : 0.9f).ToArray());
        var silentAfterEnd = new SignalSource(trimmed);

        float[] loud = RenderClip(loudAfterEnd, duration, duration + 4800);
        float[] silent = RenderClip(silentAfterEnd, duration, duration + 4800);

        Assert.That(loudAfterEnd.LastReadEnd, Is.LessThanOrEqualTo(duration));
        Assert.That(loud, Is.EqualTo(silent), "Audio after the trim point must not affect the output.");
    }

    [Test]
    public void ZeroReduction_DrainsTheUpstreamTailLikeAGraphWithoutTheEffect()
    {
        const int duration = SampleRate;
        float[] withEffect = RenderClipWithLimiter(includeEffect: true, duration);
        float[] withoutEffect = RenderClipWithLimiter(includeEffect: false, duration);

        Assert.That(withEffect, Is.EqualTo(withoutEffect));
        Assert.That(withEffect.AsSpan(duration, 480).ToArray(), Has.Some.Not.EqualTo(0f),
            "The limiter's held samples must reach the clip's padding.");
    }

    [Test]
    public void Flush_ProcessesTheUpstreamTail()
    {
        var source = new SignalSource(s_signal);
        var limiter = new LimiterEffect();
        limiter.Lookahead.Value = 10;
        limiter.Threshold.Value = 0;
        using var context = new AudioContext(SampleRate, 2);
        context.AddNode(source);
        AudioNode limited = limiter.CreateNode(context, source);
        AudioNode reduced = new NoiseReductionEffect().CreateNode(context, limited);

