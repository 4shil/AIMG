using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Audio.Composing;
using Beutl.Audio.Effects;
using Beutl.Audio.Effects.Equalizer;
using Beutl.Audio.Graph;
using Beutl.Audio.Graph.Nodes;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Media;

using static Beutl.UnitTests.Engine.Audio.AudioTestBuffers;
using static Beutl.UnitTests.Engine.Audio.AudioTestContexts;

namespace Beutl.UnitTests.Engine.Audio;

[TestFixture]
public class AudioLatencyCompensationTests
{
    private const int SampleRate = 48000;

    private static int LookaheadSamples(float lookaheadMs, int sampleRate = SampleRate)
        => (int)(lookaheadMs / 1000f * sampleRate);

    private static LimiterNode CreateTransparentLimiter(float lookaheadMs)
        => new()
        {
            Threshold = Property.CreateAnimatable(LimiterParameters.MaxThresholdDb),
            Release = Property.CreateAnimatable(LimiterParameters.DefaultReleaseMs),
            Lookahead = Property.CreateAnimatable(lookaheadMs),
            MakeupGain = Property.CreateAnimatable(0f),
        };

    private static AudioProcessContext Context(MediaTime start, int sampleCount, int sampleRate = SampleRate)
        => Seconds(start, sampleCount, sampleRate);

    [Test]
    public void Composer_InlineDrainCountsPaddingOnceAcrossBothLimiters()
    {
        var duration = ExactDuration(SampleRate, SampleRate);
        var padding = ExactDuration(120, SampleRate);
        var sound = new LimiterTailSound
        {
            LimiterAfterClip = true,
            LookaheadMs = 5f,
            TimeRange = { Value = new TimeRange(MediaTime.Zero, duration) },
        };
        using var resource = Setup(sound, out var eligibility);
        using var composer = new Composer { SampleRate = SampleRate };
        var range = new TimeRange(MediaTime.Zero, duration + padding);
        using var first = ComposeWindow(composer, range, eligibility, resource);
        Assert.That(composer.GetTotalLatencySamples(SampleRate), Is.EqualTo(360));
        var nextRange = new TimeRange(range.End, ExactDuration(360, SampleRate));
        using var tail = ComposeWindow(composer, nextRange, eligibility);
        Assert.That(HasNonZero(tail!.GetChannelData(0)[^120..]), Is.True);
    }

    [Test]
    public void ProcessThenFlush_ConcatenatesToTheFullDelayedInput_NoLoss()
    {
        const float lookaheadMs = 5f;
        const int sampleCount = 2048;
        int L = LookaheadSamples(lookaheadMs);

        using var input = CreateBuffer(2, sampleCount, (_, i) => 0.25f * MathF.Sin(2f * MathF.PI * 330f * i / SampleRate));

        using var node = CreateTransparentLimiter(lookaheadMs);
        node.AddInput(new BufferReplayNode(input));

        using var processed = node.Process(Context(MediaTime.Zero, sampleCount));
        using var tail = node.Flush(Context(MediaTime.FromSeconds((double)sampleCount / SampleRate), sampleCount));

        var inData = input.GetChannelData(0);
        var procData = processed.GetChannelData(0);
        var tailData = tail.GetChannelData(0);
        for (int i = L; i < sampleCount; i++)
        {
            Assert.That(procData[i], Is.EqualTo(inData[i - L]).Within(1e-5f));
        }
        for (int k = 0; k < L; k++)
        {
            Assert.That(tailData[k], Is.EqualTo(inData[sampleCount - L + k]).Within(1e-5f));
        }
    }

    [Test]
    public void Flush_DefaultPassThrough_ReturnsSilence()
    {
        using var gain = new GainNode { Gain = Property.CreateAnimatable(100f) };
        using var buffer = CreateConstantBuffer(0.3f, 64);
        gain.AddInput(new BufferReplayNode(buffer));

        using var tail = gain.Flush(Context(MediaTime.FromSeconds(64.0 / SampleRate), 32));

        var data = tail.GetChannelData(0);
        for (int i = 0; i < tail.SampleCount; i++)
        {
            Assert.That(data[i], Is.EqualTo(0f), "A latency-free chain flushes to silence.");
        }
    }

    [Test]
    public void ResampleNode_GetTotalLatencySamples_ConvertsSourceLatencyToOutputRate()
    {
        const int sourceSampleRate = 48000;
        const int outputSampleRate = 44100;
        const float lookaheadMs = 5f;
        int sourceLatency = LookaheadSamples(lookaheadMs, sourceSampleRate);
        int expected = (int)Math.Ceiling(sourceLatency * (double)outputSampleRate / sourceSampleRate);

        using var limiter = CreateTransparentLimiter(lookaheadMs);
        using var resample = new ResampleNode { SourceSampleRate = sourceSampleRate };
        resample.AddInput(limiter);

        Assert.That(resample.GetTotalLatencySamples(outputSampleRate), Is.EqualTo(expected));
    }

    [Test]
    public void ResampleNode_Flush_DrainsUpstreamAtSourceRate()
    {
        const int sourceSampleRate = 48000;
        const int outputSampleRate = 44100;
        const float lookaheadMs = 5f;
        const int processSamples = 4096;
        const int flushSamples = 1024;

        using var source = new AbsoluteSineNode(sourceSampleRate);
        using var limiter = CreateTransparentLimiter(lookaheadMs);
        limiter.AddInput(source);
        using var resample = new ResampleNode { SourceSampleRate = sourceSampleRate };
        resample.AddInput(limiter);

        using var processed = resample.Process(Context(MediaTime.Zero, processSamples, outputSampleRate));
        using var tail = resample.Flush(Context(
            MediaTime.FromSeconds((double)processSamples / outputSampleRate),
            flushSamples,
            outputSampleRate));

        Assert.Multiple(() =>
        {
            Assert.That(processed.SampleRate, Is.EqualTo(outputSampleRate));
            Assert.That(tail.SampleRate, Is.EqualTo(outputSampleRate));
            Assert.That(HasNonZero(tail.GetChannelData(0)[..LookaheadSamples(lookaheadMs, outputSampleRate)]), Is.True,
                "ResampleNode.Flush must preserve the upstream limiter tail across the source-rate drain.");
        });
    }

    [Test]
    public void ResampleNode_PartialBlocksKeepExactOutputSampleCount()
    {
        const int sourceSampleRate = 48000;
        const int outputSampleRate = 44100;

        using var source = new RecordingFlushRequestNode();
        using var resample = new ResampleNode { SourceSampleRate = sourceSampleRate };
        resample.AddInput(source);

        using var processed = resample.Process(Context(MediaTime.Zero, 1, outputSampleRate));
        using var firstTail = resample.Flush(Context(
            MediaTime.FromSeconds(1.0 / outputSampleRate),
            1,
            outputSampleRate));
        using var secondTail = resample.Flush(Context(
            MediaTime.FromSeconds(2.0 / outputSampleRate),
            1,
            outputSampleRate));

        Assert.Multiple(() =>
        {
            Assert.That(processed.SampleCount, Is.EqualTo(1));
            Assert.That(firstTail.SampleCount, Is.EqualTo(1));
            Assert.That(secondTail.SampleCount, Is.EqualTo(1));
            Assert.That(source.TotalFlushedSamples, Is.EqualTo(2),
                "The two one-sample output drain blocks must consume only their non-overlapping source-rate ranges.");
        });
    }

    [Test]
    public void ResampleNode_PartialBlocksPreserveStreamingProgress()
    {
        const int sourceSampleRate = 48000;
        const int outputSampleRate = 44100;
        const int blockCount = 64;

        using var source = new IndexedAudioNode(sourceSampleRate);
        using var resample = new ResampleNode { SourceSampleRate = sourceSampleRate };
        resample.AddInput(source);

        float[] firstSamples = new float[blockCount];
        for (int i = 0; i < blockCount; i++)
        {
            using var output = resample.Process(Exact(ExactDuration(i, outputSampleRate), 1, outputSampleRate));
            firstSamples[i] = output.GetChannelData(0)[0];
        }

        Assert.That(firstSamples[^1] - firstSamples[0], Is.GreaterThan(50f),
            "Small output blocks must consume the resampled stream in order instead of replaying a growing pending backlog.");
    }

    [Test]
    public void ResampleNode_ReplacingInput_ResetsStreamingState()
    {
        const int sourceSampleRate = 48000;
        const int outputSampleRate = 44100;
        const int blockSamples = 1024;
        const int sourceSamples = 8192;

        using var sourceBufferA = CreateConstantBuffer(0.75f, sourceSamples, sampleRate: sourceSampleRate);
        using var sourceBufferB = CreateConstantBuffer(-0.75f, sourceSamples, sampleRate: sourceSampleRate);
        using var sourceA = new BufferReplayNode(sourceBufferA);
        using var sourceB = new BufferReplayNode(sourceBufferB);
        using var resample = new ResampleNode { SourceSampleRate = sourceSampleRate };
        resample.AddInput(sourceA);

        using var first = resample.Process(Exact(MediaTime.Zero, blockSamples, outputSampleRate));

        resample.ClearInputs();
        resample.AddInput(sourceB);
        using var second = resample.Process(
            Exact(ExactDuration(blockSamples, outputSampleRate), blockSamples, outputSampleRate));

        Assert.That(second.GetChannelData(0)[128..].ToArray(), Has.All.EqualTo(-0.75f).Within(1e-3f),
            "Replacing a same-format source must discard the previous resampler queue and filter history.");
    }

    [Test]
    public void ResampleNode_PartialBlocksRequestNonOverlappingTimestampRanges()
    {
        const int sourceSampleRate = 48000;
        const int outputSampleRate = 44100;
        const int blockCount = 64;

        using var source = new RampInputNode(sourceSampleRate);
        using var resample = new ResampleNode { SourceSampleRate = sourceSampleRate };
        resample.AddInput(source);

        MediaTime start = MediaTime.Zero;
        MediaTime blockDuration = ExactDuration(1, outputSampleRate);
        for (int i = 0; i < blockCount; i++)
        {
            using var output = resample.Process(Exact(start, 1, outputSampleRate));
            Assert.That(output.SampleCount, Is.EqualTo(1));
            start += blockDuration;
        }

        Assert.That(source.RequestedRanges, Has.Count.EqualTo(blockCount));
        Assert.That(source.RequestedRanges[0].Start, Is.EqualTo(0));
        for (int i = 1; i < source.RequestedRanges.Count; i++)
        {
            var previous = source.RequestedRanges[i - 1];
            var current = source.RequestedRanges[i];
            Assert.That(current.Start, Is.EqualTo(previous.Start + previous.Count),
                $"Source request {i} must begin where request {i - 1} ended.");
        }
    }

    [Test]
    public void ResampleNode_SameRateBlocksAtRoundedUpTimestampsStayContiguous()
    {
        const int sampleRate = 48000;

        using var source = new RampInputNode(sampleRate);
        using var resample = new ResampleNode { SourceSampleRate = sampleRate };
        resample.AddInput(source);

        // Readers that address samples by index round each start up to a whole tick, so a block's end
        // can land just past its last sample.
        long position = 23808;
        foreach (int count in new[] { 16384, 16384, 15232, 1024, 1024 })
        {
            var start = MediaTime.FromTimeSpan(TimeSpan.FromTicks(
                (long)Math.Ceiling(position * (double)TimeSpan.TicksPerSecond / sampleRate)));
            using var output = resample.Process(Exact(start, count, sampleRate));

            Assert.That(output.SampleCount, Is.EqualTo(count), $"block at {position}");
            Assert.That(output.GetChannelData(0)[0], Is.EqualTo(position * 0.01f), $"block at {position}");
            position += count;
        }
    }

    [Test]
    public void ClipNode_TerminalWindow_AppendsRecoveredTail()
    {
        const float lookaheadMs = 5f;
        int L = LookaheadSamples(lookaheadMs);
        const int clipSamples = 4096;
        var clipDuration = MediaTime.FromSeconds((double)clipSamples / SampleRate);

        var source = new AbsoluteSineNode(SampleRate);
        using var limiter = CreateTransparentLimiter(lookaheadMs);
        limiter.AddInput(source);

        using var clip = new ClipNode { Start = MediaTime.Zero, Duration = clipDuration };
        clip.AddInput(limiter);

        using var output = clip.Process(Context(MediaTime.Zero, clipSamples + L));

        Assert.That(HasNonZero(output.GetChannelData(0)[clipSamples..(clipSamples + L)], 1e-5f), Is.True,
            "The limiter's held tail, normally lost in the delay line, is recovered into the trailing L samples.");
    }

    [Test]
    public void ClipNode_ZeroLookahead_IsNoOp()
    {
        const int clipSamples = 2048;
        const int refOffset = 256;
        var clipDuration = MediaTime.FromSeconds((double)clipSamples / SampleRate);

        var sourceA = new AbsoluteSineNode(SampleRate);
        using var clipA = new ClipNode { Start = MediaTime.Zero, Duration = clipDuration };
        clipA.AddInput(sourceA);
        using var withDrain = clipA.Process(Context(MediaTime.Zero, clipSamples));

        var sourceB = new AbsoluteSineNode(SampleRate);
        using var clipB = new ClipNode { Start = MediaTime.Zero, Duration = clipDuration };
        clipB.AddInput(sourceB);
        using var reference = clipB.Process(Context(MediaTime.Zero, clipSamples - refOffset));

        var a = withDrain.GetChannelData(0);
        var b = reference.GetChannelData(0);
        for (int i = 0; i < clipSamples - refOffset; i++)
        {
            Assert.That(a[i], Is.EqualTo(b[i]).Within(1e-6f), $"L==0 drain must not perturb sample {i}.");
        }
    }

    [Test]
    public void Flush_AppliesDownstreamProcessing_ToTheTail()
    {
        const float lookaheadMs = 5f;
        const int sampleCount = 2048;
        int L = LookaheadSamples(lookaheadMs);

        using var input = CreateBuffer(2, sampleCount, (_, i) => 0.25f * MathF.Sin(2f * MathF.PI * 330f * i / SampleRate));
        using var limiter = CreateTransparentLimiter(lookaheadMs);
        limiter.AddInput(new BufferReplayNode(input));
        using var gain = new GainNode { Gain = Property.CreateAnimatable(50f) };
        gain.AddInput(limiter);

        using var processed = gain.Process(Context(MediaTime.Zero, sampleCount));
        using var tail = gain.Flush(Context(MediaTime.FromSeconds((double)sampleCount / SampleRate), sampleCount));

        var inData = input.GetChannelData(0);
        var tailData = tail.GetChannelData(0);
        for (int k = 0; k < L; k++)
        {
            Assert.That(tailData[k], Is.EqualTo(inData[sampleCount - L + k] * 0.5f).Within(1e-5f),
                $"Flushed tail sample {k} must have the downstream gain applied.");
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SpeedNode_Flush_MapsTheDrainToTheUpstreamSourceTimeline(bool animated)
    {
        const float lookaheadMs = 5f;
        const int sampleCount = 4096;
        int L = LookaheadSamples(lookaheadMs);

        var source = new AbsoluteSineNode(SampleRate);
        using var limiter = CreateTransparentLimiter(lookaheadMs);
        limiter.AddInput(source);
        var speedProperty = Property.CreateAnimatable(50f);
        if (animated)
        {
            speedProperty.SetKeyFrameAnimation(new KeyFrameAnimation<float>
            {
                KeyFrames =
                {
                    new KeyFrame<float>
                    {
                        KeyTime = { Value = MediaTime.Zero },
                        Value = { Value = 50f },
                        Easing = { Value = new LinearEasing() },
                    },
                    new KeyFrame<float>
                    {
                        KeyTime = { Value = MediaTime.FromSeconds(10) },
                        Value = { Value = 50f },
                        Easing = { Value = new LinearEasing() },
                    },
                },
            });
        }

        using var speed = new SpeedNode { Speed = speedProperty };
        speed.AddInput(limiter);

        using var processed = speed.Process(Context(MediaTime.Zero, sampleCount));
        using var tail = speed.Flush(
            Context(MediaTime.FromSeconds((double)sampleCount / SampleRate), sampleCount));

        Assert.That(HasNonZero(tail.GetChannelData(0)[..(L * 2)]), Is.True,
            "A non-unity SpeedNode must drain the upstream limiter at the resampler's source cursor, "
            + "not forward the output-domain time and reset the limiter.");
    }

    [TestCase(50f)]
    [TestCase(200f)]
    public void SpeedNode_Flush_AfterUnityProcessAndSpeedChange_UsesTrackedSourceCursor(float drainSpeed)
    {
        const float lookaheadMs = 5f;
        const int sampleCount = 4096;

        var source = new AbsoluteSineNode(SampleRate);
        using var limiter = CreateTransparentLimiter(lookaheadMs);
        limiter.AddInput(source);
        var speedProperty = Property.CreateAnimatable(100f);
        using var speed = new SpeedNode { Speed = speedProperty };
        speed.AddInput(limiter);

        using var processed = speed.Process(Context(MediaTime.Zero, sampleCount));
        speedProperty.Value = drainSpeed;
        using var tail = speed.Flush(
            Context(MediaTime.FromSeconds((double)sampleCount / SampleRate), sampleCount));

        Assert.That(HasNonZero(tail.GetChannelData(0)), Is.True,
            "A SpeedNode that processed at unity must retain the upstream source cursor when the "
            + "speed changes before its drain.");
    }

    [TestCase(50f)]
    [TestCase(200f)]
    public void SpeedNode_Flush_WhenSpeedChangesToUnity_KeepsTheMappedSourceCursor(float processSpeed)
    {
        const float lookaheadMs = 5f;
        const int sampleCount = 4096;

        var source = new AbsoluteSineNode(SampleRate);
        using var limiter = CreateTransparentLimiter(lookaheadMs);
        limiter.AddInput(source);
        var speedProperty = Property.CreateAnimatable(processSpeed);
        using var speed = new SpeedNode { Speed = speedProperty };
        speed.AddInput(limiter);

        using var processed = speed.Process(Context(MediaTime.Zero, sampleCount));
        speedProperty.Value = 100f;
        using var tail = speed.Flush(
            Context(MediaTime.FromSeconds((double)sampleCount / SampleRate), sampleCount));

        Assert.That(HasNonZero(tail.GetChannelData(0)), Is.True,
            "Switching to unity for the drain must not bypass the resampler's retained source cursor.");
    }

    [TestCase(50f)]
    [TestCase(200f)]
    public void SpeedNode_Flush_AfterAnimatedProcessAndStaticUnityTransition_RequestsUnityRate(
        float animatedSpeed)
    {
        const int sampleCount = 4096;

        using var input = new RecordingFlushRequestNode();
        var speedProperty = Property.CreateAnimatable(animatedSpeed);
        speedProperty.SetKeyFrameAnimation(ConstantSpeedAnimation(animatedSpeed));
        using var speed = new SpeedNode { Speed = speedProperty };
        speed.AddInput(input);

        using var processed = speed.Process(Context(MediaTime.Zero, sampleCount));
        speedProperty.SetKeyFrameAnimation(null);
        speedProperty.Value = 100f;
        using var tail = speed.Flush(
            Context(MediaTime.FromSeconds((double)sampleCount / SampleRate), sampleCount));

        Assert.That(input.TotalFlushedSamples, Is.InRange(sampleCount - 256, sampleCount + 256),
            "Switching from animated speed to static unity must reconfigure the resampler to a "
            + "one-source-sample-per-output-sample drain.");
        Assert.That(input.FirstFlushStart, Is.Not.Null);
        Assert.That(input.LastProcessedEnd, Is.Not.Null);
        Assert.That(
            Math.Abs((input.FirstFlushStart!.Value - input.LastProcessedEnd!.Value).ToTimeSpan().Ticks),
            Is.LessThanOrEqualTo(1),
            "The animated-to-static transition must preserve the exact upstream source cursor; "
            + "forwarding the output-domain start would reset a stateful upstream node.");
    }

    [Test]
    public void SpeedNode_Flush_WhenReturningToPreviousStaticSpeed_ReconfiguresAfterAnimation()
    {
        const int sampleCount = 4096;
        var chunkDuration = MediaTime.FromSeconds((double)sampleCount / SampleRate);

        using var input = new RecordingFlushRequestNode();
        var speedProperty = Property.CreateAnimatable(50f);
        using var speed = new SpeedNode { Speed = speedProperty };
        speed.AddInput(input);

        using var staticChunk = speed.Process(Context(MediaTime.Zero, sampleCount));
        speedProperty.SetKeyFrameAnimation(ConstantSpeedAnimation(200f));
        using var animatedChunk = speed.Process(Context(chunkDuration, sampleCount));
        speedProperty.SetKeyFrameAnimation(null);
        speedProperty.Value = 50f;
        using var tail = speed.Flush(Context(chunkDuration + chunkDuration, sampleCount));

        int expectedSourceSamples = sampleCount / 2;
        Assert.That(
            input.TotalFlushedSamples,
            Is.InRange(expectedSourceSamples - 256, expectedSourceSamples + 256),
            "Returning to the same static value used before animation must still restore the static "
            + "rate and filter instead of retaining the animated 200% configuration.");
    }

    [Test]
    public void MixerNode_Flush_MergesBranchTails()
    {
        const float lookaheadMs = 5f;
        const int sampleCount = 1024;
        int L = LookaheadSamples(lookaheadMs);

        using var inputA = CreateBuffer(2, sampleCount, (_, i) => 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));
        using var limiterA = CreateTransparentLimiter(lookaheadMs);
        limiterA.AddInput(new BufferReplayNode(inputA));
        using var silentB = new GainNode { Gain = Property.CreateAnimatable(100f) };
        using var bufferB = CreateConstantBuffer(0f, sampleCount);
        silentB.AddInput(new BufferReplayNode(bufferB));

        using var mixer = new MixerNode();
        mixer.AddInput(limiterA);
        mixer.AddInput(silentB);

        using var processed = mixer.Process(Context(MediaTime.Zero, sampleCount));
        using var tail = mixer.Flush(Context(MediaTime.FromSeconds((double)sampleCount / SampleRate), sampleCount));

        Assert.That(HasNonZero(tail.GetChannelData(0)[..L]), Is.True,
            "The mixer flush merged branch A's drained tail instead of returning silence.");
    }

    [Test]
    public void MixerNode_Process_DrainsEndedBranchTail()
    {
        const float lookaheadMs = 20f;
        const int processSamples = 4096;
        const int drainSamples = 1024;
        int L = LookaheadSamples(lookaheadMs);
        var branchEnd = ExactDuration(processSamples, SampleRate);

        using var input = CreateBuffer(2, processSamples, (_, i) =>
            0.25f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));
        using var limiter = CreateTransparentLimiter(lookaheadMs);
        limiter.AddInput(new BufferReplayNode(input));
        using var clip = new ClipNode { Start = MediaTime.Zero, Duration = branchEnd };
        clip.AddInput(limiter);

        using var mixer = new MixerNode();
        mixer.AddInput(clip);
        mixer.SetBranchEndTime(clip, branchEnd);

        using var processed = mixer.Process(Exact(MediaTime.Zero, processSamples, SampleRate));
        using var tail = mixer.Process(Exact(branchEnd, drainSamples, SampleRate));

        Assert.That(HasNonZero(tail.GetChannelData(0)[..L]), Is.True,
            "A branch that ended at the previous block must drain its retained tail during normal mixer processing.");
    }

    [Test]
    public void MixerNode_Process_AtExactTailBoundary_SkipsZeroLatencyStatefulBranch()
    {
        const int sampleCount = 256;
        var branchEnd = ExactDuration(sampleCount, SampleRate);

        using var sourceBuffer = CreateConstantBuffer(1f, sampleCount);
        using var delay = new DelayNode
        {
            DelayTime = Property.CreateExpression(0f),
            Feedback = Property.CreateExpression(100f),
            DryMix = Property.CreateExpression(0f),
            WetMix = Property.CreateExpression(100f),
        };
        delay.AddInput(new BufferReplayNode(sourceBuffer));

        using var mixer = new MixerNode();
        mixer.AddInput(delay);
        mixer.SetBranchEndTime(delay, branchEnd);

        using var processed = mixer.Process(Exact(MediaTime.Zero, sampleCount, SampleRate));
        using var tail = mixer.Process(Exact(branchEnd, sampleCount, SampleRate));

        Assert.That(tail.GetChannelData(0).ToArray(), Has.All.EqualTo(0f),
            "At branchEnd + reported latency, the mixer must not flush a zero-latency stateful branch.");
    }

    [Test]
    public void MixerNode_Process_UsesTerminalDrainLatencyForAnimatedBranchDeath()
    {
        const int sampleCount = 4096;
        var branchEnd = ExactDuration(sampleCount, SampleRate);
        var oneSample = ExactDuration(1, SampleRate);

        using var source = new AbsoluteSineNode(SampleRate);
        using var limiter = CreateTransparentLimiter(20f);
        limiter.Lookahead.SetKeyFrameAnimation(new KeyFrameAnimation<float>
        {
            KeyFrames =
            {
                new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 20f }, Easing = { Value = new LinearEasing() } },
                new KeyFrame<float> { KeyTime = { Value = branchEnd - oneSample }, Value = { Value = 0f }, Easing = { Value = new LinearEasing() } },
            },
        });
        limiter.AddInput(source);
        using var delay = new DelayNode
        {
            DelayTime = Property.CreateExpression(0f),
            Feedback = Property.CreateExpression(100f),
            DryMix = Property.CreateExpression(0f),
            WetMix = Property.CreateExpression(100f),
        };
        delay.AddInput(limiter);

        using var mixer = new MixerNode();
        mixer.AddInput(delay);
        mixer.SetBranchEndTime(delay, branchEnd);

        using var processed = mixer.Process(Exact(MediaTime.Zero, sampleCount, SampleRate));
        using var tail = mixer.Process(Exact(branchEnd, sampleCount, SampleRate));

        Assert.That(tail.GetChannelData(0).ToArray(), Has.All.EqualTo(0f),
            "Mixer branch liveness must use the terminal animated drain latency, not the public worst case.");
    }

    [Test]
    public void MixerNode_Process_AfterSeek_DoesNotDrainStaleBranchTail()
    {
        const float lookaheadMs = 20f;
        const int processSamples = 4096;
        const int seekSamples = 1024;
        int L = LookaheadSamples(lookaheadMs);
        var branchEnd = ExactDuration(processSamples, SampleRate);

        using var input = CreateBuffer(2, processSamples, (_, i) =>
            0.25f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));
        using var limiter = CreateTransparentLimiter(lookaheadMs);
        limiter.AddInput(new BufferReplayNode(input));
        using var clip = new ClipNode { Start = MediaTime.Zero, Duration = branchEnd };
        clip.AddInput(limiter);

        using var mixer = new MixerNode();
        mixer.AddInput(clip);
        mixer.SetBranchEndTime(clip, branchEnd);

        using var processed = mixer.Process(Exact(MediaTime.Zero, processSamples, SampleRate));
        var seekStart = branchEnd + MediaTime.FromSeconds(0.001);
        using var seekOutput = mixer.Process(Exact(seekStart, seekSamples, SampleRate));
        using var nextOutput = mixer.Process(
            Exact(seekStart + ExactDuration(seekSamples, SampleRate), seekSamples, SampleRate));

        Assert.Multiple(() =>
        {
            Assert.That(seekOutput.GetChannelData(0)[..L].ToArray(), Has.All.EqualTo(0f),
                "A discontinuous process must clear branch drain state instead of emitting a cached tail at the seek destination.");
            Assert.That(nextOutput.GetChannelData(0)[..L].ToArray(), Has.All.EqualTo(0f),
                "An ended branch must remain unprocessed after a seek instead of rearming its stale cached tail on the next block.");
        });
    }

    [Test]
    public void MixerNode_Flush_SkipsBranchThatEndedBeforeTheTerminalSlice()
    {
        const float lookaheadMs = 5f;
        const int sampleCount = 1024;
        int L = LookaheadSamples(lookaheadMs);
        var groupEnd = MediaTime.FromSeconds((double)sampleCount / SampleRate);
        var earlyEnd = MediaTime.FromSeconds((double)(sampleCount / 2) / SampleRate);

        using var inputA = CreateBuffer(2, sampleCount, (_, i) => 0.25f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));
        using var limiterA = CreateTransparentLimiter(lookaheadMs);
        limiterA.AddInput(new BufferReplayNode(inputA));
        using var limiterB = CreateTransparentLimiter(lookaheadMs);
        using var bufferB = CreateConstantBuffer(0f, sampleCount);
        limiterB.AddInput(new BufferReplayNode(bufferB));

        using var mixer = new MixerNode();
        mixer.AddInput(limiterA);
        mixer.AddInput(limiterB);
        mixer.SetBranchEndTime(limiterA, earlyEnd);
        mixer.SetBranchEndTime(limiterB, groupEnd);

        using var processed = mixer.Process(Context(MediaTime.Zero, sampleCount));
        using var tail = mixer.Flush(Context(groupEnd, sampleCount));

        var tailData = tail.GetChannelData(0);
        for (int k = 0; k < L; k++)
        {
            Assert.That(tailData[k], Is.EqualTo(0f).Within(1e-6f),
                $"Branch A ended before the terminal slice; its stale tail must not be mixed into the group pad (sample {k}).");
        }
    }

    [Test]
    public void MixerNode_Flush_KeepsPartiallyDrainedBranchLive()
    {
        const float lookaheadMs = 20f;
        const int sampleCount = 4096;
        int L = LookaheadSamples(lookaheadMs);
        var groupEnd = ExactDuration(sampleCount, SampleRate);
        var branchEnd = groupEnd - MediaTime.FromSeconds(0.005);

        using var input = CreateBuffer(2, sampleCount, (_, i) =>
            0.25f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));
        using var limiter = CreateTransparentLimiter(lookaheadMs);
        limiter.AddInput(new BufferReplayNode(input));

        using var mixer = new MixerNode();
        mixer.AddInput(limiter);
        mixer.SetBranchEndTime(limiter, branchEnd);

        using var processed = mixer.Process(Exact(MediaTime.Zero, sampleCount, SampleRate));
        using var tail = mixer.Flush(Exact(groupEnd, sampleCount, SampleRate));

        Assert.That(HasNonZero(tail.GetChannelData(0)[..L]), Is.True,
            "A branch whose retained latency extends past the group boundary must remain live during flush.");
    }

    // At 44.1 kHz the remaining tail must be counted in exact samples, without timestamp re-rounding.
    [TestCase(SampleRate, 960, 720, 480, TestName = "MixerNode_Process_LimitsPartialFinalBranchFlushToRemainingTail")]
    [TestCase(44100, 882, 221, 662, TestName = "MixerNode_Process_TracksRemainingTailInSamplesAtNonIntegerRate")]
    public void MixerNode_Process_LimitsPartialFinalBranchFlushToRemainingTail(
        int sampleRate, int latencySamples, int firstDrainSamples, int finalBlockSamples)
    {
        const int processSamples = 4096;
        var branchEnd = ExactDuration(processSamples, sampleRate);

        using var branch = new RecordingLatencyNode(latencySamples);
        using var mixer = new MixerNode();
        mixer.AddInput(branch);
        mixer.SetBranchEndTime(branch, branchEnd);

        using var processed = mixer.Process(Exact(MediaTime.Zero, processSamples, sampleRate));
        using var firstDrain = mixer.Process(Exact(branchEnd, firstDrainSamples, sampleRate));
        using var finalDrain = mixer.Process(
            Exact(branchEnd + ExactDuration(firstDrainSamples, sampleRate), finalBlockSamples, sampleRate));

        Assert.Multiple(() =>
        {
            Assert.That(branch.LastFlushSampleCount, Is.EqualTo(latencySamples - firstDrainSamples),
                "The final branch block must flush only the tail that remains after the prior drain.");
            Assert.That(finalDrain.SampleCount, Is.EqualTo(finalBlockSamples),
                "Mixer output must remain padded to the requested block length after a shortened branch flush.");
        });
    }

    [Test]
    public void MixerNode_Process_BoundsUnknownBranchDrainToOneAttempt()
    {
        const int processSamples = 4096;
        const int drainSamples = 256;
        var branchEnd = ExactDuration(processSamples, SampleRate);

        using var branch = new RecordingLatencyNode(int.MaxValue);
        using var mixer = new MixerNode();
        mixer.AddInput(branch);
        mixer.SetBranchEndTime(branch, branchEnd);

        using var processed = mixer.Process(Exact(MediaTime.Zero, processSamples, SampleRate));
        using var firstDrain = mixer.Process(Exact(branchEnd, drainSamples, SampleRate));
        using var secondDrain = mixer.Process(
            Exact(branchEnd + ExactDuration(drainSamples, SampleRate), drainSamples, SampleRate));

        Assert.Multiple(() =>
        {
            Assert.That(branch.FlushCount, Is.EqualTo(1),
                "An unknown-latency branch must receive only one bounded follow-up drain attempt.");
            Assert.That(secondDrain.GetChannelData(0).ToArray(), Has.All.EqualTo(0f),
                "The mixer must stop feeding zero blocks through an unknown branch after its bounded attempt.");
        });
    }

    [Test]
    public void MixerNode_Process_AfterSeek_RearmsUnknownBranchDrain()
    {
        const int processSamples = 4096;
        const int drainSamples = 256;
        var branchEnd = ExactDuration(processSamples, SampleRate);

        using var branch = new RecordingLatencyNode(int.MaxValue);
        using var mixer = new MixerNode();
        mixer.AddInput(branch);
        mixer.SetBranchEndTime(branch, branchEnd);

        using var processed = mixer.Process(Exact(MediaTime.Zero, processSamples, SampleRate));
        using var firstDrain = mixer.Process(Exact(branchEnd, drainSamples, SampleRate));

        var replayStart = ExactDuration(processSamples / 2, SampleRate);
        using var replay = mixer.Process(Exact(replayStart, processSamples / 2, SampleRate));
        using var secondDrain = mixer.Process(Exact(branchEnd, drainSamples, SampleRate));

        Assert.That(branch.FlushCount, Is.EqualTo(2),
            "A discontinuous replay must clear the prior unknown-drain attempt so the new tail can be flushed.");
    }

    [Test]
    public void MixerNode_GetDrainLatencySamples_IgnoresEndedBranchNotProcessedAfterSeek()
    {
        const int processSamples = 1024;
        const int replaySamples = 64;
        const int branchLatency = 240;
        var branchEnd = ExactDuration(processSamples, SampleRate);

        using var branch = new RecordingLatencyNode(branchLatency);
        using var mixer = new MixerNode();
        mixer.AddInput(branch);
        mixer.SetBranchEndTime(branch, branchEnd);

        using var processed = mixer.Process(Exact(MediaTime.Zero, processSamples, SampleRate));
        using var replay = mixer.Process(
            Exact(branchEnd + ExactDuration(replaySamples, SampleRate), replaySamples, SampleRate));

        Assert.That(mixer.GetDrainLatencySamples(SampleRate), Is.EqualTo(0),
            "A branch that ended before a discontinuous replay and was not processed in that run must not keep its old latency alive.");
    }

    [Test]
    public void MixerNode_GetDrainLatencySamples_IncludesCompensationAfterSlowerBranchEnds()
    {
        const int sampleCount = 1024;
        const int activeLatencySamples = 120;
        const int slowLatencySamples = 240;
        var groupEnd = ExactDuration(sampleCount, SampleRate);
        var earlyEnd = ExactDuration(sampleCount / 2, SampleRate);

        using var earlyBranch = new RecordingLatencyNode(slowLatencySamples);
        using var activeBranch = new RecordingLatencyNode(activeLatencySamples);
        using var mixer = new MixerNode();
        mixer.AddInput(earlyBranch);
        mixer.AddInput(activeBranch);
        mixer.SetBranchEndTime(earlyBranch, earlyEnd);
        mixer.SetBranchEndTime(activeBranch, groupEnd);

        using var processed = mixer.Process(Exact(MediaTime.Zero, sampleCount, SampleRate));

        Assert.That(mixer.GetDrainLatencySamples(SampleRate), Is.EqualTo(slowLatencySamples),
            "The active branch retains its own tail and the compensation delay after the slower branch ends.");
    }

    [Test]
    public void MixerNode_GetDrainLatencySamples_ReportsOnlyPartialTailAfterProcess()
    {
        const int processSamples = 1024;
        const int branchEndSamples = 900;
        const int branchLatency = 240;
        var branchEnd = ExactDuration(branchEndSamples, SampleRate);
        var processEnd = ExactDuration(processSamples, SampleRate);
        var tailEnd = branchEnd + MediaTime.FromSamples(branchLatency, SampleRate);
        int expectedRemaining = AudioProcessContext.GetSampleCount(
            new TimeRange(processEnd, tailEnd - processEnd),
            SampleRate);

        using var branch = new RecordingLatencyNode(branchLatency);
        using var mixer = new MixerNode();
        mixer.AddInput(branch);
        mixer.SetBranchEndTime(branch, branchEnd);

        using var processed = mixer.Process(Exact(MediaTime.Zero, processSamples, SampleRate));

        Assert.That(mixer.GetDrainLatencySamples(SampleRate), Is.EqualTo(expectedRemaining),
            "A branch that ends inside the last process block must report only the tail after that block.");
    }

    [Test]
    public void MixerNode_GetDrainLatencySamples_CeilsFractionalRemainingTail()
    {
        const int sampleRate = 44100;
        const int branchLatency = 240;
        MediaTime processedEnd = ExactDuration(1, sampleRate);
        MediaTime branchEnd = processedEnd - MediaTime.FromTimeSpan(TimeSpan.FromTicks(114));

        using var branch = new RecordingLatencyNode(branchLatency);
        using var mixer = new MixerNode();
        mixer.AddInput(branch);
        mixer.SetBranchEndTime(branch, branchEnd);

        using var processed = mixer.Process(Exact(MediaTime.Zero, 1, sampleRate));

        Assert.That(mixer.GetDrainLatencySamples(sampleRate), Is.EqualTo(branchLatency),
            "A fractional remaining tail still occupies the final sample and must use ceiling coverage.");
    }

    [Test]
    public void MixerNode_ClearBranchEndTime_RearmsUnknownDrainState()
    {
        const int processSamples = 4096;
        const int drainSamples = 256;
        var branchEnd = ExactDuration(processSamples, SampleRate);

        using var branch = new RecordingLatencyNode(int.MaxValue);
        using var mixer = new MixerNode();
        mixer.AddInput(branch);
        mixer.SetBranchEndTime(branch, branchEnd);

        using var processed = mixer.Process(Exact(MediaTime.Zero, processSamples, SampleRate));
        using var drain = mixer.Process(Exact(branchEnd, drainSamples, SampleRate));
        Assert.That(mixer.ClearBranchEndTime(branch), Is.True);

        using var live = mixer.Process(
            Exact(branchEnd + ExactDuration(drainSamples, SampleRate), drainSamples, SampleRate));

        Assert.That(mixer.GetDrainLatencySamples(SampleRate), Is.EqualTo(int.MaxValue),
            "Clearing a branch end must make an unknown-latency branch visible to enclosing drain reports again.");
    }

    [Test]
    public void MixerNode_RemoveInput_KeepsBranchEndTimeAligned()
    {
        const float lookaheadMs = 5f;
        const int sampleCount = 1024;
        int L = LookaheadSamples(lookaheadMs);
        var groupEnd = MediaTime.FromSeconds((double)sampleCount / SampleRate);
        var earlyEnd = MediaTime.FromSeconds((double)(sampleCount / 2) / SampleRate);

        using var inputA = CreateConstantBuffer(0f, sampleCount);
        using var limiterA = CreateTransparentLimiter(lookaheadMs);
        limiterA.AddInput(new BufferReplayNode(inputA));
        using var inputB = CreateBuffer(2, sampleCount, (_, i) =>
            0.25f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));
        using var limiterB = CreateTransparentLimiter(lookaheadMs);
        limiterB.AddInput(new BufferReplayNode(inputB));

        using var mixer = new MixerNode();
        mixer.AddInput(limiterA);
        mixer.AddInput(limiterB);
        mixer.SetBranchEndTime(limiterA, earlyEnd);
        mixer.SetBranchEndTime(limiterB, groupEnd);

        using var processed = mixer.Process(Context(MediaTime.Zero, sampleCount));
        mixer.RemoveInput(limiterA);
        using var tail = mixer.Flush(Context(groupEnd, sampleCount));

        Assert.That(tail.GetChannelData(0)[..L].ToArray(), Has.Some.Not.EqualTo(0f),
            "Removing branch A must move branch B's end time with it so B remains live during flush.");
    }

    [Test]
    public void MixerNode_ClearInputs_DropsStaleBranchEndTimes()
    {
        const float lookaheadMs = 5f;
        const int sampleCount = 1024;
        int L = LookaheadSamples(lookaheadMs);
        var groupEnd = MediaTime.FromSeconds((double)sampleCount / SampleRate);
        var earlyEnd = MediaTime.FromSeconds((double)(sampleCount / 2) / SampleRate);

        using var staleInput = CreateConstantBuffer(0f, sampleCount);
        using var staleLimiter = CreateTransparentLimiter(lookaheadMs);
        staleLimiter.AddInput(new BufferReplayNode(staleInput));

        using var liveInput = CreateBuffer(2, sampleCount, (_, i) =>
            0.25f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));
        using var liveLimiter = CreateTransparentLimiter(lookaheadMs);
        liveLimiter.AddInput(new BufferReplayNode(liveInput));

        using var mixer = new MixerNode();
        mixer.AddInput(staleLimiter);
        mixer.SetBranchEndTime(staleLimiter, earlyEnd);
        mixer.ClearInputs();
        mixer.AddInput(liveLimiter);

        using var processed = mixer.Process(Context(MediaTime.Zero, sampleCount));
        using var tail = mixer.Flush(Context(groupEnd, sampleCount));

        Assert.That(tail.GetChannelData(0)[..L].ToArray(), Has.Some.Not.EqualTo(0f),
            "A branch added after ClearInputs must not inherit liveness metadata from the old topology.");
    }

    [Test]
    public void MixerNode_AddInput_WithoutBranchEndTime_RemainsLive()
    {
        const float lookaheadMs = 5f;
        const int sampleCount = 1024;
        int L = LookaheadSamples(lookaheadMs);
        var groupEnd = MediaTime.FromSeconds((double)sampleCount / SampleRate);

        using var staleInput = CreateConstantBuffer(0f, sampleCount);
        using var staleLimiter = CreateTransparentLimiter(lookaheadMs);
        staleLimiter.AddInput(new BufferReplayNode(staleInput));

        using var liveInput = CreateBuffer(2, sampleCount, (_, i) =>
            0.25f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));
        using var liveLimiter = CreateTransparentLimiter(lookaheadMs);
        liveLimiter.AddInput(new BufferReplayNode(liveInput));

        using var mixer = new MixerNode();
        mixer.AddInput(staleLimiter);
        mixer.SetBranchEndTime(staleLimiter, MediaTime.Zero);
        mixer.AddInput(liveLimiter);

        using var processed = mixer.Process(Context(MediaTime.Zero, sampleCount));
        using var tail = mixer.Flush(Context(groupEnd, sampleCount));

        Assert.That(tail.GetChannelData(0)[..L].ToArray(), Has.Some.Not.EqualTo(0f),
            "A dynamically added branch without an end time must remain live during flush.");
    }

    [Test]
    public void MixerNode_ClearBranchEndTime_MakesBranchLiveAgain()
    {
        const float lookaheadMs = 5f;
        const int sampleCount = 1024;
        int L = LookaheadSamples(lookaheadMs);
        var groupEnd = MediaTime.FromSeconds((double)sampleCount / SampleRate);

        using var input = CreateBuffer(2, sampleCount, (_, i) =>
            0.25f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));
        using var limiter = CreateTransparentLimiter(lookaheadMs);
        limiter.AddInput(new BufferReplayNode(input));

        using var mixer = new MixerNode();
        mixer.AddInput(limiter);
        mixer.SetBranchEndTime(limiter, MediaTime.Zero);

        Assert.That(mixer.ClearBranchEndTime(limiter), Is.True);

        using var processed = mixer.Process(Context(MediaTime.Zero, sampleCount));
        using var tail = mixer.Flush(Context(groupEnd, sampleCount));

        Assert.That(tail.GetChannelData(0)[..L].ToArray(), Has.Some.Not.EqualTo(0f),
            "Clearing a branch end time must return the connected branch to the live state.");
    }

    [Test]
    public void MixerNode_ClearInputs_WhenEmpty_DropsStaleGains()
    {
        const int sampleCount = 64;

        using var input = CreateConstantBuffer(0.25f, sampleCount);
        using var inputNode = new BufferReplayNode(input);
        using var mixer = new MixerNode { Gains = [0f] };

        mixer.ClearInputs();
        mixer.AddInput(inputNode);

        using var processed = mixer.Process(Context(MediaTime.Zero, sampleCount));

        Assert.That(processed.GetChannelData(0)[0], Is.EqualTo(0.25f).Within(1e-6f),
            "ClearInputs must clear connection metadata even when the mixer is already empty.");
    }

    [Test]
    public void MixerNode_SetBranchEndTime_RejectsDisconnectedInput()
    {
        using var buffer = CreateConstantBuffer(0f, 64);
        using var input = new BufferReplayNode(buffer);
        using var mixer = new MixerNode();

        Assert.That(
            () => mixer.SetBranchEndTime(input, MediaTime.Zero),
            Throws.ArgumentException.With.Property(nameof(ArgumentException.ParamName)).EqualTo("input"));
    }

    [Test]
    public void AudioContext_Topology_UsesReferenceIdentityForValueEqualNodes()
    {
        using var first = new ValueEqualAudioNode();
        using var second = new ValueEqualAudioNode();
        using var mixer = new MixerNode();
        using var context = new AudioContext(SampleRate, 2);

        context.AddNode(first);
        context.AddNode(second);
        context.Connect(first, mixer);
        context.Connect(second, mixer);

        Assert.That(context.Nodes, Has.Count.EqualTo(3));
        Assert.That(mixer.Inputs, Has.Count.EqualTo(2));
        Assert.That(mixer.Inputs[0], Is.SameAs(first));
        Assert.That(mixer.Inputs[1], Is.SameAs(second));

        context.RemoveNode(second);

        Assert.That(context.Nodes, Has.Count.EqualTo(2));
        Assert.That(mixer.Inputs, Has.Count.EqualTo(1));
        Assert.That(mixer.Inputs[0], Is.SameAs(first));
    }

    [Test]
    public void MixerNode_Dispose_ReleasesBranchEndMetadata()
    {
        (MixerNode mixer, WeakReference inputReference) = CreateDisposedMixerWithBranchEndMetadata();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.That(inputReference.IsAlive, Is.False);
        GC.KeepAlive(mixer);
    }

    [Test]
    public void MixerNode_AllDeadFlush_PreservesProcessedChannelLayout()
    {
        const float lookaheadMs = 5f;
        const int sampleCount = 1024;
        int L = LookaheadSamples(lookaheadMs);
        var groupEnd = MediaTime.FromSeconds((double)sampleCount / SampleRate);

        using var input = CreateBuffer(1, sampleCount, (_, i) =>
            0.25f * MathF.Sin(2f * MathF.PI * 440f * i / SampleRate));
        using var inputNode = new BufferReplayNode(input);
        using var mixer = new MixerNode();
        mixer.AddInput(inputNode);
        mixer.SetBranchEndTime(inputNode, MediaTime.Zero);

        using var limiter = CreateTransparentLimiter(lookaheadMs);
        limiter.AddInput(mixer);

        using var processed = limiter.Process(Context(MediaTime.Zero, sampleCount));
        using var tail = limiter.Flush(Context(groupEnd, sampleCount));

        Assert.That(processed.ChannelCount, Is.EqualTo(1));
        Assert.That(tail.ChannelCount, Is.EqualTo(1),
            "An all-dead mixer flush must keep the mono layout seen by the downstream limiter.");
        Assert.That(tail.GetChannelData(0)[..L].ToArray(), Has.Some.Not.EqualTo(0f),
            "Preserving the layout must keep the downstream limiter from resetting and dropping its tail.");
    }

    [Test]
    public void NestedClipNode_Flush_RemapsToClipLocalTime_RecoversTail()
    {
        const float lookaheadMs = 5f;
        int L = LookaheadSamples(lookaheadMs);
        const int clipSamples = 4096;
        var clipDuration = MediaTime.FromSeconds((double)clipSamples / SampleRate);

        var source = new AbsoluteSineNode(SampleRate);
        using var limiter = CreateTransparentLimiter(lookaheadMs);
        limiter.AddInput(source);

        using var clip = new ClipNode { Start = MediaTime.Zero, Duration = clipDuration };
        clip.AddInput(limiter);

        using var processed = clip.Process(Context(MediaTime.Zero, clipSamples));

        using var tail = clip.Flush(Context(MediaTime.FromSeconds(123.0), L));

        Assert.That(HasNonZero(tail.GetChannelData(0)[..L]), Is.True,
            "A nested ClipNode flushed in a parent's time domain must remap to clip-local time so the "
            + "cached limiter stays contiguous and drains its held tail instead of resetting to silence.");
    }

    [Test]
    public void ShiftNode_Flush_RemapsToUpstreamTime_RecoversTail()
    {
        const float lookaheadMs = 5f;
        int L = LookaheadSamples(lookaheadMs);
        const int clipSamples = 4096;
        var clipDuration = MediaTime.FromSeconds((double)clipSamples / SampleRate);

        var source = new AbsoluteSineNode(SampleRate);
        using var limiter = CreateTransparentLimiter(lookaheadMs);
        limiter.AddInput(source);

        using var shift = new ShiftNode { Shift = MediaTime.FromSeconds(1) };
        shift.AddInput(limiter);
        using var clip = new ClipNode { Start = MediaTime.Zero, Duration = clipDuration };
        clip.AddInput(shift);

        using var processed = clip.Process(Context(MediaTime.Zero, clipSamples));
        using var tail = clip.Flush(Context(MediaTime.FromSeconds(123.0), L));

        Assert.That(tail.GetChannelData(0)[..L].ToArray(), Has.Some.Not.EqualTo(0f),
            "A shifted latency chain must preserve upstream continuity during flush.");
    }

    [Test]
    public void NestedClipNode_Flush_DrainsFromLastProcessedLocalTime_WhenParentTrimsTheClip()
    {
        const float lookaheadMs = 5f;
        int L = LookaheadSamples(lookaheadMs);
        const int clipSamples = 8192;
        const int processedSamples = 4096;

        var clipDuration = MediaTime.FromSeconds((double)clipSamples / SampleRate);
        var source = new AbsoluteSineNode(SampleRate);
        using var limiter = CreateTransparentLimiter(lookaheadMs);
        limiter.AddInput(source);

        using var clip = new ClipNode { Start = MediaTime.Zero, Duration = clipDuration };
        clip.AddInput(limiter);

        using var processed = clip.Process(Context(MediaTime.Zero, processedSamples));

        using var tail = clip.Flush(Context(MediaTime.FromSeconds(99.0), L));

        Assert.That(HasNonZero(tail.GetChannelData(0)[..L]), Is.True,
            "A clip trimmed by its parent must flush from its last processed local time so the cached "
            + "limiter stays contiguous and drains the tail held at the trim boundary, not at Duration.");
    }

    [Test]
    public void NestedClipNode_Flush_ContinuesAfterPartialTailAppend()
    {
        const float lookaheadMs = 5f;
        int L = LookaheadSamples(lookaheadMs);
        int pad = L / 2;
        const int clipSamples = 4096;
        var clipDuration = MediaTime.FromSeconds((double)clipSamples / SampleRate);

        var source = new AbsoluteSineNode(SampleRate);
        using var limiter = CreateTransparentLimiter(lookaheadMs);
        limiter.AddInput(source);

        using var clip = new ClipNode { Start = MediaTime.Zero, Duration = clipDuration };
        clip.AddInput(limiter);

        using var processed = clip.Process(Context(MediaTime.Zero, clipSamples + pad));

        using var tail = clip.Flush(Context(MediaTime.FromSeconds(77.0), L));

        Assert.That(HasNonZero(tail.GetChannelData(0)[..(L - pad)]), Is.True,
            "After a partial tail append, the parent flush must continue from the advanced drain position "
            + "so the remaining held samples are recovered, not dropped by a backward-discontinuity reset.");
    }

    [Test]
    public void NestedClipNode_PartialTailAppend_At44100Hz_DoesNotSkipASample()
    {
        const int sampleRate = 44100;
        const int clipSamples = 4096;
        const int pad = 3087;
        const int latency = 4096;
        var clipDuration = ExactDuration(clipSamples, sampleRate);

        using var input = new RecordingLatencyNode(latency);
        using var clip = new ClipNode { Start = MediaTime.Zero, Duration = clipDuration };
        clip.AddInput(input);

        using var processed = clip.Process(Exact(MediaTime.Zero, clipSamples + pad, sampleRate));

        Assert.That(input.LastFlushSampleCount, Is.EqualTo(pad),
            "The partial drain must request exactly 3087 samples; a rounded-up 3088th sample would be "
            + "discarded while advancing a stateful input and shift the later flush by one.");
    }

    [Test]
    public void Flush_FanInWithoutOverride_Throws()
    {
        using var node = new GainNode { Gain = Property.CreateAnimatable(100f) };
        using var a = CreateConstantBuffer(0.1f, 16);
        using var b = CreateConstantBuffer(0.1f, 16);
        node.AddInput(new BufferReplayNode(a));
        node.AddInput(new BufferReplayNode(b));

        Assert.Throws<InvalidOperationException>(() => node.Flush(Context(MediaTime.Zero, 16)));
    }

    [Test]
    public void LimiterNode_AnimatedLookahead_ReportsWorstCaseLatency()
    {
        var animation = new KeyFrameAnimation<float>
        {
            KeyFrames =
            {
                new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 0f }, Easing = { Value = new LinearEasing() } },
                new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 20f }, Easing = { Value = new LinearEasing() } },
            },
        };
        var lookahead = Property.CreateAnimatable(0f);
        lookahead.SetKeyFrameAnimation(animation);

        using var node = new LimiterNode
        {
            Threshold = Property.CreateAnimatable(LimiterParameters.MaxThresholdDb),
            Release = Property.CreateAnimatable(LimiterParameters.DefaultReleaseMs),
            Lookahead = lookahead,
            MakeupGain = Property.CreateAnimatable(0f),
        };

        Assert.That(node.GetLatencySamples(SampleRate),
            Is.EqualTo(LookaheadSamples(LimiterParameters.MaxLookaheadMs)),
