using System.Collections.Immutable;
using System.Reflection;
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
using Beutl.Serialization;

using static Beutl.UnitTests.Engine.Audio.AudioTestWaves;

namespace Beutl.UnitTests.Engine.Audio;

[TestFixture]
public class TimeStretchEffectTests
{
    private const int SampleRate = 48000;

    [TestCase(25f, 48000)]
    [TestCase(50f, 44100)]
    [TestCase(50f, 48000)]
    [TestCase(150f, 48000)]
    [TestCase(200f, 44100)]
    [TestCase(200f, 48000)]
    [TestCase(400f, 48000)]
    public void Process_PreservesPitchAndStereoChannels(float speed, int sampleRate)
    {
        using var node = CreateNode(speed, new SignalNode(sampleRate,
            (channel, index) => Sine(index, sampleRate, channel == 0 ? 440 : 660)));

        using AudioBuffer output = node.Process(Context(0, sampleRate * 2, sampleRate));

        Assert.That(output.SampleCount, Is.EqualTo(sampleRate * 2));
        Assert.That(output.ChannelCount, Is.EqualTo(2));
        for (int channel = 0; channel < 2; channel++)
        {
            ReadOnlySpan<float> data = output.GetChannelData(channel).Slice(sampleRate / 5, sampleRate);
            Assert.That(EstimateFrequency(data, sampleRate), Is.EqualTo(channel == 0 ? 440 : 660).Within(3));
            Assert.That(Rms(data), Is.InRange(0.25, 0.38), "Time stretching must retain audible signal level.");
        }
    }

    [TestCase(50f)]
    [TestCase(200f)]
    public void Process_ScalesTheTimeOfSourceEvents(float speed)
    {
        double factor = speed / 100d;
        using var node = CreateNode(speed, new SignalNode(SampleRate, (_, index) =>
        {
            double time = index / (double)SampleRate;
            return time is >= 1 and < 1.6 ? Sine(index, SampleRate, 440) : 0;
        }));
        using AudioBuffer output = node.Process(Context(0, (int)((2 / factor + 0.5) * SampleRate)));
        ReadOnlySpan<float> data = output.GetChannelData(0);

        Assert.That(WindowRms(data, 0.5 / factor, 0.1 / factor), Is.LessThan(0.005));
        Assert.That(WindowRms(data, 1.25 / factor, 0.1 / factor), Is.GreaterThan(0.25));
        Assert.That(WindowRms(data, 1.9 / factor, 0.1 / factor), Is.LessThan(0.005));
    }

    [Test]
    public void Process_ContinuousChunksMatchSingleRender()
    {
        using var wholeNode = CreateNode(160f, ToneSource());
        using AudioBuffer whole = wholeNode.Process(Context(0, SampleRate));
        using var chunkedNode = CreateNode(160f, ToneSource());
        int[] chunkSizes = [1, 37, 128, 997, 1024, 2048];

        int start = 0;
        int chunk = 0;
        while (start < SampleRate)
        {
            int count = Math.Min(chunkSizes[chunk++ % chunkSizes.Length], SampleRate - start);
            using AudioBuffer part = chunkedNode.Process(Context(start, count));
            for (int channel = 0; channel < 2; channel++)
            {
                Assert.That(part.GetChannelData(channel).ToArray(),
                    Is.EqualTo(whole.GetChannelData(channel).Slice(start, count).ToArray()),
                    $"Chunk at sample {start} changed the continuous output.");
            }
            start += count;
        }
    }

    [TestCase(1)]
    [TestCase(2)]
    public void Process_AtNormalSpeedIsTransparent(int channels)
    {
        var source = new SignalNode(SampleRate, (_, index) => Sine(index, SampleRate, 440), channels);
        using var node = CreateNode(100f, source);
        using AudioBuffer output = node.Process(Context(0, 997));

        Assert.That(output, Is.SameAs(source.Buffers.Single()));
        Assert.That(output.ChannelCount, Is.EqualTo(channels));
    }

    [Test]
    public void Process_SeekResetsBufferedAudio()
    {
        using var node = CreateNode(50f, ToneSource());
        using (node.Process(Context(0, SampleRate))) { }
        using AudioBuffer afterSeek = node.Process(Context(SampleRate / 4, SampleRate / 2));
        using var fresh = CreateNode(50f, ToneSource());
        using AudioBuffer expected = fresh.Process(Context(SampleRate / 4, SampleRate / 2));

        Assert.That(afterSeek.GetChannelData(0).ToArray(), Is.EqualTo(expected.GetChannelData(0).ToArray()));
    }

    [Test]
    public void Process_ChangingStaticSpeedReanchorsTheSource()
    {
        var effect = new TimeStretchEffect();
        effect.Speed.Value = 50f;
        using var node = new TimeStretchNode { Speed = effect.Speed };
        node.AddInput(ToneSource());
        using (node.Process(Context(0, SampleRate / 2))) { }
        effect.Speed.Value = 200f;

        using AudioBuffer changed = node.Process(Context(SampleRate / 2, SampleRate / 2));
        using var fresh = CreateNode(200f, ToneSource());
        using AudioBuffer expected = fresh.Process(Context(SampleRate / 2, SampleRate / 2));

        Assert.That(changed.GetChannelData(0).ToArray(), Is.EqualTo(expected.GetChannelData(0).ToArray()));
    }

    [Test]
    public void Process_SwappingTransitiveUpstreamClearsHistory()
    {
        using var upstream = new GainNode { Gain = Property.CreateAnimatable(100f) };
        upstream.AddInput(ToneSource());
        using var node = CreateNode(50f, upstream);
        using (node.Process(Context(0, SampleRate / 2))) { }
        upstream.ClearInputs();
        upstream.AddInput(new SignalNode(SampleRate, (_, _) => 0));

        using AudioBuffer output = node.Process(Context(SampleRate / 2, SampleRate / 2));

        Assert.That(output.GetChannelData(0).ToArray(), Is.All.Zero);
    }

    [Test]
    public void Process_ChangingSampleRateClearsHistory()
    {
        using var node = CreateNode(50f, ToneSource());
        using (node.Process(Context(0, SampleRate / 2))) { }
        node.ClearInputs();
        node.AddInput(new SignalNode(44100, (_, index) => Sine(index, 44100, 440)));

        using AudioBuffer output = node.Process(Context(44100 / 2, 44100, 44100));

        Assert.That(output.SampleRate, Is.EqualTo(44100));
        Assert.That(EstimateFrequency(output.GetChannelData(0).Slice(4410, 22050), 44100), Is.EqualTo(440).Within(3));
    }

    [Test]
    public void Process_DisposesConsumedSourceBuffers()
    {
        var source = ToneSource();
        using var node = CreateNode(200f, source);
        using AudioBuffer output = node.Process(Context(0, SampleRate));

        Assert.That(source.Buffers, Is.Not.Empty);
        foreach (AudioBuffer buffer in source.Buffers)
            Assert.Throws<ObjectDisposedException>(() => buffer.GetChannelData(0));
    }

    [Test]
    public void Process_ShortSourceIsFlushedAndPaddedWithSilence()
    {
        var source = new SignalNode(SampleRate, (_, index) => Sine(index, SampleRate, 440),
            length: SampleRate / 2);
        using var node = CreateNode(200f, source);

        using AudioBuffer output = node.Process(Context(0, SampleRate));

        Assert.That(Rms(output.GetChannelData(0).Slice(0, SampleRate / 8)), Is.GreaterThan(0.2));
        Assert.That(output.GetChannelData(0).Slice(SampleRate / 2).ToArray(), Is.All.Zero);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Process_AnimatedSpeedPreservesPitchAndSeekMapping(bool useGlobalClock)
    {
        var effect = new TimeStretchEffect { TimeRange = { Value = new TimeRange(MediaTime.FromSeconds(3), MediaTime.FromSeconds(2)) } };
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = useGlobalClock } };
        MediaTime offset = useGlobalClock ? effect.TimeRange.Value.Start : MediaTime.Zero;
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = offset }, Value = { Value = 50f }, Easing = { Value = new LinearEasing() } });
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = offset + MediaTime.FromSeconds(2) }, Value = { Value = 200f }, Easing = { Value = new LinearEasing() } });
        effect.Speed.SetKeyFrameAnimation(animation);
        var source = ToneSource();
        using var node = new TimeStretchNode { Speed = effect.Speed };
        node.AddInput(source);

        using AudioBuffer output = node.Process(Context(SampleRate, SampleRate));

        // Integral of 0.5 + 0.75*t over [0, 1] = 0.875 source seconds.
        Assert.That(source.Requests[0].Start, Is.EqualTo((long)(0.875 * SampleRate)).Within(1));
        Assert.That(EstimateFrequency(output.GetChannelData(0).Slice(SampleRate / 5, SampleRate / 2), SampleRate),
            Is.EqualTo(440).Within(3));
    }

    [TestCase(128)]
    [TestCase(256)]
    [TestCase(960)]
    [TestCase(2048)]
    public void Process_AnimatedSpeedIntegratesEveryOutputSample(int chunkFrames)
    {
        var effect = new TimeStretchEffect();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.Zero },
            Value = { Value = 50f },
            Easing = { Value = new LinearEasing() }
        });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(1) },
            Value = { Value = 200f },
            Easing = { Value = new LinearEasing() }
        });
        effect.Speed.SetKeyFrameAnimation(animation);
        using var node = new TimeStretchNode { Speed = effect.Speed };
        node.AddInput(ToneSource());

        for (int start = 0; start < SampleRate; start += chunkFrames)
        {
            using AudioBuffer output = node.Process(Context(start, Math.Min(chunkFrames, SampleRate - start)));
        }

        double expected = 0;
        for (int i = 0; i < SampleRate; i++)
            expected += animation.Interpolate(MediaTime.FromSeconds(i / (double)SampleRate)) / 100d;
        double position = StretcherSourcePosition(node);
        Assert.That(position, Is.EqualTo(expected).Within(1e-5),
            "Continuous playback must use the same integrated mapping as seeking.");
    }

    [TestCase(48000, 1, false)]
    [TestCase(48000, 37, false)]
    [TestCase(48000, 128, false)]
    [TestCase(44100, 1, false)]
    [TestCase(44100, 37, false)]
    [TestCase(48000, 1, true)]
    [TestCase(44100, 37, true)]
    public void Process_AnimatedSpeedWithRoundedDownTimestampsMatchesWholeRender(
        int sampleRate, int chunkFrames, bool globalClock)
    {
        const int frames = 1024;
        var effect = new TimeStretchEffect
        {
            TimeRange = { Value = new TimeRange(globalClock ? MediaTime.FromSeconds(3) : MediaTime.Zero, MediaTime.FromSeconds(1)) }
        };
        var animation = new KeyFrameAnimation<float> { UseGlobalClock = { Value = globalClock } };
        MediaTime offset = globalClock ? effect.TimeRange.Value.Start : MediaTime.Zero;
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = offset }, Value = { Value = 50f }, Easing = { Value = new LinearEasing() } });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = offset + MediaTime.FromSeconds(frames / (double)sampleRate) },
            Value = { Value = 200f },
            Easing = { Value = new LinearEasing() }
        });
        effect.Speed.SetKeyFrameAnimation(animation);
        using var wholeNode = new TimeStretchNode { Speed = effect.Speed };
        wholeNode.AddInput(new SignalNode(sampleRate, (_, index) => Sine(index, sampleRate, 440)));
        using var chunkedNode = new TimeStretchNode { Speed = effect.Speed };
        chunkedNode.AddInput(new SignalNode(sampleRate, (_, index) => Sine(index, sampleRate, 440)));
        using AudioBuffer whole = wholeNode.Process(Context(0, frames, sampleRate));
        var output = new float[frames];

        for (int start = 0; start < frames; start += chunkFrames)
        {
            int count = Math.Min(chunkFrames, frames - start);
            // Real playback timestamps can round down to the nearest representable tick.
            var context = new AudioProcessContext(new TimeRange(
                    MediaTime.FromTimeSpan(TimeSpan.FromTicks((long)((Int128)start * TimeSpan.TicksPerSecond / sampleRate))),
                    AudioProcessContext.GetDurationForSampleCount(count, sampleRate)),
                sampleRate, new AnimationSampler(), null);
            using AudioBuffer part = chunkedNode.Process(context);
            part.GetChannelData(0).CopyTo(output.AsSpan(start, count));
        }

        double expected = 0;
        for (int i = 0; i < frames; i++)
            expected += animation.GetAnimatedValue(effect.TimeRange.Value.Start + MediaTime.FromSeconds(i / (double)sampleRate)) / 100d;
        double position = StretcherSourcePosition(chunkedNode);
        Assert.That(position, Is.EqualTo(expected).Within(1e-8),
            "Tick quantization must not repeat the previous output sample's speed.");
        Assert.That(output, Is.EqualTo(whole.GetChannelData(0).ToArray()));
    }

    [Test]
    public void Process_FortyMillisecondSourceAtFourTimesSpeedEndsAtTenMilliseconds()
    {
        using var node = CreateNode(400f, new SignalNode(SampleRate,
            (_, index) => Sine(index, SampleRate, 440), length: 1920));

        using AudioBuffer output = node.Process(Context(0, 4800));

        Assert.That(Rms(output.GetChannelData(0).Slice(0, 480)), Is.GreaterThan(0.2));
        Assert.That(output.GetChannelData(0).Slice(480).ToArray(), Is.All.Zero,
            "A 1920-frame source must not emit real audio beyond 480 frames at 400%.");
    }

    [Test]
    public void Process_OvershootingAnimationUsesBoundedSpeedForBothSeekingAndPlayback()
    {
        var effect = new TimeStretchEffect();
        var animation = new KeyFrameAnimation<float>();
        animation.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 25f } });
        animation.KeyFrames.Add(new KeyFrame<float>
        {
            KeyTime = { Value = MediaTime.FromSeconds(1) },
            Value = { Value = 400f },
            Easing = { Value = new BackEaseIn() }
        });
        effect.Speed.SetKeyFrameAnimation(animation);
        Assert.That(animation.Interpolate(MediaTime.FromSeconds(0.4)), Is.LessThan(0),
            "This case must exercise an easing that would otherwise reverse the source mapping.");
        var source = ToneSource();
        using var node = new TimeStretchNode { Speed = effect.Speed };
        node.AddInput(source);

        using AudioBuffer output = node.Process(Context(SampleRate / 2, SampleRate / 2));

        double expectedSourceFrames = 0;
        for (int i = 0; i < SampleRate / 2; i++)
        {
            float raw = animation.Interpolate(MediaTime.FromSeconds(i / (double)SampleRate));
            expectedSourceFrames += Math.Clamp(raw, 25f, 400f) / 100d;
        }
        Assert.That(source.Requests[0].Start, Is.EqualTo(expectedSourceFrames).Within(1));
        Assert.That(EstimateFrequency(output.GetChannelData(0).Slice(SampleRate / 10, SampleRate / 4), SampleRate),
            Is.EqualTo(440).Within(3));
    }

    [Test]
    public void Process_PreservesOppositePhaseStereo()
    {
        using var node = CreateNode(50f, ToneSource());
        using AudioBuffer output = node.Process(Context(0, SampleRate));
        float[] negatedRight = output.GetChannelData(1).ToArray();
        for (int i = 0; i < negatedRight.Length; i++)
            negatedRight[i] = -negatedRight[i];

        Assert.That(negatedRight, Is.EqualTo(output.GetChannelData(0).ToArray()));
        Assert.That(EstimateFrequency(output.GetChannelData(0).Slice(SampleRate / 5, SampleRate / 2), SampleRate),
            Is.EqualTo(440).Within(3));
    }

    [TestCase(50f, 44100, 48000)]
    [TestCase(200f, 44100, 48000)]
    [TestCase(200f, 48000, 44100)]
    public void Composer_AppliesTheEffectToRealWaveAudio(float speed, int sourceRate, int outputRate)
    {
        WithTemporaryWave(sourceRate, sourceRate * 3, i => (Sine(i, sourceRate, 440), Sine(i, sourceRate, 660)), source =>
        {
            var effect = new TimeStretchEffect();
            effect.Speed.Value = speed;
            var sound = new SourceSound
            {
                TimeRange = { Value = new TimeRange(MediaTime.FromSeconds(3), MediaTime.FromSeconds(1)) },
                Source = { Value = source },
                Effect = { Value = effect }
            };
            using var resource = sound.ToResource(new CompositionContext(MediaTime.Zero) { Decoders = Beutl.UnitTests.Engine.Graphics.Rendering.TestMediaHelper.CreateRegistry() });
            using var composer = new Composer { SampleRate = outputRate };
            var range = new TimeRange(sound.Start, MediaTime.FromSeconds(1));
            var frame = new CompositionFrame(ImmutableArray.Create<EngineObject.Resource>(resource),
                range, default, new CompositionEligibility([sound]));

            using AudioBuffer? output = composer.Compose(range, frame);

            Assert.That(output, Is.Not.Null);
            Assert.That(EstimateFrequency(output!.GetChannelData(0).Slice(outputRate / 5, outputRate / 2), outputRate),
                Is.EqualTo(440).Within(3));
            Assert.That(EstimateFrequency(output.GetChannelData(1).Slice(outputRate / 5, outputRate / 2), outputRate),
                Is.EqualTo(660).Within(3));
        });
    }

    [TestCase(48000, 48000, 1920, 400f)]
    [TestCase(48000, 48000, 24000, 200f)]
    [TestCase(44100, 48000, 1764, 400f)]
    [TestCase(48000, 48000, 240, 25f)]
    public void Composer_ShortWaveStopsAtItsScaledEndAndKeepsSlowedAudio(
        int sourceRate, int outputRate, int sourceFrames, float speed)
    {
        WithTemporaryWave(sourceRate, sourceFrames, i => (Sine(i, sourceRate, 440), -Sine(i, sourceRate, 440)), source =>
        {
            var effect = new TimeStretchEffect();
            effect.Speed.Value = speed;
            var sound = new SourceSound
            {
                TimeRange = { Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(1)) },
                Source = { Value = source },
                Effect = { Value = effect },
                Gain = { Value = 75f }
            };
            using var resource = sound.ToResource(new CompositionContext(MediaTime.Zero) { Decoders = Beutl.UnitTests.Engine.Graphics.Rendering.TestMediaHelper.CreateRegistry() });
            using var composer = new Composer { SampleRate = outputRate };
            var range = sound.TimeRange.Value;
            var frame = new CompositionFrame(ImmutableArray.Create<EngineObject.Resource>(resource),
                range, default, new CompositionEligibility([sound]));

            using AudioBuffer? output = composer.Compose(range, frame);

            Assert.That(output, Is.Not.Null);
            int expected = (int)Math.Ceiling(sourceFrames / (double)sourceRate * outputRate / (speed / 100d));
            // A source at another rate is converted after the effects, and the converter's filter rings on for a few
            // samples past the end of the stretched audio. It is far below 1e-6 within a millisecond.
            if (sourceRate == outputRate)
            {
                Assert.That(output!.GetChannelData(0).Slice(expected).ToArray(), Is.All.Zero,
                    "Silence padding in SourceNode must not extend the real input budget.");
            }
            else
            {
                Assert.That(output!.GetChannelData(0).Slice(expected + outputRate / 1000).ToArray(), Is.All.EqualTo(0).Within(1e-6f),
                    "Silence padding in SourceNode must not extend the real input budget.");
            }
            if (speed < 100)
            {
