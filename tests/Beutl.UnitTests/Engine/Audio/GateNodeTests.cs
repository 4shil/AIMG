using Beutl.Animation;
using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Engine;
using Beutl.Media;

using static Beutl.Audio.Effects.GateParameters;
using static Beutl.UnitTests.Engine.Audio.AudioTestAnimations;
using static Beutl.UnitTests.Engine.Audio.AudioTestBuffers;
using static Beutl.UnitTests.Engine.Audio.AudioTestContexts;
using static Beutl.UnitTests.Engine.Audio.AudioTestLevels;

namespace Beutl.UnitTests.Engine.Audio;

[TestFixture]
public class GateNodeTests
{
    private const int SampleRate = 48000;

    private static float MinGainWhereInputIsAudible(
        AudioBuffer input, AudioBuffer output, int startSample, float minInputAbs)
    {
        var inData = input.GetChannelData(0);
        var outData = output.GetChannelData(0);
        float min = float.MaxValue;
        for (int i = startSample; i < input.SampleCount; i++)
        {
            float a = MathF.Abs(inData[i]);
            if (a < minInputAbs) continue;
            float gain = MathF.Abs(outData[i]) / a;
            if (gain < min) min = gain;
        }
        return min;
    }

    internal static GateNode CreateNode(
        float threshold = -40f,
        float attack = 1f,
        float hold = 10f,
        float release = 50f,
        float range = -60f)
    {
        return new GateNode
        {
            Threshold = Property.CreateAnimatable(threshold),
            Attack = Property.CreateAnimatable(attack),
            Hold = Property.CreateAnimatable(hold),
            Release = Property.CreateAnimatable(release),
            Range = Property.CreateAnimatable(range)
        };
    }

    private static AudioBuffer MakeTwoPhaseBuffer(float loud, float quiet, int loudSamples, int totalSamples)
    {
        return CreateBuffer(2, totalSamples, (_, i) => i < loudSamples ? loud : quiet);
    }

    [Test]
    public void Process_SilenceInput_ProducesExactSilenceOutput()
    {
        const int sampleCount = SampleRate / 4;
        using var input = new AudioBuffer(SampleRate, 2, sampleCount);
        using var node = CreateNode();
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(MediaTime.Zero, MediaTime.FromSeconds(0.25)));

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
    public void Process_AboveThreshold_OpensAndPassesSignalThrough()
    {
        const int sampleCount = SampleRate / 2;
        using var input = CreateConstantBuffer(0.9f, sampleCount);
        using var node = CreateNode();
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(MediaTime.Zero, MediaTime.FromSeconds(0.5)));

        float inputPeakDb = PeakDb(input, 0);
        float outputPeakDb = PeakDb(output, sampleCount / 2);
        Assert.That(outputPeakDb, Is.EqualTo(inputPeakDb).Within(1f),
            $"Above-threshold signal should pass at unity (input≈{inputPeakDb:F2} dB, output≈{outputPeakDb:F2} dB)");
    }

    [Test]
    public void Process_BelowThreshold_AttenuatesTowardRange()
    {
        const int sampleCount = SampleRate / 2;
        using var input = CreateConstantBuffer(0.003f, sampleCount); // ≈-50 dB, below -40 threshold
        using var node = CreateNode(range: -60f);
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(MediaTime.Zero, MediaTime.FromSeconds(0.5)));

        float inputPeakDb = PeakDb(input, 0);
        float outputPeakDb = PeakDb(output, sampleCount / 2);
        Assert.That(outputPeakDb, Is.LessThan(inputPeakDb - 40f),
            $"Below-threshold signal should be heavily attenuated (input≈{inputPeakDb:F2} dB, output≈{outputPeakDb:F2} dB)");
    }

    [Test]
    public void Process_AttackTimeConstant_GainReachesAbout63PercentAfterAttackMs()
    {
        // After one attack time constant, gain covers 1 - 1/e of the distance to 0 dB.
        const float attackMs = 50f;
        const int sampleCount = SampleRate;
        const int stepAt = SampleRate / 10;
        using var input = CreateBuffer(1, sampleCount, (_, i) => i < stepAt ? 0f : 0.9f);
        using var node = CreateNode(threshold: -40f, attack: attackMs, hold: 0f, release: 100f, range: -100f);
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(MediaTime.Zero, MediaTime.FromSeconds(1.0)));

        int probeIdx = stepAt + (int)(attackMs * 0.001f * SampleRate);
        float gainLinear = MathF.Abs(output.GetChannelData(0)[probeIdx] / 0.9f);
        float gainDb = 20f * MathF.Log10(gainLinear);

        Assert.That(gainDb, Is.EqualTo(-36.8f).Within(8f),
            $"At t = attackMs ({attackMs} ms), gate gain should reach ≈-36.8 dB but got {gainDb:F2} dB. " +
            $"Near -100 dB indicates ComputeCoeff lost its ms→s conversion.");
    }

    [Test]
    public void Process_Hold_KeepsGateOpenAfterSignalDrops()
    {
        const int loudSamples = SampleRate / 10;
        const int quietSamples = SampleRate / 10;
        const int total = loudSamples + quietSamples;
        using var input = MakeTwoPhaseBuffer(0.9f, 0.005f, loudSamples, total); // quiet ≈-46 dB < -40

        using var holdNode = CreateNode(hold: 500f, release: 50f);
        holdNode.AddInput(new BufferReplayNode(input));
        using var holdOut = holdNode.Process(CreateContext(MediaTime.Zero, MediaTime.FromSeconds(total / (double)SampleRate)));

        using var noHoldNode = CreateNode(hold: 0f, release: 50f);
        noHoldNode.AddInput(new BufferReplayNode(input));
        using var noHoldOut = noHoldNode.Process(CreateContext(MediaTime.Zero, MediaTime.FromSeconds(total / (double)SampleRate)));

        int probeWidth = SampleRate / 25;
        float holdTailDb = PeakDb(holdOut, total - probeWidth, probeWidth);
        float noHoldTailDb = PeakDb(noHoldOut, total - probeWidth, probeWidth);

        Assert.That(holdTailDb, Is.GreaterThan(noHoldTailDb + 20f),
            $"Hold should keep the gate open over the quiet tail (hold≈{holdTailDb:F2} dB, no-hold≈{noHoldTailDb:F2} dB)");
    }

    [Test]
    public void Process_NonContiguousTimeRange_ResetsGate()
    {
        const int chunkSamples = SampleRate / 10;
        using var loud = CreateConstantBuffer(0.9f, chunkSamples);

        using var node = CreateNode();
        node.AddInput(new BufferReplayNode(loud));
        var ctx1 = CreateContext(MediaTime.Zero, MediaTime.FromSeconds(chunkSamples / (double)SampleRate));
        using var firstOutput = node.Process(ctx1);

        node.ClearInputs();
        using var loud2 = CreateConstantBuffer(0.9f, chunkSamples);
        node.AddInput(new BufferReplayNode(loud2));
        var ctxSeek = CreateContext(MediaTime.FromSeconds(5.0), MediaTime.FromSeconds(chunkSamples / (double)SampleRate));
        using var seekedOutput = node.Process(ctxSeek);

        using var nodeFresh = CreateNode();
        using var loud3 = CreateConstantBuffer(0.9f, chunkSamples);
        nodeFresh.AddInput(new BufferReplayNode(loud3));
        using var freshOutput = nodeFresh.Process(
            CreateContext(MediaTime.Zero, MediaTime.FromSeconds(chunkSamples / (double)SampleRate)));

        float seekedFirst = MathF.Abs(seekedOutput.GetChannelData(0)[0]);
        float freshFirst = MathF.Abs(freshOutput.GetChannelData(0)[0]);
        Assert.That(seekedFirst, Is.EqualTo(freshFirst).Within(1e-4f));
    }

    [Test]
    public void Process_SampleRateChange_ResetsGate()
    {
        const int chunkSamples = SampleRate / 10;
        using var loud = CreateConstantBuffer(0.9f, chunkSamples);

        using var node = CreateNode();
        node.AddInput(new BufferReplayNode(loud));
        var ctx48 = CreateContext(MediaTime.Zero, MediaTime.FromSeconds(chunkSamples / (double)SampleRate));
        using var firstOutput = node.Process(ctx48);

        node.ClearInputs();
        const int altSampleRate = 44100;
        using var loud44 = CreateConstantBuffer(0.9f, altSampleRate / 10, 2, altSampleRate);
        node.AddInput(new BufferReplayNode(loud44));
        var ctx44 = new AudioProcessContext(
            new TimeRange(MediaTime.FromSeconds(chunkSamples / (double)SampleRate), MediaTime.FromSeconds(0.1)),
            altSampleRate,
            new AnimationSampler(),
            null);
        using var secondOutput = node.Process(ctx44);

        using var nodeFresh = CreateNode();
        using var freshInput = CreateConstantBuffer(0.9f, altSampleRate / 10, 2, altSampleRate);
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
    public void Reset_ClearsGateState()
    {
        const int chunkSamples = SampleRate / 10;
        var chunkDuration = MediaTime.FromSeconds(chunkSamples / (double)SampleRate);
        var ctx1 = CreateContext(MediaTime.Zero, chunkDuration);
        var ctx2 = CreateContext(chunkDuration, chunkDuration);

        using var node = CreateNode();
        using var warmupInput = CreateConstantBuffer(0.9f, chunkSamples);
        node.AddInput(new BufferReplayNode(warmupInput));
        using var firstOutput = node.Process(ctx1);

        node.Reset();
        node.ClearInputs();
        using var followInput = CreateConstantBuffer(0.9f, chunkSamples);
        node.AddInput(new BufferReplayNode(followInput));
        using var afterResetOutput = node.Process(ctx2);

        using var nodeFresh = CreateNode();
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
        const int sampleCount = SampleRate / 2;
        using var input = CreateConstantBuffer(0.01f, sampleCount); // ≈-40 dB

        using var node = CreateNode(threshold: -60f, hold: 0f, release: 20f);
        node.Threshold.SetKeyFrameAnimation(Ramp(-60f, -20f, MediaTime.FromSeconds(0.5)));
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(MediaTime.Zero, MediaTime.FromSeconds(0.5)));

        int lastQuarterStart = sampleCount * 3 / 4;
        float earlyPeakDb = PeakDb(output, sampleCount / 8, sampleCount / 8);
        float latePeakDb = PeakDb(output, lastQuarterStart);
        Assert.That(latePeakDb, Is.LessThan(earlyPeakDb - 2f),
            $"Animated threshold should attenuate the late portion (early≈{earlyPeakDb:F2} dB, late≈{latePeakDb:F2} dB)");
    }

    [Test]
    public void Process_StaticAndAnimatedPaths_ProduceIdenticalOutputForConstantParameters()
    {
        const int loudSamples = SampleRate / 4;
        const int sampleCount = SampleRate / 2;
        var duration = MediaTime.FromSeconds(sampleCount / (double)SampleRate);
        using var input = MakeTwoPhaseBuffer(0.9f, 0.003f, loudSamples, sampleCount);

        using var staticNode = CreateNode(threshold: -40f, attack: 2f, hold: 5f, release: 30f, range: -50f);
        staticNode.AddInput(new BufferReplayNode(input));
        using var staticOut = staticNode.Process(CreateContext(MediaTime.Zero, duration));

        using var animatedNode = CreateNode(attack: 2f, hold: 5f, release: 30f, range: -50f);
        animatedNode.Threshold.SetKeyFrameAnimation(Ramp(-40f, -40f, duration));
        animatedNode.AddInput(new BufferReplayNode(input));
        using var animatedOut = animatedNode.Process(CreateContext(MediaTime.Zero, duration));

        for (int ch = 0; ch < staticOut.ChannelCount; ch++)
        {
            var s = staticOut.GetChannelData(ch);
            var a = animatedOut.GetChannelData(ch);
            for (int i = 0; i < sampleCount; i++)
            {
                Assert.That(a[i], Is.EqualTo(s[i]).Within(1e-4f),
                    $"Static and animated paths diverged at [{ch}][{i}]: static={s[i]}, animated={a[i]}");
            }
        }
    }

    [Test]
    public void Process_InfinityInputSamples_RecoversAndDoesNotLeakNonFiniteOutput()
    {
        const int sampleCount = SampleRate / 4;
        using var input = CreateConstantBuffer(0.9f, sampleCount);
        for (int ch = 0; ch < input.ChannelCount; ch++)
        {
            input.GetChannelData(ch)[0] = float.PositiveInfinity;
            input.GetChannelData(ch)[1] = float.PositiveInfinity;
        }

        using var node = CreateNode();
        node.AddInput(new BufferReplayNode(input));
        using var output = node.Process(CreateContext(MediaTime.Zero, MediaTime.FromSeconds(0.25)));

        for (int ch = 0; ch < output.ChannelCount; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = 0; i < output.SampleCount; i++)
            {
                Assert.That(float.IsFinite(data[i]), Is.True,
                    $"Output sample [{ch}][{i}] = {data[i]} is not finite");
            }
        }
    }

    [Test]
    public void Process_NaNInputSamples_ProducesFiniteOutput()
    {
        const int sampleCount = SampleRate / 4;
        using var input = CreateConstantBuffer(0.9f, sampleCount);
        input.GetChannelData(0)[0] = float.NaN;
        input.GetChannelData(1)[0] = float.NaN;

        using var node = CreateNode();
        node.AddInput(new BufferReplayNode(input));
        using var output = node.Process(CreateContext(MediaTime.Zero, MediaTime.FromSeconds(0.25)));

        Assert.That(output.GetChannelData(0)[0], Is.EqualTo(0f));
        Assert.That(output.GetChannelData(1)[0], Is.EqualTo(0f));
        for (int ch = 0; ch < output.ChannelCount; ch++)
        {
            var data = output.GetChannelData(ch);
            for (int i = 1; i < output.SampleCount; i++)
            {
                Assert.That(float.IsFinite(data[i]), Is.True);
            }
        }
    }

    public enum AnimatedParam { Threshold, Attack, Hold, Release, Range }

    [TestCase(AnimatedParam.Threshold)]
    [TestCase(AnimatedParam.Attack)]
    [TestCase(AnimatedParam.Hold)]
    [TestCase(AnimatedParam.Release)]
    [TestCase(AnimatedParam.Range)]
    public void Process_AnimatedNonFiniteValue_FallsBackWithoutMuting(AnimatedParam param)
    {
        const int sampleCount = SampleRate / 4;
        using var input = CreateConstantBuffer(0.9f, sampleCount);

        using var node = CreateNode();
        IProperty<float> target = param switch
        {
            AnimatedParam.Threshold => node.Threshold,
            AnimatedParam.Attack => node.Attack,
            AnimatedParam.Hold => node.Hold,
            AnimatedParam.Release => node.Release,
            AnimatedParam.Range => node.Range,
            _ => throw new ArgumentOutOfRangeException(nameof(param))
        };
        target.SetKeyFrameAnimation(Ramp(float.NaN, float.NaN, MediaTime.FromSeconds(0.25)));
        node.AddInput(new BufferReplayNode(input));

        using var output = node.Process(CreateContext(MediaTime.Zero, MediaTime.FromSeconds(0.25)));
