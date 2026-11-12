using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Media;

using static Beutl.Audio.Effects.CompressorParameters;
using static Beutl.UnitTests.Engine.Audio.AudioTestAnimations;
using static Beutl.UnitTests.Engine.Audio.AudioTestBuffers;
using static Beutl.UnitTests.Engine.Audio.AudioTestContexts;
using static Beutl.UnitTests.Engine.Audio.AudioTestLevels;

namespace Beutl.UnitTests.Engine.Audio;

[TestFixture]
public class CompressorNodeTests
{
    private const int SampleRate = 48000;

    internal static CompressorNode CreateNode(
        float threshold = -20f,
        float ratio = 4f,
        float attack = 5f,
        float release = 50f,
        float knee = 0f,
        float makeup = 0f)
    {
        return new CompressorNode
        {
            Threshold = Property.CreateAnimatable(threshold),
            Ratio = Property.CreateAnimatable(ratio),
            Attack = Property.CreateAnimatable(attack),
            Release = Property.CreateAnimatable(release),
            Knee = Property.CreateAnimatable(knee),
            MakeupGain = Property.CreateAnimatable(makeup)
        };
    }

    [Test]
    public void Process_SilenceInput_ProducesExactSilenceOutput()
    {
        // Smoke test: silent input must come out exactly silent.
        const int sampleCount = SampleRate / 4;
        using var input = new AudioBuffer(SampleRate, 2, sampleCount);
        // Default-constructed AudioBuffer is zeroed, so no fill needed.
        var source = new BufferReplayNode(input);
        using var node = CreateNode();
        node.AddInput(source);

        var ctx = CreateContext(MediaTime.Zero, MediaTime.FromSeconds(0.25));
        using var output = node.Process(ctx);

        for (int ch = 0; ch < output.ChannelCount; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = 0; i < output.SampleCount; i++)
            {
                Assert.That(data[i], Is.EqualTo(0f),
                    $"Silent input must produce exact-zero output, but [{ch}][{i}] = {data[i]}");
            }
        }
    }

    [Test]
    public void Process_AttackTimeConstant_EnvelopeReachesAbout63PercentAfterAttackMs()
    {
        // A one-pole IIR with time constant attackMs should reach ~(1 - 1/e) ≈ 63% of its target
        // after attackMs. Catches a dropped ms→s conversion in ComputeCoeff, which would leave the
        // envelope near -100 dB.
        const float attackMs = 50f;
        const int sampleCount = SampleRate; // 1 s
        const int stepAt = SampleRate / 10; // step at 100 ms; envelope sits at MinDb until then
        using var input = new AudioBuffer(SampleRate, 1, sampleCount);
        var data = input.GetChannelData(0);
        for (int i = stepAt; i < sampleCount; i++)
        {
            data[i] = 1f; // exactly 0 dB peak after the step
        }

        // Threshold = -50 dB is load-bearing: it sits far above the buggy frozen envelope (-100 dB),
        // so the buggy reconstruction lands ~13 dB from the -36.79 dB target, outside the ±5 dB
        // tolerance (a threshold of -40 or lower would falsely pass). Knee=0 keeps the formula linear
        // so the envelope is back-solvable.
        const float thresholdDb = -50f;
        const float ratio = 4f;
        const float slope = 1f - 1f / ratio; // 0.75
        using var node = CreateNode(threshold: thresholdDb, ratio: ratio, attack: attackMs, release: 100f, knee: 0f);
        node.AddInput(new BufferReplayNode(input));
        var ctx = CreateContext(MediaTime.Zero, MediaTime.FromSeconds(1.0));
        using var output = node.Process(ctx);

        // Sample exactly attackMs after the step: envelopeDb ≈ 0 - 100/e ≈ -36.79 dB there
        // (inputDb_max = 0 dB, initial = MinDb = -100 dB).
        int probeIdx = stepAt + (int)(attackMs * 0.001f * SampleRate);
        // Reconstruct envelopeDb from observed gain: gainLinear = output / input.
        float gainLinear = MathF.Abs(output.GetChannelData(0)[probeIdx] / data[probeIdx]);
        float gainReductionDb = -20f * MathF.Log10(gainLinear);

        // Load-bearing assertion: expected reduction ≈ slope * (-36.79 - thresholdDb) ≈ 9.91 dB.
        // Under the ms→s bug the envelope stays below threshold (reduction 0), which the tolerance excludes.
        Assert.That(gainReductionDb, Is.EqualTo(9.91f).Within(2f),
            $"At t = attackMs ({attackMs} ms), expected ≈9.91 dB reduction but got {gainReductionDb:F2} dB. " +
            $"Near 0 dB indicates ComputeCoeff lost its ms→s conversion.");

        // Secondary back-solve to make the failure mode human-readable.
        float reconstructedEnvelopeDb = thresholdDb + gainReductionDb / slope;
        Assert.That(reconstructedEnvelopeDb, Is.EqualTo(-36.79f).Within(5f),
            $"After attackMs={attackMs} ms, envelope should reach ~63% (≈-36.79 dB) but got {reconstructedEnvelopeDb:F2} dB");
    }

    [Test]
    public void Process_BelowThreshold_LeavesSignalUnchanged()
    {
        // Amplitude 0.05 (≈-26 dB) is below the -20 dB threshold, so output must be a bit-identical
        // pass-through (gain = 1.0 exactly). Asserted with no tolerance to catch any near-zero
        // residual gain a future bug might inject.
        const int sampleCount = SampleRate / 2;
        using var input = CreateSineBuffer(0.05f, 1000f, sampleCount);
        var source = new BufferReplayNode(input);

        using var node = CreateNode();
        node.AddInput(source);

        var ctx = CreateContext(MediaTime.Zero, MediaTime.FromSeconds(0.5));

        using var output = node.Process(ctx);

        for (int ch = 0; ch < input.ChannelCount; ch++)
        {
            var inData = input.GetChannelData(ch);
            var outData = output.GetChannelData(ch);
            for (int i = 0; i < sampleCount; i++)
            {
                Assert.That(outData[i], Is.EqualTo(inData[i]));
            }
        }
    }

    [Test]
    public void Process_AboveThreshold_AppliesExpectedGainReduction()
    {
        // Sine above threshold. Analytic steady-state is -15.23 dB but the per-sample peak detector
        // dips at zero crossings, so the measured peak sits near -13.5 dB. The ±2.5 band spans both
        // values: sensitive to a slope sign flip or missing makeup without encoding a detector-specific
        // magic number.
        const int sampleCount = SampleRate;
        using var input = CreateSineBuffer(0.9f, 1000f, sampleCount);
        var source = new BufferReplayNode(input);

        using var node = CreateNode();
        node.AddInput(source);

        var ctx = CreateContext(MediaTime.Zero, MediaTime.FromSeconds(1.0));

        using var output = node.Process(ctx);

        float steadyStartSample = SampleRate / 2;
        float outputPeakDb = PeakDb(output, (int)steadyStartSample);

        Assert.That(outputPeakDb, Is.EqualTo(-13.5f).Within(2.5f));
    }

    [Test]
    public void Process_MakeupGain_RaisesOutputAboveReducedLevel()
    {
        const int sampleCount = SampleRate;
        using var input = CreateSineBuffer(0.9f, 1000f, sampleCount);
        var source = new BufferReplayNode(input);

        using var node = CreateNode(makeup: 6f);
        node.AddInput(source);

        var ctx = CreateContext(MediaTime.Zero, MediaTime.FromSeconds(1.0));

        using var output = node.Process(ctx);

        float steadyStartSample = SampleRate / 2;
        float outputPeakDb = PeakDb(output, (int)steadyStartSample);

        // Makeup adds on top of the compressed level: same ±2.5 band shifted up by +6 dB
        // (measured near -7.5 dB).
        Assert.That(outputPeakDb, Is.EqualTo(-7.5f).Within(2.5f));
    }

    [Test]
    public void Process_RatioOne_PassesSignalThroughUnchanged()
    {
        const int sampleCount = SampleRate / 4;
        using var input = CreateSineBuffer(0.9f, 1000f, sampleCount);
        var source = new BufferReplayNode(input);

        using var node = CreateNode(ratio: 1f);
        node.AddInput(source);

        var ctx = CreateContext(MediaTime.Zero, MediaTime.FromSeconds(0.25));

        using var output = node.Process(ctx);

        for (int ch = 0; ch < input.ChannelCount; ch++)
        {
            var inData = input.GetChannelData(ch);
            var outData = output.GetChannelData(ch);
            for (int i = 0; i < sampleCount; i++)
            {
                Assert.That(outData[i], Is.EqualTo(inData[i]).Within(1e-6f));
            }
        }
    }

    [Test]
    public void Process_RatioBelowOne_ClampsToPassthrough()
    {
        // Animation/programmatic assignment can push ratio below 1; the node must clamp it to 1
        // (passthrough) rather than amplify above the threshold.
        const int sampleCount = SampleRate / 4;
        using var input = CreateSineBuffer(0.9f, 1000f, sampleCount);
        var source = new BufferReplayNode(input);

        using var node = CreateNode(ratio: 0.5f);
        node.AddInput(source);

        var ctx = CreateContext(MediaTime.Zero, MediaTime.FromSeconds(0.25));

        using var output = node.Process(ctx);

        float outputPeakDb = PeakDb(output, sampleCount / 2);
        float inputPeakDb = PeakDb(input, 0);
        Assert.That(outputPeakDb, Is.EqualTo(inputPeakDb).Within(0.5f));
    }

    [Test]
    public void Process_LinkedStereo_AppliesSameGainToBothChannels()
    {
        // L (0.9 sine) drives compression; R (0.05 sine) is below threshold and wouldn't compress
        // alone. Linked-stereo applies L's gain reduction to R, so R is attenuated by the same amount.
        const int sampleCount = SampleRate;
        using var input = new AudioBuffer(SampleRate, 2, sampleCount);
        float leftInputPeakDb = 20f * MathF.Log10(0.9f);
        float rightInputPeakDb = 20f * MathF.Log10(0.05f);
        var lData = input.GetChannelData(0);
        var rData = input.GetChannelData(1);
        for (int i = 0; i < sampleCount; i++)
        {
            float t = 2f * MathF.PI * 1000f * i / SampleRate;
            lData[i] = 0.9f * MathF.Sin(t);
            rData[i] = 0.05f * MathF.Sin(t);
        }
        var source = new BufferReplayNode(input);

        using var node = CreateNode();
        node.AddInput(source);

        var ctx = CreateContext(MediaTime.Zero, MediaTime.FromSeconds(1.0));

        using var output = node.Process(ctx);

        int steadyStart = SampleRate / 2;
        float leftPeakDb = PeakDb(output, steadyStart, channel: 0);
        float rightPeakDb = PeakDb(output, steadyStart, channel: 1);

        // L should be compressed to ~-13.5 dB (same ±2.5 band as the steady-state test above).
        Assert.That(leftPeakDb, Is.EqualTo(-13.5f).Within(2.5f),
            "Sanity check: this test relies on L being compressed; if this fails the linked-gain expectation below is moot.");

        // L's measured gain reduction is applied to R by linked-stereo design, so R lands the same
        // dB distance below its input peak.
        float leftGainReductionDb = leftInputPeakDb - leftPeakDb;
        float expectedRightDb = rightInputPeakDb - leftGainReductionDb;
        Assert.That(rightPeakDb, Is.EqualTo(expectedRightDb).Within(1.5f));
    }

    [Test]
    public void Process_NonContiguousTimeRange_ResetsEnvelope()
    {
        // Second chunk starts at a non-contiguous time, so the envelope must reset to MinDb.
        const int chunkSamples = SampleRate / 10;
        using var loud = CreateConstantBuffer(0.9f, chunkSamples);

        using var node = CreateNode(release: 1000f);
        node.AddInput(new BufferReplayNode(loud));
        var ctx1 = CreateContext(MediaTime.Zero, MediaTime.FromSeconds(chunkSamples / (double)SampleRate));
        using var firstOutput = node.Process(ctx1);

        node.ClearInputs();
        using var loud2 = CreateConstantBuffer(0.9f, chunkSamples);
        node.AddInput(new BufferReplayNode(loud2));
        var ctxSeek = CreateContext(MediaTime.FromSeconds(5.0), MediaTime.FromSeconds(chunkSamples / (double)SampleRate));
        using var seekedOutput = node.Process(ctxSeek);

        using var nodeFresh = CreateNode(release: 1000f);
        using var loud3 = CreateConstantBuffer(0.9f, chunkSamples);
        nodeFresh.AddInput(new BufferReplayNode(loud3));
        using var freshOutput = nodeFresh.Process(
            CreateContext(MediaTime.Zero, MediaTime.FromSeconds(chunkSamples / (double)SampleRate)));

        float seekedFirst = MathF.Abs(seekedOutput.GetChannelData(0)[0]);
        float freshFirst = MathF.Abs(freshOutput.GetChannelData(0)[0]);
        Assert.That(seekedFirst, Is.EqualTo(freshFirst).Within(1e-4f));
    }

    [Test]
    public void Process_SampleRateChange_ResetsEnvelope()
    {
        const int chunkSamples = SampleRate / 10;
        using var loud = CreateConstantBuffer(0.9f, chunkSamples);

        using var node = CreateNode(release: 1000f);
        node.AddInput(new BufferReplayNode(loud));
        var ctx48 = CreateContext(MediaTime.Zero, MediaTime.FromSeconds(chunkSamples / (double)SampleRate));
        using var firstOutput = node.Process(ctx48);

        node.ClearInputs();
        const int altSampleRate = 44100;
        using var loud44 = CreateSineBuffer(0.9f, 1000f, altSampleRate / 10, 2, altSampleRate);
        node.AddInput(new BufferReplayNode(loud44));
        // Time continues but the sample rate changed → reset envelope and recompute coefficients.
        var ctx44 = new AudioProcessContext(
            new TimeRange(MediaTime.FromSeconds(chunkSamples / (double)SampleRate), MediaTime.FromSeconds(0.1)),
            altSampleRate,
            new AnimationSampler(),
            null);
        using var secondOutput = node.Process(ctx44);

        using var nodeFresh = CreateNode(release: 1000f);
        using var freshInput = CreateSineBuffer(0.9f, 1000f, altSampleRate / 10, 2, altSampleRate);
        nodeFresh.AddInput(new BufferReplayNode(freshInput));
        var ctxFresh = new AudioProcessContext(
            new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(0.1)),
            altSampleRate,
            new AnimationSampler(),
            null);
        using var freshOutput = nodeFresh.Process(ctxFresh);

        float secondFirst = MathF.Abs(secondOutput.GetChannelData(0)[0]);
        float freshFirst = MathF.Abs(freshOutput.GetChannelData(0)[0]);
        Assert.That(secondFirst, Is.EqualTo(freshFirst).Within(1e-4f));
    }

    [Test]
    public void Reset_ClearsEnvelopeState()
    {
        // Drive the envelope into compression, then Reset() and process a *contiguous* next chunk.
        // Contiguous time means no automatic reset, so any match with a fresh node must come from
        // the explicit Reset().
        const int chunkSamples = SampleRate / 10;
        var chunkDuration = MediaTime.FromSeconds(chunkSamples / (double)SampleRate);
        var ctx1 = CreateContext(MediaTime.Zero, chunkDuration);
        var ctx2 = CreateContext(chunkDuration, chunkDuration);

        using var node = CreateNode(release: 1000f);
        using var warmupInput = CreateConstantBuffer(0.9f, chunkSamples);
        node.AddInput(new BufferReplayNode(warmupInput));
        using var firstOutput = node.Process(ctx1);

        node.Reset();
        node.ClearInputs();
        using var followInput = CreateConstantBuffer(0.9f, chunkSamples);
        node.AddInput(new BufferReplayNode(followInput));
        using var afterResetOutput = node.Process(ctx2);

        using var nodeFresh = CreateNode(release: 1000f);
        using var freshInput = CreateConstantBuffer(0.9f, chunkSamples);
        nodeFresh.AddInput(new BufferReplayNode(freshInput));
        using var freshOutput = nodeFresh.Process(ctx1);

        Assert.That(
            MathF.Abs(afterResetOutput.GetChannelData(0)[0]),
            Is.EqualTo(MathF.Abs(freshOutput.GetChannelData(0)[0])).Within(1e-4f));
    }

    [Test]
    public void Process_AnimatedThreshold_EngagesAnimatedPath()
    {
        // Threshold animates from -10 dB (no compression for 0.05 input) to -40 dB (heavy
        // compression), so the output goes from louder to quieter — proving the animated path runs.
        const int sampleCount = SampleRate / 2;
        using var input = CreateConstantBuffer(0.05f, sampleCount);
        var source = new BufferReplayNode(input);

        using var node = CreateNode(threshold: -10f, ratio: 8f, attack: 1f);
        node.Threshold.SetKeyFrameAnimation(Ramp(-10f, -40f, MediaTime.FromSeconds(0.5)));
        node.AddInput(source);

        var ctx = CreateContext(MediaTime.Zero, MediaTime.FromSeconds(0.5));

        using var output = node.Process(ctx);

        int lastQuarterStart = sampleCount * 3 / 4;
        float earlyPeakDb = PeakDb(output, 0);
        float latePeakDb = PeakDb(output, lastQuarterStart);

        // Early threshold is above the input (no compression), late is below it (compression
        // engages), so the late portion must be measurably quieter.
        Assert.That(latePeakDb, Is.LessThan(earlyPeakDb - 2f),
            $"Animated threshold should attenuate the late portion (early≈{earlyPeakDb:F2} dB, late≈{latePeakDb:F2} dB)");
    }

    [Test]
    public void Process_InfinityInputSamples_DoesNotLeakNonFiniteOutput()
    {
        const int sampleCount = SampleRate / 4;
        using var input = CreateSineBuffer(0.9f, 1000f, sampleCount);
        for (int ch = 0; ch < input.ChannelCount; ch++)
        {
            var data = input.GetChannelData(ch);
            data[0] = float.PositiveInfinity;
            data[1] = float.PositiveInfinity;
        }

        var source = new BufferReplayNode(input);
        using var node = CreateNode();
        node.AddInput(source);

        var ctx = CreateContext(MediaTime.Zero, MediaTime.FromSeconds(0.25));
        using var output = node.Process(ctx);

        for (int ch = 0; ch < output.ChannelCount; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = 0; i < output.SampleCount; i++)
            {
                Assert.That(float.IsFinite(data[i]), Is.True,
                    $"Output sample [{ch}][{i}] = {data[i]} is not finite");
            }
        }

        // The steady-state region recovered to a sensible compressed level.
        float steadyPeakDb = PeakDb(output, sampleCount / 2);
        Assert.That(steadyPeakDb, Is.GreaterThan(-30f));
        Assert.That(steadyPeakDb, Is.LessThan(0f));
    }

    // Covers linked-peak guards in the stereo/surround and static/animated paths.
    [TestCase(2, false)]
    [TestCase(2, true)]
    [TestCase(4, false)]
    [TestCase(4, true)]
    public void Process_OneChannelInfinity_DoesNotReleaseCompressionOnValidChannels(int channels, bool animated)
    {
        // Without the guard, Infinity resets the envelope and valid channels briefly burst ~14 dB louder.
        const int sampleCount = SampleRate / 2;
        const float amplitude = 0.9f;
        const float thresholdDb = -20f;
        const float ratio = 4f;
        int corruptIndex = sampleCount / 2;
        var duration = MediaTime.FromSeconds(sampleCount / (double)SampleRate);

        using var input = CreateBuffer(channels, sampleCount, (_, _) => amplitude);
        input.GetChannelData(0)[corruptIndex] = float.PositiveInfinity;

        using var node = CreateNode(threshold: thresholdDb, ratio: ratio);
        if (animated)
        {
            node.Threshold.SetKeyFrameAnimation(Ramp(thresholdDb, thresholdDb, duration));
        }
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(MediaTime.Zero, duration));

        for (int ch = 0; ch < output.ChannelCount; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = 0; i < output.SampleCount; i++)
            {
                Assert.That(float.IsFinite(data[i]), Is.True,
                    $"Output sample [{ch}][{i}] = {data[i]} is not finite");
            }
        }

        float inputDb = 20f * MathF.Log10(amplitude);
        float slope = 1f - 1f / ratio;
        float compressedDb = inputDb - slope * (inputDb - thresholdDb);
        float afterCorruptDb = PeakDb(output, corruptIndex + 1, channel: 1);

        Assert.That(afterCorruptDb, Is.LessThan(compressedDb + 3f),
            $"A corrupt channel must not reset the shared envelope; channel 1 peaked at {afterCorruptDb:F2} dB " +
            $"after the Infinity against a steady state of {compressedDb:F2} dB.");
    }

    [Test]
    public void Process_NaNInputSamples_ProducesFiniteOutput()
    {
        // A NaN input stays NaN through any gain, so the sanitizer must replace it with 0.
        const int sampleCount = SampleRate / 4;
        using var input = CreateSineBuffer(0.9f, 1000f, sampleCount);
        input.GetChannelData(0)[0] = float.NaN;
        input.GetChannelData(1)[0] = float.NaN;

        var source = new BufferReplayNode(input);
        using var node = CreateNode();
        node.AddInput(source);

        var ctx = CreateContext(MediaTime.Zero, MediaTime.FromSeconds(0.25));
        using var output = node.Process(ctx);

        Assert.That(output.GetChannelData(0)[0], Is.EqualTo(0f));
        Assert.That(output.GetChannelData(1)[0], Is.EqualTo(0f));
        for (int ch = 0; ch < output.ChannelCount; ch++)
