using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Composition;
using Beutl.Graphics;
using Beutl.Graphics.AudioVisualizers;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.UnitTests.Engine.Audio;
using Beutl.UnitTests.Engine.Graphics.Backend;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.Engine.Graphics.Rendering.Golden;

namespace Beutl.UnitTests.Engine.Graphics;

[NonParallelizable]
public class AudioVisualizerDrawableTests
{
    // One registry for the whole fixture: a resource that sees a different registry opens its media again.
    private static readonly DecoderRegistry s_decoders = TestMediaHelper.CreateRegistry();
    private readonly DecoderRegistry _decoders = s_decoders;

    [TestCase(false)]
    [TestCase(true)]
    public void WaveformStrokeAndDots_KeepPixelsOutsideTheSignalRectangle(bool dots)
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var drawable = CreateWaveform();
            drawable.Shape.Value = dots
                ? new DotsWaveformShape { DotRadius = { Value = 20 } }
                : new LineWaveformShape { Thickness = { Value = 40 } };
            drawable.Gain.Value = 100;
            AttachSyntheticSource(drawable);
            using Drawable.Resource resource = drawable.ToResource(new CompositionContext(MediaTime.FromSeconds(0.5)) { Decoders = _decoders });
            using Bitmap bitmap = GoldenImageHarness.RenderAtScale(resource, new PixelSize(400, 200), 1);
            bool hasOutset = false;
            for (int y = 40; y < 60; y++)
                for (int x = 40; x < 360; x++)
                    hasOutset |= bitmap.SKBitmap.GetPixel(x, y).Alpha != 0;
            Assert.That(hasOutset, Is.True, "Caps/dots must survive above the nominal 80-pixel-high signal rectangle.");
        });
    }

    [Test]
    public void Spectrum_ReplayingOneResourceDoesNotAdvancePeakRelease()
    {
        VulkanTestEnvironment.EnsureAvailable();
        VulkanTestEnvironment.InvokeOnRenderThread(() =>
        {
            var drawable = CreateSpectrum();
            AttachSyntheticSource(drawable);
            using var resource = (AudioSpectrumDrawable.Resource)drawable.ToResource(new CompositionContext(MediaTime.FromSeconds(0.5)) { Decoders = _decoders });
            Assert.That(resource.CachedSampleLength, Is.GreaterThan(0));
            typeof(AudioSpectrumDrawable.Resource).GetField("_smoothedMagnitudes",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .SetValue(resource, Enumerable.Repeat(100f, 2048).ToArray());
            using Bitmap first = GoldenImageHarness.RenderAtScale(resource, new PixelSize(320, 80), 1);
            using Bitmap second = GoldenImageHarness.RenderAtScale(resource, new PixelSize(320, 80), 1);
            Assert.That(second.GetPixelSpan<ushort>().ToArray(), Is.EqualTo(first.GetPixelSpan<ushort>().ToArray()));
        });
    }

    // The bars at a time are the same however the frame is reached: played up to it at the scene's frame rate, drawn on
    // their own as render_still does, played with frames dropped, or reached backwards as a reversed clip plays (#4207).
    // A tone that stops leaves the bars falling for a while, which is where they depended on the frames drawn before.
    [TestCase(85f)]
    [TestCase(95f)]
    public void Spectrum_BarsAtATimeDoNotDependOnHowTheFrameIsReached(float smoothing)
    {
        const int Rate = 44100;
        // Six frames after the tone stops at 0.5 s.
        const long Target = 21;
        var frameRate = new Rational(30, 1);
        MediaTime At(long frame) => MediaTime.FromFrames(frame, frameRate);
        static (float, float) ToneThenSilence(int i)
        {
            float value = i < Rate / 2 ? 0.5f * MathF.Sin(2 * MathF.PI * 1000 * i / Rate) : 0f;
            return (value, value);
        }

        AudioTestWaves.WithTemporaryWave(Rate, Rate * 2, ToneThenSilence, source =>
        {
            AudioSpectrumDrawable.Resource Reach(params MediaTime[] times)
            {
                var drawable = CreateSpectrum();
                drawable.Smoothing.Value = smoothing;
                drawable.Source.Value = new SourceSound
                {
                    Source = { Value = source },
                    TimeRange = { Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(2)) },
                };
                var resource = (AudioSpectrumDrawable.Resource)drawable.ToResource(
                    new CompositionContext(times[0]) { Decoders = _decoders, FrameRate = frameRate });
                foreach (MediaTime time in times.Skip(1))
                {
                    bool versionBumped = false;
                    resource.Reconcile(drawable, new CompositionContext(time) { Decoders = _decoders, FrameRate = frameRate }, ref versionBumped);
                }

                return resource;
            }

            using var played = Reach([.. Enumerable.Range(0, (int)Target + 1).Select(f => At(f))]);
            using var still = Reach(At(Target));
            using var dropping = Reach([.. Enumerable.Range(1, 11).Select(f => At(f * 2 - 1))]);
            using var reversed = Reach([.. Enumerable.Range((int)Target, 19).Reverse().Select(f => At(f))]);
            MediaTime between = At(Target) + MediaTime.FromSeconds(0.01);
            using var playedOn = Reach([.. Enumerable.Range(0, (int)Target + 1).Select(f => At(f)), between]);
            using var stillBetween = Reach(between);

            float[] expected = played.Bars.ToArray();
            Assert.That(expected.Max(), Is.GreaterThan(0.2f), "The bars are still falling from the tone.");
            Assert.Multiple(() =>
            {
                Assert.That(still.Bars.ToArray(), Is.EqualTo(expected).Within(0.01f), "drawn on its own");
                Assert.That(dropping.Bars.ToArray(), Is.EqualTo(expected).Within(0.01f), "with every other frame dropped");
                Assert.That(reversed.Bars.ToArray(), Is.EqualTo(expected).Within(0.01f), "reached backwards");
                Assert.That(stillBetween.Bars.ToArray(), Is.EqualTo(playedOn.Bars.ToArray()).Within(0.01f), "between frames");
            });
        });
    }

    // A lower floor or a higher gain shows older peaks, so a hold made with a shorter history is made again from further
    // back when either changes, even at the same time.
    [TestCase(-20f, 4f, -80f, 4f)]
    [TestCase(-80f, 0.01f, -80f, 4f)]
    public void Spectrum_ShowingOlderPeaksMakesTheHoldAgain(
        float floorBefore, float gainBefore, float floorAfter, float gainAfter)
    {
        // Fifty frames after the tone stops, past the history before the change and within the one after it.
        MediaTime target = MediaTime.FromFrames(65, s_spectrumFrameRate);
        AudioTestWaves.WithTemporaryWave(SpectrumRate, SpectrumRate * 3, ToneThen(0f), source =>
        {
            AudioSpectrumDrawable drawable = CreateSpectrum(source, 3);
            drawable.FloorDb.Value = floorBefore;
            drawable.Gain.Value = gainBefore;
            using var resource = ReachSpectrum(drawable, s_spectrumFrameRate, target);
            drawable.FloorDb.Value = floorAfter;
            drawable.Gain.Value = gainAfter;
            ReachAgain(resource, drawable, s_spectrumFrameRate, target);
            using var fresh = ReachSpectrum(drawable, s_spectrumFrameRate, target);

            float[] expected = fresh.Bars.ToArray();
            Assert.That(expected.Max(), Is.GreaterThan(0.05f), "The tone still shows after the change.");
            Assert.That(resource.Bars.ToArray(), Is.EqualTo(expected).Within(0.01f));
        });
    }

    // The bars follow the frame rate, which no property reports, so making them again at another rate at the same time
    // tells the renderer that they changed.
    [Test]
    public void Spectrum_AnotherFrameRateAtTheSameTimeChangesTheBarsAndTheVersion()
    {
        MediaTime target = MediaTime.FromSeconds(0.7);
        AudioTestWaves.WithTemporaryWave(SpectrumRate, SpectrumRate * 2, ToneThen(0f), source =>
        {
            AudioSpectrumDrawable drawable = CreateSpectrum(source, 2);
            using var resource = ReachSpectrum(drawable, new Rational(30, 1), target);
            float[] at30 = resource.Bars.ToArray();
            int version = resource.Version;
            ReachAgain(resource, drawable, new Rational(24, 1), target);
            using var fresh = ReachSpectrum(drawable, new Rational(24, 1), target);

            Assert.Multiple(() =>
            {
                Assert.That(fresh.Bars.ToArray(), Is.Not.EqualTo(at30).Within(0.01f), "The rate changes the bars.");
                Assert.That(resource.Bars.ToArray(), Is.EqualTo(fresh.Bars.ToArray()).Within(0.01f));
                Assert.That(resource.Version, Is.GreaterThan(version));
            });
        });
    }

    // A delay starts again on a window that does not follow the last one, as each frame's window does not, so the frames
    // before a still are composed one window at a time, as playing composes them.
    [Test]
    public void Spectrum_ADelayGivesTheSameBarsDrawnOnItsOwnAsPlayed()
    {
        const int Target = 21;
        AudioTestWaves.WithTemporaryWave(SpectrumRate, SpectrumRate * 2, ToneThen(0f), source =>
        {
            AudioSpectrumDrawable drawable = CreateSpectrum(source, 2);
            ((SourceSound)drawable.Source.Value!).Effect.Value = new DelayEffect();
            using var played = ReachSpectrum(drawable, s_spectrumFrameRate, Frames(0, Target));
            using var still = ReachSpectrum(drawable, s_spectrumFrameRate, MediaTime.FromFrames(Target, s_spectrumFrameRate));

            float[] expected = played.Bars.ToArray();
            Assert.That(expected.Max(), Is.GreaterThan(0.2f), "The bars are still falling from the tone.");
            Assert.That(still.Bars.ToArray(), Is.EqualTo(expected).Within(0.01f));
        });
    }

    // The hold adds each window to what is left of earlier peaks, so a peak older than the frames a hold made again
    // looks back to still lifts a bar near the floor while playing. The history reaches back until that lift is under
    // a hundredth of a bar. The quiet tone after the loud one steps through the floor in 1.5 dB steps.
    [Test]
    public void Spectrum_ABarNearTheFloorAfterAPeakIsTheSameHoweverItIsReached()
    {
        // Sixty frames after the loud tone stops, and a hundred.
        foreach (int target in new[] { 75, 115 })
        {
            for (int step = -8; step <= 8; step++)
            {
                float quiet = 2e-4f * MathF.Pow(10, step * 1.5f / 20);
                AudioTestWaves.WithTemporaryWave(SpectrumRate, SpectrumRate * 4, ToneThen(quiet), source =>
                {
                    AudioSpectrumDrawable drawable = CreateSpectrum(source, 4);
                    using var played = ReachSpectrum(drawable, s_spectrumFrameRate, Frames(0, target));
                    using var still = ReachSpectrum(
                        drawable, s_spectrumFrameRate, MediaTime.FromFrames(target, s_spectrumFrameRate));

                    Assert.That(still.Bars.ToArray(), Is.EqualTo(played.Bars.ToArray()).Within(0.01f),
                        $"frame {target}, quiet tone at {quiet}");
                });
            }
        }
    }

    // A composer carries a delay's line into a range that follows on from the last one it composed. The frames before a
    // time between frames are composed apart from the window drawn, so a window that starts where one of them ended is
    // composed as it is on its own.
    [Test]
    public void Spectrum_ComposingTheFramesBeforeLeavesTheNextWindowAlone()
    {
        MediaTime first = MediaTime.FromSeconds(0.51);
        // This window starts at 0.5 s, where the window of frame 15, composed for the first time, ends.
        MediaTime second = MediaTime.FromSeconds(0.5) + MediaTime.FromSeconds(1024.0 / SpectrumRate);
        AudioTestWaves.WithTemporaryWave(SpectrumRate, SpectrumRate * 2, ToneThen(0f), source =>
        {
            AudioSpectrumDrawable drawable = CreateSpectrum(source, 2);
            drawable.Smoothing.Value = 0;
            ((SourceSound)drawable.Source.Value!).Effect.Value = new DelayEffect
            {
                DelayTime = { Value = 10 },
                Feedback = { Value = 0 },
                DryMix = { Value = 0 },
                WetMix = { Value = 100 },
            };
            using var reached = ReachSpectrum(drawable, s_spectrumFrameRate, first, second);
            using var fresh = ReachSpectrum(drawable, s_spectrumFrameRate, second);

            Assert.That(reached.Bars.ToArray(), Is.EqualTo(fresh.Bars.ToArray()).Within(0.01f));
        });
    }

    // Smoothing 99 at a gain of 1000 would keep a peak showing for minutes, longer than a hold made again looks back.
    // The peak falls faster instead, within that history, so playing on forgets it when a hold made again does.
    [Test]
    public void Spectrum_APeakThatWouldOutlastTheHistoryFallsWithinIt()
    {
        var frameRate = new Rational(10, 1);
        AudioTestWaves.WithTemporaryWave(SpectrumRate, SpectrumRate * 32, ToneThen(0f), source =>
        {
            AudioSpectrumDrawable drawable = CreateSpectrum(source, 32);
            drawable.Smoothing.Value = 99;
            drawable.Gain.Value = 1000;
            // Ten seconds after the tone, and past the thirty seconds a hold made again looks back.
            foreach (int target in new[] { 100, 315 })
            {
                using var played = ReachSpectrum(drawable, frameRate,
                    [.. Enumerable.Range(0, target + 1).Select(f => MediaTime.FromFrames(f, frameRate))]);
                using var still = ReachSpectrum(drawable, frameRate, MediaTime.FromFrames(target, frameRate));

                float[] expected = played.Bars.ToArray();
                if (target == 100)
                    Assert.That(expected.Max(), Is.GreaterThan(0.2f), "The peak still shows ten seconds on.");
                Assert.That(still.Bars.ToArray(), Is.EqualTo(expected).Within(0.01f), $"frame {target}");
            }
        });
    }

    // A peak that would outlast the history falls at a rate the gain and the floor set, so changing either at the same
    // time makes the hold again, though it looks back no further than before.
    [TestCase(1f, -80f, 4f, -80f)]
    [TestCase(1f, -80f, 1f, -60f)]
    public void Spectrum_AGainOrAFloorThatChangesTheFallMakesTheHoldAgain(
        float gainBefore, float floorBefore, float gainAfter, float floorAfter)
    {
        var frameRate = new Rational(10, 1);
        // Nine and a half seconds after the tone stops. Both settings would hold its peak longer than thirty seconds.
        MediaTime target = MediaTime.FromFrames(100, frameRate);
        AudioTestWaves.WithTemporaryWave(SpectrumRate, SpectrumRate * 11, ToneThen(0f), source =>
        {
            AudioSpectrumDrawable drawable = CreateSpectrum(source, 11);
            drawable.Smoothing.Value = 99;
            drawable.Gain.Value = gainBefore;
            drawable.FloorDb.Value = floorBefore;
            using var resource = ReachSpectrum(drawable, frameRate, target);
            drawable.Gain.Value = gainAfter;
            drawable.FloorDb.Value = floorAfter;
            ReachAgain(resource, drawable, frameRate, target);
            using var fresh = ReachSpectrum(drawable, frameRate, target);

            float[] expected = fresh.Bars.ToArray();
            Assert.That(expected.Max(), Is.GreaterThan(0.2f), "The peak still shows after the change.");
            Assert.That(resource.Bars.ToArray(), Is.EqualTo(expected).Within(0.01f));
        });
    }

    private const int SpectrumRate = 44100;
    private static readonly Rational s_spectrumFrameRate = new(30, 1);

    // A 1 kHz tone at 0.5 for the first half second, then the same tone at the given level.
    private static Func<int, (float, float)> ToneThen(float level) => i =>
    {
        float value = (i < SpectrumRate / 2 ? 0.5f : level) * MathF.Sin(2 * MathF.PI * 1000 * i / SpectrumRate);
        return (value, value);
    };

    private static MediaTime[] Frames(int first, int last)
        => [.. Enumerable.Range(first, last - first + 1).Select(f => MediaTime.FromFrames(f, s_spectrumFrameRate))];

    private static AudioSpectrumDrawable CreateSpectrum(SoundSource source, int seconds)
    {
        AudioSpectrumDrawable drawable = CreateSpectrum();
        drawable.Source.Value = new SourceSound
        {
            Source = { Value = source },
            TimeRange = { Value = new TimeRange(MediaTime.Zero, MediaTime.FromSeconds(seconds)) },
        };
        return drawable;
    }

    private static AudioSpectrumDrawable.Resource ReachSpectrum(
        AudioSpectrumDrawable drawable, Rational frameRate, params MediaTime[] times)
    {
