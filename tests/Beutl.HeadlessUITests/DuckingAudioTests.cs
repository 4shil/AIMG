using System.Reactive.Subjects;
using Avalonia.Headless.NUnit;
using Beutl.Audio;
using Beutl.Audio.Effects;
using Beutl.Editor.Services;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.Media.Wave;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using NAudio.Wave;
using AudioBuffer = Beutl.Audio.AudioBuffer;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class DuckingAudioTests
{
    private const int SampleRate = 48000;
    private const int DurationMs = 1200;
    private const int MusicStartMs = 80;
    private const float MusicLevel = 0.5f;
    private const float ReductionDb = 12f;
    private const int AttackMs = 40;
    private const int ReleaseMs = 100;
    private static readonly float s_duckedLevel = MusicLevel * MathF.Pow(10, -ReductionDb / 20);

    [AvaloniaTest]
    public void Both_source_layers_reach_the_reduction_and_recover_within_the_configured_times()
    {
        using var fixture = new WaveScene();
        fixture.FirstVoice.FindRequiredHierarchicalParent<Element>().Length.Value = Time(440);
        fixture.SecondVoice.FindRequiredHierarchicalParent<Element>().Length.Value = Time(960);
        var (music, voice) = RenderPreview(fixture.Scene);

        Assert.Multiple(() =>
        {
            Assert.That(music[Frames(209)], Is.EqualTo(MusicLevel));
            Assert.That(music[Frames(230)], Is.InRange(s_duckedLevel + 0.01f, MusicLevel - 0.01f));
            Assert.That(music[Frames(210 + AttackMs)], Is.EqualTo(s_duckedLevel).Within(1e-6f));
            Assert.That(music[Frames(490)], Is.InRange(s_duckedLevel + 0.01f, MusicLevel - 0.01f));
            Assert.That(music[Frames(440 + ReleaseMs)], Is.EqualTo(MusicLevel));
            Assert.That(music[Frames(710 + AttackMs)], Is.EqualTo(s_duckedLevel).Within(1e-6f));
            Assert.That(music[Frames(960 + ReleaseMs)], Is.EqualTo(MusicLevel));
            Assert.That(voice[Frames(210)], Is.EqualTo(0.40f));
            Assert.That(voice[Frames(710)], Is.EqualTo(0.35f));
        });
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Muted_or_solo_excluded_sources_are_silent_and_do_not_trigger(bool solo)
    {
        using var fixture = new WaveScene();
        if (solo)
        {
            fixture.MusicLayer.IsSolo.Value = true;
            fixture.FirstVoiceLayer.IsSolo.Value = true;
        }
        else
        {
            fixture.SecondVoiceLayer.IsAudioMuted.Value = true;
        }

        var (music, voice) = RenderPreview(fixture.Scene);
        Assert.Multiple(() =>
        {
            Assert.That(music[Frames(300)], Is.EqualTo(s_duckedLevel).Within(1e-6f));
            Assert.That(music[Frames(800)], Is.EqualTo(MusicLevel));
            Assert.That(voice[Frames(800)], Is.Zero);
        });
    }

    [AvaloniaTest]
    public void Detector_uses_the_loudest_layer_without_cross_layer_cancellation_or_addition()
    {
        using var fixture = new WaveScene(
            index => Burst(index, 210, 440, 0.40f) + Burst(index, 710, 960, 0.12f),
            index => Burst(index, 210, 440, -0.40f) + Burst(index, 710, 960, 0.12f));
        var (music, voice) = RenderPreview(fixture.Scene);

        Assert.Multiple(() =>
        {
            Assert.That(voice[Frames(300)], Is.Zero);
            Assert.That(music[Frames(300)], Is.EqualTo(s_duckedLevel).Within(1e-6f));
            Assert.That(voice[Frames(800)], Is.EqualTo(0.24f));
            Assert.That(music[Frames(800)], Is.EqualTo(MusicLevel));
        });
    }

    [AvaloniaTest]
    public void Cyclic_and_self_sources_are_ignored_and_an_independent_source_still_triggers()
    {
        using var fixture = new WaveScene();
        fixture.Ducking.SourceLayers.Add(fixture.MusicLayer);
        var reverse = new DuckingEffect { Attack = { Value = 0 }, Release = { Value = 0 } };
        reverse.SourceLayers.Add(fixture.MusicLayer);
        fixture.FirstVoice.Effect.Value = reverse;

        var (music, voice) = RenderPreview(fixture.Scene);
        Assert.Multiple(() =>
        {
            Assert.That(music[Frames(300)], Is.EqualTo(MusicLevel));
            Assert.That(voice[Frames(300)], Is.EqualTo(0.40f));
            Assert.That(music[Frames(800)], Is.EqualTo(s_duckedLevel).Within(1e-6f));
            Assert.That(music[Frames(1100)], Is.EqualTo(MusicLevel));
        });
    }

    [AvaloniaTest]
    [TestCase(SampleRate)]
    [TestCase(44100)]
    public async Task Preview_and_export_match_bit_for_bit_with_different_composition_blocks(int musicRate)
    {
        // The burst straddles the one-second export block and a different preview boundary.
        using var fixture = new WaveScene(second: index => Burst(index, 890, 1100, 0.35f), musicRate: musicRate);
        var (left, right) = RenderPreview(fixture.Scene);

        using var exporter = ExportRendererFactory.CreateComposer(fixture.Scene, TestShell.FontManager, TestShell.Decoders, SampleRate);
        using var progress = new Subject<MediaTime>();
        using var provider = new SampleProviderImpl(fixture.Scene, exporter, SampleRate, progress, AudioChannelLayout.Stereo);
        using var exported = await provider.ReadNextSamples(Frames(DurationMs));

        Assert.That(exported, Is.Not.Null);
        AssertBits(exported!.GetChannelData(0).ToArray(), left);
        AssertBits(exported.GetChannelData(1).ToArray(), right);
    }

    [AvaloniaTest]
    public void Ducking_before_time_stretch_keeps_the_music_lowered_across_composition_blocks()
    {
        using var fixture = new WaveScene(first: _ => 0.40f, second: _ => 0f);
        var effects = new AudioEffectGroup();
        fixture.Music.Effect.Value = effects;
        effects.Children.Add(fixture.Ducking);
        effects.Children.Add(new TimeStretchEffect { Speed = { Value = 200f } });

        var (chunked, _) = RenderPreview(fixture.Scene);
        var (whole, _) = RenderPreview(fixture.Scene, blockSize: Frames(DurationMs));

        // A 200% stretch makes the music end at 640 ms. Check its steady level across several blocks
        // after the attack and before the stretched WAV ends.
        var steadyMusic = chunked[Frames(MusicStartMs + AttackMs)..Frames(600)];
        Assert.Multiple(() =>
        {
            Assert.That(steadyMusic.Min(), Is.EqualTo(s_duckedLevel).Within(1e-6f));
            Assert.That(steadyMusic.Max(), Is.EqualTo(s_duckedLevel).Within(1e-6f));
            AssertBits(chunked, whole);
        });
    }

    [AvaloniaTest]
    public void Ducking_before_pitch_shift_keeps_the_music_lowered_across_composition_blocks()
    {
        using var fixture = new WaveScene(first: _ => 0.40f, second: _ => 0f);
        var effects = new AudioEffectGroup();
        fixture.Music.Effect.Value = effects;
        effects.Children.Add(fixture.Ducking);
        effects.Children.Add(new PitchShiftEffect { Semitones = { Value = 12f } });

        var (chunked, _) = RenderPreview(fixture.Scene);
        var (whole, _) = RenderPreview(fixture.Scene, blockSize: Frames(DurationMs));

        var steadyMusic = chunked[Frames(MusicStartMs + AttackMs)..Frames(900)];
        Assert.Multiple(() =>
        {
            Assert.That(steadyMusic.Min(), Is.EqualTo(s_duckedLevel).Within(1e-6f));
            Assert.That(steadyMusic.Max(), Is.EqualTo(s_duckedLevel).Within(1e-6f));
            AssertBits(chunked, whole);
        });
    }

    [AvaloniaTest]
    [TestCase(SampleRate, null)]
    [TestCase(44100, null)]
    [TestCase(SampleRate, 200f)]
    [TestCase(SampleRate, 100f)]
    public void Ducking_keeps_its_order_before_a_following_limiter(int musicRate, float? stretchSpeed)
    {
        using var fixture = new WaveScene(first: _ => 0.40f, second: _ => 0f, musicRate: musicRate);
        // An immediate attack isolates effect ordering from the limiter's release envelope.
        fixture.Ducking.Attack.Value = 0f;
        var effects = new AudioEffectGroup();
        fixture.Music.Effect.Value = effects;
        var nested = new AudioEffectGroup();
        effects.Children.Add(nested);
        nested.Children.Add(fixture.Ducking);
        if (stretchSpeed == 200f)
            nested.Children.Add(new TimeStretchEffect { Speed = { Value = stretchSpeed.Value } });

        const float limiterThresholdDb = -12f;
        effects.Children.Add(new LimiterEffect { Threshold = { Value = limiterThresholdDb } });
        if (stretchSpeed == 100f)
            effects.Children.Add(new TimeStretchEffect { Speed = { Value = stretchSpeed.Value } });
        var (duckingFirst, _) = RenderPreview(fixture.Scene);

        effects.Children.Value.Move(1, 0);
        var (limiterFirst, _) = RenderPreview(fixture.Scene);

        // Full ducking is below the ceiling. In the reverse order the limiter reduces the dry music first.
        float ceiling = MathF.Pow(10, limiterThresholdDb / 20);
        Assert.Multiple(() =>
        {
            Assert.That(duckingFirst[Frames(300)], Is.EqualTo(s_duckedLevel).Within(1e-6f));
            Assert.That(limiterFirst[Frames(300)], Is.EqualTo(ceiling * (s_duckedLevel / MusicLevel)).Within(1e-6f));
        });
    }

    [AvaloniaTest]
    public void A_scene_without_ducking_preserves_the_wav_samples_and_mix_bits()
    {
        using var fixture = new WaveScene();
        fixture.Music.Effect.Value = null;
        var (left, right) = RenderPreview(fixture.Scene);

        AssertBits(left, Enumerable.Range(0, Frames(DurationMs)).Select(index => index >= Frames(MusicStartMs) ? MusicLevel : 0f));
        AssertBits(right, Enumerable.Range(0, Frames(DurationMs))
            .Select(index => FirstBurst(index) + SecondBurst(index)));
    }

    [AvaloniaTest]
    public async Task Grouped_source_layer_ducks_in_preview_and_export()
    {
        using var fixture = new WaveScene(index => FirstBurst(index) + SecondBurst(index), groupNarration: true);
        fixture.SecondVoiceLayer.IsAudioMuted.Value = true;
        fixture.Ducking.SourceLayers.Clear();
        fixture.Ducking.SourceLayers.Add(fixture.FirstVoiceLayer);
        var (left, right) = RenderPreview(fixture.Scene);

        using var exporter = ExportRendererFactory.CreateComposer(fixture.Scene, TestShell.FontManager, TestShell.Decoders, SampleRate);
        using var progress = new Subject<MediaTime>();
        using var provider = new SampleProviderImpl(fixture.Scene, exporter, SampleRate, progress, AudioChannelLayout.Stereo);
        using var exported = await provider.ReadNextSamples(Frames(DurationMs));

        Assert.That(exported, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(left[Frames(209)], Is.EqualTo(MusicLevel));
            Assert.That(left[Frames(210 + AttackMs)], Is.EqualTo(s_duckedLevel).Within(1e-6f));
            Assert.That(left[Frames(440 + ReleaseMs)], Is.EqualTo(MusicLevel));
            Assert.That(left[Frames(710 + AttackMs)], Is.EqualTo(s_duckedLevel).Within(1e-6f));
            Assert.That(left[Frames(960 + ReleaseMs)], Is.EqualTo(MusicLevel));
            Assert.That(right[Frames(300)], Is.EqualTo(0.40f));
            Assert.That(right[Frames(800)], Is.EqualTo(0.35f));
        });
        AssertBits(exported!.GetChannelData(0).ToArray(), left);
        AssertBits(exported.GetChannelData(1).ToArray(), right);
    }

    [AvaloniaTest]
    public void Selecting_the_group_layer_still_ducks_the_music()
    {
        using var fixture = new WaveScene(index => FirstBurst(index) + SecondBurst(index), groupNarration: true);
        fixture.SecondVoiceLayer.IsAudioMuted.Value = true;
        fixture.Ducking.SourceLayers.Clear();
        fixture.Ducking.SourceLayers.Add(fixture.GroupLayer!);
        var (left, _) = RenderPreview(fixture.Scene);

        Assert.Multiple(() =>
        {
            Assert.That(left[Frames(210 + AttackMs)], Is.EqualTo(s_duckedLevel).Within(1e-6f));
            Assert.That(left[Frames(440 + ReleaseMs)], Is.EqualTo(MusicLevel));
            Assert.That(left[Frames(710 + AttackMs)], Is.EqualTo(s_duckedLevel).Within(1e-6f));
            Assert.That(left[Frames(960 + ReleaseMs)], Is.EqualTo(MusicLevel));
        });
    }

    [AvaloniaTest]
    public async Task A_group_starting_later_than_the_scene_ducks_in_preview_and_export()
    {
        // The group and its narration start at 1 s, and 4096 frames does not divide the group start.
        using var fixture = new WaveScene(
            groupNarration: true, groupStartMs: 1000, narrationStartMs: 1000, durationMs: 1800);
        fixture.SecondVoiceLayer.IsAudioMuted.Value = true;
        fixture.Ducking.SourceLayers.Clear();
        fixture.Ducking.SourceLayers.Add(fixture.FirstVoiceLayer);
        var (left, right) = RenderPreview(fixture.Scene, blockSize: 4096, durationMs: 1800);

        using var exporter = ExportRendererFactory.CreateComposer(fixture.Scene, TestShell.FontManager, TestShell.Decoders, SampleRate);
        using var progress = new Subject<MediaTime>();
        using var provider = new SampleProviderImpl(fixture.Scene, exporter, SampleRate, progress, AudioChannelLayout.Stereo);
        using var exported = await provider.ReadNextSamples(Frames(1800));

        Assert.That(exported, Is.Not.Null);
        Assert.Multiple(() =>
        {
            Assert.That(left[Frames(1209)], Is.EqualTo(MusicLevel));
            Assert.That(left[Frames(1210 + AttackMs)], Is.EqualTo(s_duckedLevel).Within(1e-6f));
            Assert.That(left[Frames(1440 + ReleaseMs)], Is.EqualTo(MusicLevel));
