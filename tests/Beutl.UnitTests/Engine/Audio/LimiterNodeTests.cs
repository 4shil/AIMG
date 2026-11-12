using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Engine;
using Beutl.Media;

using static Beutl.Audio.Effects.LimiterParameters;
using static Beutl.UnitTests.Engine.Audio.AudioEffectAssertions;
using static Beutl.UnitTests.Engine.Audio.AudioTestAnimations;
using static Beutl.UnitTests.Engine.Audio.AudioTestBuffers;

namespace Beutl.UnitTests.Engine.Audio;

[TestFixture]
public class LimiterNodeTests
{
    private const int SampleRate = 48000;

    // Fixed non-zero lookahead used as the default for these tests, decoupled from
    // DefaultLookaheadMs (which is 0), so the delay-line / lookahead-window behavior stays
    // exercised. Tests that need the zero-lookahead path pass lookaheadMs: 0f.
    private const float LookaheadMs = 5f;

    private static int LookaheadSamples(int sampleRate = SampleRate, float lookaheadMs = LookaheadMs)
        => (int)(lookaheadMs / 1000f * sampleRate);

    private static AudioProcessContext CreateContext(int sampleCount, int sampleRate = SampleRate, MediaTime? start = null)
        => AudioTestContexts.Seconds(start ?? MediaTime.Zero, sampleCount, sampleRate);

    private static LimiterNode CreateNode(
        float thresholdDb = DefaultThresholdDb,
        float releaseMs = DefaultReleaseMs,
        float lookaheadMs = LookaheadMs,
        float makeupGainDb = DefaultMakeupGainDb)
    {
        return new LimiterNode
        {
            Threshold = Property.CreateAnimatable(thresholdDb),
            Release = Property.CreateAnimatable(releaseMs),
            Lookahead = Property.CreateAnimatable(lookaheadMs),
            MakeupGain = Property.CreateAnimatable(makeupGainDb),
        };
    }

    // Whether any channel has a sample above threshold in its first count samples.
    private static bool HasResidual(AudioBuffer buffer, int count, float threshold)
    {
        for (int ch = 0; ch < buffer.ChannelCount; ch++)
        {
            if (HasResidual(buffer.GetChannelData(ch)[..count], threshold))
                return true;
        }

        return false;
    }

    private static bool HasResidual(ReadOnlySpan<float> samples, float threshold)
    {
        foreach (float sample in samples)
        {
            if (MathF.Abs(sample) > threshold)
                return true;
        }

        return false;
    }

    private sealed class DisposedInputNode(int sampleRate, int channels, int count) : AudioNode
    {
        public override AudioBuffer Process(AudioProcessContext context)
        {
            var buffer = new AudioBuffer(sampleRate, channels, count);
            buffer.Dispose();
            return buffer;
        }
    }

    [Test]
    public void Process_BelowThreshold_PassesThroughUnchanged()
    {
        const int sampleCount = 4096;
        using var input = CreateBuffer(2, sampleCount,
            (_, i) => 0.5f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));

        using var node = CreateNode();
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        int lookaheadSamples = LookaheadSamples();

        // After the lookahead delay, the output should match the delayed input exactly
        // (no gain reduction applied because the signal stays below threshold).
        for (int ch = 0; ch < 2; ch++)
        {
            var inData = input.GetChannelData(ch);
            var outData = output.GetChannelData(ch);
            for (int i = lookaheadSamples; i < sampleCount; i++)
            {
                Assert.That(outData[i], Is.EqualTo(inData[i - lookaheadSamples]).Within(1e-5f),
                    $"Channel {ch} sample {i} should pass through unchanged.");
            }
        }
    }

    [Test]
    public void Process_AboveThreshold_PeakDoesNotExceedThreshold()
    {
        const int sampleCount = 4096;
        const float thresholdDb = -1f;
        float thresholdLin = MathF.Pow(10f, thresholdDb / 20f);

        using var input = CreateBuffer(2, sampleCount,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));

        using var node = CreateNode(thresholdDb: thresholdDb);
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        int lookaheadSamples = LookaheadSamples();

        const float epsilon = 1e-4f;
        for (int ch = 0; ch < 2; ch++)
        {
            var outData = output.GetChannelData(ch);
            for (int i = lookaheadSamples; i < sampleCount; i++)
            {
                Assert.That(MathF.Abs(outData[i]), Is.LessThanOrEqualTo(thresholdLin + epsilon),
                    $"Channel {ch} sample {i} ({outData[i]}) exceeded threshold {thresholdLin}.");
            }
        }
    }

    [Test]
    public void Process_MakeupGain_AppliedToOutput()
    {
        const int sampleCount = 2048;
        const float makeupDb = 6f;
        float makeupLin = MathF.Pow(10f, makeupDb / 20f);

        using var input = CreateBuffer(2, sampleCount,
            (_, i) => 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));

        // Generous threshold so the limiter never engages — only makeup gain shapes the output.
        using var node = CreateNode(thresholdDb: 0f, makeupGainDb: makeupDb);
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        int lookaheadSamples = LookaheadSamples();

        for (int ch = 0; ch < 2; ch++)
        {
            var inData = input.GetChannelData(ch);
            var outData = output.GetChannelData(ch);
            for (int i = lookaheadSamples; i < sampleCount; i++)
            {
                float expected = inData[i - lookaheadSamples] * makeupLin;
                Assert.That(outData[i], Is.EqualTo(expected).Within(1e-4f),
                    $"Channel {ch} sample {i} should equal input * makeup gain.");
            }
        }
    }

    [Test]
    public void Process_StereoLink_ReducesBothChannelsTogether()
    {
        const int sampleCount = 2048;
        const float thresholdDb = -1f;
        float thresholdLin = MathF.Pow(10f, thresholdDb / 20f);

        // Only the left channel exceeds the threshold; the right is well below.
        using var input = CreateBuffer(2, sampleCount, (ch, i) =>
        {
            float baseSig = MathF.Sin(2f * MathF.PI * 440f * i / SampleRate);
            return ch == 0 ? 2.0f * baseSig : 0.1f * baseSig;
        });

        using var node = CreateNode(thresholdDb: thresholdDb);
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        int lookaheadSamples = LookaheadSamples();

        var inR = input.GetChannelData(1);
        var outR = output.GetChannelData(1);

        // Channel-linked gain reduction must scale the right channel even though it never
        // crossed the threshold on its own.
        bool foundReduction = false;
        const float epsilon = 1e-3f;
        for (int i = lookaheadSamples; i < sampleCount; i++)
        {
            float originalRight = inR[i - lookaheadSamples];
            if (MathF.Abs(originalRight) < 0.05f) continue;

            if (MathF.Abs(outR[i]) < MathF.Abs(originalRight) - epsilon)
            {
                foundReduction = true;
                break;
            }
        }

        Assert.That(foundReduction, Is.True,
            "Right channel should be attenuated due to channel-linked gain reduction.");

        var outL = output.GetChannelData(0);
        for (int i = lookaheadSamples; i < sampleCount; i++)
        {
            Assert.That(MathF.Abs(outL[i]), Is.LessThanOrEqualTo(thresholdLin + 1e-4f));
        }
    }

    [Test]
    public void Process_NonContiguousChunks_ResetsState()
    {
        const int firstSampleCount = 1024;
        using var hotInput = CreateBuffer(2, firstSampleCount,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));

        using var node = CreateNode();
        node.AddInput(new BufferReplayNode(hotInput));

        var firstCtx = CreateContext(firstSampleCount, start: MediaTime.Zero);
        using (var _ = node.Process(firstCtx)) { }

        // Replace input with silence and jump the time range so it is NOT contiguous.
        using var silence = CreateBuffer(2, firstSampleCount, (_, _) => 0f);
        node.RemoveInput(node.Inputs[0]);
        node.AddInput(new BufferReplayNode(silence));

        var secondCtx = CreateContext(firstSampleCount, start: MediaTime.FromSeconds(10));
        using var secondOut = node.Process(secondCtx);

        // After reset, no audio from the previous segment should bleed into the first
        // lookahead-window worth of samples.
        for (int ch = 0; ch < 2; ch++)
        {
            var data = secondOut.GetChannelData(ch);
            for (int i = 0; i < firstSampleCount; i++)
            {
                Assert.That(MathF.Abs(data[i]), Is.LessThanOrEqualTo(1e-6f),
                    $"Reset should clear delay-line state — channel {ch} sample {i} = {data[i]}.");
            }
        }
    }

    [TestCase(0L, true)]
    [TestCase(1L, true)]
    [TestCase(2L, false)]
    public void Process_NextChunkOffset_PreservesDelayStateOnlyWithinOneTick(long offsetTicks, bool expectedResidual)
    {
        const int chunkSamples = 1024;
        int lookaheadSamples = LookaheadSamples();

        using var hotInput = CreateBuffer(2, chunkSamples,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));

        using var node = CreateNode(releaseMs: 5000f);
        node.AddInput(new BufferReplayNode(hotInput));

        var firstCtx = CreateContext(chunkSamples, start: MediaTime.Zero);
        using (var _ = node.Process(firstCtx)) { }

        var secondStart = firstCtx.TimeRange.Start + firstCtx.TimeRange.Duration + MediaTime.FromTimeSpan(TimeSpan.FromTicks(offsetTicks));
        using var silence = CreateBuffer(2, chunkSamples, (_, _) => 0f);
        node.RemoveInput(node.Inputs[0]);
        node.AddInput(new BufferReplayNode(silence));

        var secondCtx = CreateContext(chunkSamples, start: secondStart);
        using var secondOut = node.Process(secondCtx);

        // The first lookahead window of the second chunk reads the first chunk's tail from the
        // delay line, so a residual means the state was kept. A one-tick offset is timestamp
        // quantization and keeps it; a two-tick gap is a discontinuity and resets it.
        Assert.That(HasResidual(secondOut, lookaheadSamples, 1e-3f), Is.EqualTo(expectedResidual));
    }

    [Test]
    public void Process_ChannelCountChange_ReinitializesBuffers()
    {
        const int sampleCount = 1024;
        const float thresholdDb = -1f;
        float thresholdLin = MathF.Pow(10f, thresholdDb / 20f);

        using var node = CreateNode(thresholdDb: thresholdDb);

        using var stereoIn = CreateBuffer(2, sampleCount,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));
        node.AddInput(new BufferReplayNode(stereoIn));

        using (var _ = node.Process(CreateContext(sampleCount, start: MediaTime.Zero))) { }

        // Switch to mono input — buffers must be re-initialized for the new channel count.
        using var monoIn = CreateBuffer(1, sampleCount,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));
        node.RemoveInput(node.Inputs[0]);
        node.AddInput(new BufferReplayNode(monoIn));

        using var monoOut = node.Process(CreateContext(sampleCount, start: MediaTime.FromSeconds(1)));

        Assert.That(monoOut.ChannelCount, Is.EqualTo(1));
        int lookaheadSamples = LookaheadSamples();
        var data = monoOut.GetChannelData(0);
        for (int i = lookaheadSamples; i < sampleCount; i++)
        {
            Assert.That(MathF.Abs(data[i]), Is.LessThanOrEqualTo(thresholdLin + 1e-4f));
        }
    }

    [TestCase(44100)]
    [TestCase(96000)]
    public void Process_DifferentSampleRates_BehaveConsistently(int sr)
    {
        const float thresholdDb = -1f;
        float thresholdLin = MathF.Pow(10f, thresholdDb / 20f);

        int sampleCount = sr / 10; // 0.1s
        using var input = CreateBuffer(2, sampleCount,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / sr),
            sampleRate: sr);

        using var node = CreateNode(thresholdDb: thresholdDb);
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount, sampleRate: sr));

        Assert.That(output.SampleCount, Is.EqualTo(sampleCount), $"SR={sr} sample count mismatch");
        Assert.That(output.SampleRate, Is.EqualTo(sr));

        int lookaheadSamples = LookaheadSamples(sr);
        for (int ch = 0; ch < 2; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = lookaheadSamples; i < sampleCount; i++)
            {
                Assert.That(MathF.Abs(data[i]), Is.LessThanOrEqualTo(thresholdLin + 1e-4f),
                    $"SR={sr} channel {ch} sample {i} exceeded threshold");
            }
        }
    }

    [Test]
    public void Process_SampleRateChange_OnSameNode_ReinitializesBuffers()
    {
        const float thresholdDb = -1f;
        float thresholdLin = MathF.Pow(10f, thresholdDb / 20f);

        using var node = CreateNode(thresholdDb: thresholdDb, lookaheadMs: MaxLookaheadMs);

        using var input48 = CreateBuffer(2, 4800,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / 48000),
            sampleRate: 48000);
        node.AddInput(new BufferReplayNode(input48));
        using (var _ = node.Process(CreateContext(4800, sampleRate: 48000, start: MediaTime.Zero))) { }

        // Switch to a higher sample rate: MaxLookaheadSampleCapacity must grow to fit MaxLookaheadMs at
        // the new rate, or reads at the maximum lookahead would silently return zero.
        node.RemoveInput(node.Inputs[0]);
        using var input96 = CreateBuffer(2, 9600,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / 96000),
            sampleRate: 96000);
        node.AddInput(new BufferReplayNode(input96));

        using var output = node.Process(CreateContext(9600, sampleRate: 96000, start: MediaTime.FromSeconds(5)));

        Assert.That(output.SampleRate, Is.EqualTo(96000));
        int lookaheadSamples = LookaheadSamples(96000, MaxLookaheadMs);
        for (int ch = 0; ch < 2; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = lookaheadSamples; i < 9600; i++)
            {
                Assert.That(MathF.Abs(data[i]), Is.LessThanOrEqualTo(thresholdLin + 1e-4f));
            }
        }
    }

    [Test]
    public void Process_LookaheadZero_LimitsCorrectly()
    {
        const int sampleCount = 2048;
        const float thresholdDb = -1f;
        float thresholdLin = MathF.Pow(10f, thresholdDb / 20f);

        using var input = CreateBuffer(2, sampleCount,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));

        using var node = CreateNode(thresholdDb: thresholdDb, lookaheadMs: 0f);
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        for (int ch = 0; ch < 2; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = 0; i < sampleCount; i++)
            {
                Assert.That(MathF.Abs(data[i]), Is.LessThanOrEqualTo(thresholdLin + 1e-4f),
                    $"Channel {ch} sample {i} exceeded threshold with zero lookahead");
            }
        }
    }

    [Test]
    public void Process_MaxLookahead_DoesNotCollapseToSilence()
    {
        const int sampleCount = 4096;
        const float thresholdDb = -1f;
        float thresholdLin = MathF.Pow(10f, thresholdDb / 20f);

        using var input = CreateBuffer(2, sampleCount,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));

        using var node = CreateNode(thresholdDb: thresholdDb, lookaheadMs: MaxLookaheadMs);
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        // Off-by-one in the lookahead clamp would collapse Read(MaxLookaheadSampleCapacity) to 0
        // (silence) for every sample. Assert non-zero output past the lookahead window.
        int lookaheadSamples = LookaheadSamples(SampleRate, MaxLookaheadMs);
        Assert.That(HasResidual(output.GetChannelData(0)[lookaheadSamples..sampleCount], 1e-3f), Is.True,
            "Output collapsed to silence at MaxLookaheadMs.");

        for (int ch = 0; ch < 2; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = lookaheadSamples; i < sampleCount; i++)
            {
                Assert.That(MathF.Abs(data[i]), Is.LessThanOrEqualTo(thresholdLin + 1e-4f));
            }
        }
    }

    [Test]
    public void Process_NegativePeak_TriggersLimiter()
    {
        const int sampleCount = 2048;
        const float thresholdDb = -1f;
        float thresholdLin = MathF.Pow(10f, thresholdDb / 20f);

        // DC bias of -1.5 — only negative peaks exceed threshold. Catches a half-wave-
        // rectification bug where the limiter would only respond to positive samples.
        using var input = CreateBuffer(2, sampleCount, (_, _) => -1.5f);

        using var node = CreateNode(thresholdDb: thresholdDb);
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        int lookaheadSamples = LookaheadSamples();
        for (int ch = 0; ch < 2; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = lookaheadSamples; i < sampleCount; i++)
            {
                Assert.That(MathF.Abs(data[i]), Is.LessThanOrEqualTo(thresholdLin + 1e-4f),
                    $"Negative peak at channel {ch} sample {i} ({data[i]}) was not limited");
            }
        }
    }

    [Test]
    public void Process_AllZeros_OutputIsAllZeros()
    {
        const int sampleCount = 1024;
        using var input = CreateBuffer(2, sampleCount, (_, _) => 0f);

        using var node = CreateNode();
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        for (int ch = 0; ch < 2; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = 0; i < sampleCount; i++)
            {
                Assert.That(data[i], Is.EqualTo(0f));
            }
        }
    }

    [Test]
    public void Process_MonoInput_LimitsCorrectly()
    {
        const int sampleCount = 2048;
        const float thresholdDb = -1f;
        float thresholdLin = MathF.Pow(10f, thresholdDb / 20f);

        using var input = CreateBuffer(1, sampleCount,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));

        using var node = CreateNode(thresholdDb: thresholdDb);
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        Assert.That(output.ChannelCount, Is.EqualTo(1));

        int lookaheadSamples = LookaheadSamples();
        var data = output.GetChannelData(0);
        for (int i = lookaheadSamples; i < sampleCount; i++)
        {
            Assert.That(MathF.Abs(data[i]), Is.LessThanOrEqualTo(thresholdLin + 1e-4f));
        }
    }

    [Test]
    public void Process_ThresholdAt0Db_PassesUnitPeak()
    {
        const int sampleCount = 2048;

        // Input peak = exactly 1.0. Threshold = 0 dB → thresholdLin = 1.0.
        // Branch `windowPeak > thresholdLin` is FALSE (equal), so no reduction is applied.
        using var input = CreateBuffer(2, sampleCount,
            (_, i) => MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));

        using var node = CreateNode(thresholdDb: 0f);
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        int lookaheadSamples = LookaheadSamples();
        for (int ch = 0; ch < 2; ch++)
        {
            var inData = input.GetChannelData(ch);
            var outData = output.GetChannelData(ch);
            for (int i = lookaheadSamples; i < sampleCount; i++)
            {
                Assert.That(outData[i], Is.EqualTo(inData[i - lookaheadSamples]).Within(1e-4f),
                    $"Channel {ch} sample {i} should pass through unchanged at threshold = peak.");
            }
        }
    }

    [Test]
    public void Process_ThresholdAt0Db_PeakAboveOne_LimitsToOne()
    {
        const int sampleCount = 2048;
        const float thresholdLin = 1f;

        using var input = CreateBuffer(2, sampleCount,
            (_, i) => 1.5f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));

        using var node = CreateNode(thresholdDb: 0f);
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        int lookaheadSamples = LookaheadSamples();
        for (int ch = 0; ch < 2; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = lookaheadSamples; i < sampleCount; i++)
            {
                Assert.That(MathF.Abs(data[i]), Is.LessThanOrEqualTo(thresholdLin + 1e-4f));
            }
        }
    }

    [Test]
    public void Process_TinyPeakBelowThreshold_StaysFinite()
    {
        const int sampleCount = 1024;

        // windowPeak guard `> 0f` matters here: tiny non-zero input should not divide by ~0
        // and produce extreme targetGain values.
        using var input = CreateBuffer(2, sampleCount, (_, _) => 1e-12f);

        using var node = CreateNode(thresholdDb: -60f);
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        for (int ch = 0; ch < 2; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = 0; i < sampleCount; i++)
            {
                Assert.That(float.IsFinite(data[i]), Is.True);
                Assert.That(MathF.Abs(data[i]), Is.LessThanOrEqualTo(1e-3f));
            }
        }
    }

    [TestCase(1f)]
    [TestCase(5f)]
    [TestCase(10f)]
    [TestCase(MaxLookaheadMs)]
    public void Process_LookaheadDelay_IsAccurate(float lookaheadMs)
    {
        // Impulse at index 0, threshold 0 dB so the signal stays below the ceiling: a pure
        // passthrough delay. The impulse must re-emerge at exactly index lookaheadSamples with full
        // amplitude. The MaxLookaheadMs case pins the boundary tap (clamped to
        // MaxLookaheadSampleCapacity - 1, the largest in-range Read offset), catching an edge off-by-one.
        const int sampleCount = 2048;
        using var input = CreateBuffer(1, sampleCount, (_, i) => i == 0 ? 0.5f : 0f);

        using var node = CreateNode(thresholdDb: 0f, lookaheadMs: lookaheadMs);
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        int expectedDelay = LookaheadSamples(SampleRate, lookaheadMs);
        var data = output.GetChannelData(0);

        int peakIndex = 0;
        float peakValue = 0f;
        for (int i = 0; i < sampleCount; i++)
        {
            if (MathF.Abs(data[i]) > peakValue)
            {
                peakValue = MathF.Abs(data[i]);
                peakIndex = i;
            }
        }

        Assert.That(peakIndex, Is.EqualTo(expectedDelay),
            $"Impulse delay mismatch at lookaheadMs={lookaheadMs}: got {peakIndex}, expected {expectedDelay}.");
        Assert.That(peakValue, Is.EqualTo(0.5f).Within(1e-6f),
            $"Impulse amplitude not preserved at lookaheadMs={lookaheadMs}: got {peakValue}.");
    }

    private static IProperty<float> CreateAnimatedConstant(float value)
    {
        var prop = Property.CreateAnimatable(value);
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            Value = { Value = value },
            KeyTime = { Value = MediaTime.Zero },
        });
        prop.SetKeyFrameAnimation(animation);
        return prop;
    }

    // A throw after the output buffer is allocated must dispose the buffer (the node owns it until it
    // returns it to the caller) and propagate, on both the static and animated paths.
    [TestCase(false)]
    [TestCase(true)]
    public void Process_FailureAfterOutputAllocation_DisposesOutputBuffer(bool animated)
    {
        using var node = new LimiterNode
        {
            Threshold = animated ? CreateAnimatedConstant(DefaultThresholdDb) : Property.CreateAnimatable(DefaultThresholdDb),
            Release = Property.CreateAnimatable(DefaultReleaseMs),
            Lookahead = Property.CreateAnimatable(LookaheadMs),
            MakeupGain = Property.CreateAnimatable(DefaultMakeupGainDb),
        };
        node.AddInput(new DisposedInputNode(SampleRate, 2, 16));

        Assert.Throws<ObjectDisposedException>(() => node.Process(CreateContext(16)));

        Assert.That(node.OutputBuffersDisposedAfterFailure, Is.EqualTo(1),
            "The node owns a newly allocated output until Process returns it to the caller.");
    }

    [TestCase(1024)]
    [TestCase(4096)]
    [TestCase(5000)]
    public void Process_AnimatedThreshold_LimitsCorrectly(int sampleCount)
    {
        // 1024 equals the internal AnimationChunkSize. An off-by-one in the chunk-loop bound would
        // either skip the last batch or over-run.
        const float thresholdDb = -1f;
        float thresholdLin = MathF.Pow(10f, thresholdDb / 20f);

        using var input = CreateBuffer(2, sampleCount,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));

        using var node = CreateNode(thresholdDb: thresholdDb);
        node.Threshold.SetKeyFrameAnimation(Ramp(thresholdDb, thresholdDb, MediaTime.FromSeconds((double)sampleCount / SampleRate)));
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        Assert.That(output.SampleCount, Is.EqualTo(sampleCount));

        int lookaheadSamples = LookaheadSamples();
        for (int ch = 0; ch < 2; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = lookaheadSamples; i < sampleCount; i++)
            {
                Assert.That(MathF.Abs(data[i]), Is.LessThanOrEqualTo(thresholdLin + 1e-4f),
                    $"Animated path: channel {ch} sample {i} exceeded threshold");
            }
        }
    }

    [Test]
    public void Process_AnimatedRampedThreshold_TracksCurve()
    {
        // Threshold ramps from 0 dB at t=0 to -20 dB at t=duration. The output ceiling must
        // follow the curve — early samples allowed near 1.0, late samples capped near 0.1.
        const int sampleCount = SampleRate; // 1 second
        var duration = MediaTime.FromSeconds(1);

        using var input = CreateBuffer(1, sampleCount,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));

        using var node = CreateNode(thresholdDb: 0f, releaseMs: 1f);
        node.Threshold.SetKeyFrameAnimation(Ramp(0f, -20f, duration));
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        int lookaheadSamples = LookaheadSamples();
        var data = output.GetChannelData(0);

        float earlyPeak = 0f;
        for (int i = lookaheadSamples; i < sampleCount / 8; i++)
            earlyPeak = MathF.Max(earlyPeak, MathF.Abs(data[i]));

        float latePeak = 0f;
        for (int i = (sampleCount * 7) / 8; i < sampleCount; i++)
            latePeak = MathF.Max(latePeak, MathF.Abs(data[i]));

        Assert.That(earlyPeak, Is.GreaterThan(0.5f),
            $"Early region should follow the ~0 dB threshold (got peak {earlyPeak}).");
        Assert.That(latePeak, Is.LessThan(0.2f),
            $"Late region should follow the ~-20 dB threshold (got peak {latePeak}).");
    }

    [Test]
    public void Process_ReleaseIir_RecoversExponentially()
    {
        // Hot burst followed by silence. After the burst the gain envelope must approach 1.0 along
        // an exponential whose time constant is Release. A flipped attack/release direction or
        // wrong sign would either snap immediately or never recover.
        const int burstSamples = 1024;
        const float thresholdDb = -12f;
        const float releaseMs = 100f;
        int tailSamples = (int)(SampleRate * 0.6f); // ≈ 6 release time constants
        int total = burstSamples + tailSamples;

        using var input = CreateBuffer(1, total, (_, i) =>
            i < burstSamples
                ? 2.0f * MathF.Sin(2f * MathF.PI * 1000f * i / SampleRate)
                : 0.1f * MathF.Sin(2f * MathF.PI * 1000f * i / SampleRate));

        using var node = CreateNode(thresholdDb: thresholdDb, releaseMs: releaseMs, lookaheadMs: 0f);
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(total));

        var data = output.GetChannelData(0);
        var inData = input.GetChannelData(0);

        // Sample the gain envelope (≈ output / input) at ~0.5τ, ~1τ, and ~5τ into the silent tail.
        // It should rise monotonically and approach 1.0 within several time constants.
        int oneTau = (int)(releaseMs * 0.001f * SampleRate);
        var samplePoints = new[]
        {
            burstSamples + oneTau / 2,
            burstSamples + oneTau,
            burstSamples + oneTau * 5,
        };

        var gains = new float[samplePoints.Length];
        for (int k = 0; k < samplePoints.Length; k++)
        {
            int idx = samplePoints[k];
            // Step forward to the next non-trivial input sample so we are not dividing by ~0.
            while (idx < total - 1 && MathF.Abs(inData[idx]) < 0.05f) idx++;
            gains[k] = data[idx] / inData[idx];
        }

        Assert.That(gains[1], Is.GreaterThan(gains[0]),
            $"Gain should rise during release (early={gains[0]}, mid={gains[1]}).");
        Assert.That(gains[2], Is.GreaterThan(gains[1]),
            $"Gain should keep rising toward unity (mid={gains[1]}, late={gains[2]}).");
        Assert.That(gains[2], Is.GreaterThan(0.95f).And.LessThanOrEqualTo(1.0f + 1e-3f),
            $"Gain should approach 1.0 after ~5 time constants (got {gains[2]}).");
    }

    [Test]
    public void Process_ContiguousChunks_PreserveGainEnvelope()
    {
        // Cap a hot signal with a long release in chunk 1, then silence in chunk 2. Chunk 2's
        // output[0] inherits the gain from the end of chunk 1 and must not jump back to unity —
        // that would only happen if Reset() fired erroneously between contiguous chunks.
        const int chunkSamples = 1024;
        const float thresholdDb = -12f;

        using var hotInput = CreateBuffer(1, chunkSamples,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));

        using var node = CreateNode(thresholdDb: thresholdDb, releaseMs: 5000f, lookaheadMs: 0f);
        node.AddInput(new BufferReplayNode(hotInput));

        var firstCtx = CreateContext(chunkSamples, start: MediaTime.Zero);
        using var firstOut = node.Process(firstCtx);
        var firstData = firstOut.GetChannelData(0);

        // Find the last non-trivial input sample to estimate the gain at end of chunk 1.
        int lastIdx = chunkSamples - 1;
        while (lastIdx > 0 && MathF.Abs(hotInput.GetChannelData(0)[lastIdx]) < 0.5f) lastIdx--;
        float endGainChunk1 = firstData[lastIdx] / hotInput.GetChannelData(0)[lastIdx];

        Assert.That(endGainChunk1, Is.LessThan(0.7f),
            $"Sanity: limiter should be heavily attenuating at end of chunk 1 (gain={endGainChunk1}).");

        // Chunk 2: hot input again, contiguous in time. The first sample's gain should be
        // close to endGainChunk1 (release barely had time to recover), not 1.0.
        var secondStart = firstCtx.TimeRange.Start + firstCtx.TimeRange.Duration;
        node.RemoveInput(node.Inputs[0]);
        using var hotInput2 = CreateBuffer(1, chunkSamples,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));
        node.AddInput(new BufferReplayNode(hotInput2));

        using var secondOut = node.Process(CreateContext(chunkSamples, start: secondStart));
        var secondData = secondOut.GetChannelData(0);

        int firstNonTrivial = 0;
        while (firstNonTrivial < chunkSamples && MathF.Abs(hotInput2.GetChannelData(0)[firstNonTrivial]) < 0.5f) firstNonTrivial++;
        float startGainChunk2 = secondData[firstNonTrivial] / hotInput2.GetChannelData(0)[firstNonTrivial];

        Assert.That(startGainChunk2, Is.LessThan(0.9f),
            $"Gain envelope should carry across contiguous chunks (got start gain {startGainChunk2}).");
    }

    [Test]
    public void Process_NoInputs_Throws()
    {
        using var node = CreateNode();
        Assert.Throws<InvalidOperationException>(() => node.Process(CreateContext(128)));
    }

    [Test]
    public void Process_MultipleInputs_Throws()
    {
        using var input1 = CreateBuffer(2, 128, (_, _) => 0f);
        using var input2 = CreateBuffer(2, 128, (_, _) => 0f);

        using var node = CreateNode();
        node.AddInput(new BufferReplayNode(input1));
        node.AddInput(new BufferReplayNode(input2));

        Assert.Throws<InvalidOperationException>(() => node.Process(CreateContext(128)));
    }

    [Test]
    public void Process_SampleRateMismatch_Throws()
    {
        using var input = CreateBuffer(2, 128, (_, _) => 0f, sampleRate: 44100);
        using var node = CreateNode();
        node.AddInput(new BufferReplayNode(input));

        // Context says 48000, input is 44100 — must surface as a clear error rather than
        // silently producing wrong-pitch output.
        Assert.Throws<InvalidOperationException>(
            () => node.Process(CreateContext(128, sampleRate: SampleRate)));
    }

    [Test]
    public void Process_NaNParameter_DoesNotProduceNaNOutput()
    {
        const int sampleCount = 1024;
        using var input = CreateBuffer(2, sampleCount,
            (_, i) => 0.5f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));

        using var node = new LimiterNode
        {
            Threshold = Property.CreateAnimatable(float.NaN),
            Release = Property.CreateAnimatable(float.NaN),
            Lookahead = Property.CreateAnimatable(float.NaN),
            MakeupGain = Property.CreateAnimatable(float.NaN),
        };
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        for (int ch = 0; ch < 2; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = 0; i < sampleCount; i++)
            {
                Assert.That(float.IsFinite(data[i]), Is.True,
                    $"Channel {ch} sample {i} = {data[i]} (NaN/Inf must not reach the output).");
            }
        }
    }

    [Test]
    public void Process_OutOfRangeParameters_AreClampedNotThrown()
    {
        const int sampleCount = 2048;
        const float thresholdLin = 1f;

        using var input = CreateBuffer(2, sampleCount,
            (_, i) => 2.0f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));

        using var node = new LimiterNode
        {
            Threshold = Property.CreateAnimatable(999f),
            Release = Property.CreateAnimatable(-100f),
            Lookahead = Property.CreateAnimatable(9999f),
            MakeupGain = Property.CreateAnimatable(999f),
        };
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        float upperBound = thresholdLin * MathF.Pow(10f, MaxMakeupGainDb / 20f);
        int lookaheadSamples = LookaheadSamples(SampleRate, MaxLookaheadMs);
        for (int ch = 0; ch < 2; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = lookaheadSamples; i < sampleCount; i++)
            {
                Assert.That(float.IsFinite(data[i]), Is.True);
                Assert.That(MathF.Abs(data[i]), Is.LessThanOrEqualTo(upperBound + 1e-3f));
            }
        }
    }

    [Test]
    public void Process_NaNInputSamples_AreSanitizedToZero()
    {
        // Asserts that NaN/Inf input samples are sanitized; rationale lives in
        // LimiterNode.IngestSample.
        const int sampleCount = 1024;

        using var input = CreateBuffer(2, sampleCount, (ch, i) =>
        {
            if (i % 100 == 0) return float.NaN;
            if (i % 100 == 50) return float.PositiveInfinity;
            return 0.5f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate);
        });

        using var node = CreateNode();
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(sampleCount));

        for (int ch = 0; ch < 2; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = 0; i < sampleCount; i++)
            {
                Assert.That(float.IsFinite(data[i]), Is.True,
                    $"Channel {ch} sample {i} = {data[i]} (NaN/Inf input must be sanitized).");
            }
        }
    }

    [Test]
    public void Process_ContiguousNonFiniteBurst_AreSanitizedToZero()
    {
        // The strided NaN/Inf test never puts non-finite values on consecutive samples. A clustered
        // burst is more realistic; IngestSample sanitizes each sample independently, so a contiguous
        // run must still produce finite, bounded output.
        const int sampleCount = 1024;
        const int burstStart = 400;
        const int burstLength = 64;

        using var input = CreateBuffer(2, sampleCount, (_, i) =>
        {
