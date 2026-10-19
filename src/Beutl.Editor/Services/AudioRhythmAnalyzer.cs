using Beutl.Audio;
using Beutl.Audio.Graph;
using Beutl.Composition;
using Beutl.Media.Decoding;
using Beutl.Media.Source;
using Beutl.Serialization;

namespace Beutl.Editor.Services;

internal sealed record AudioRhythmWindow(
    double StartSeconds,
    double DurationSeconds);

internal sealed record AudioRhythmFile(
    SoundSource.Resource Resource,
    string FullPath,
    int SampleRate,
    double DurationSeconds) : IDisposable
{
    public void Dispose() => Resource.Dispose();
}

internal sealed record AudioRhythmAnalysis(
    int SampleRate,
    AudioRhythmWindow AnalyzedWindow,
    double EstimatedBpm,
    double Confidence,
    IReadOnlyList<double> BeatTimesSeconds,
    IReadOnlyList<double> StrongOnsetTimesSeconds);

// The estimator both the timeline and the agent toolkit use, kept here because the toolkit references the editor.
internal sealed class AudioRhythmAnalyzer(DecoderRegistry? decoders)
{
    private const int WindowSize = 1024;
    private const int HopSize = 512;
    private const double DefaultMinBpm = 60;
    private const double DefaultMaxBpm = 200;
    private const double MinimumPeakNovelty = 0.12;
    private const double PeakThresholdOffset = 0.10;
    private const double PeakRefractorySeconds = 0.18;
    private const double AlignmentToleranceSeconds = 0.08;
    private const int TempoHarmonicCount = 4;
    private const double TempoInitialBlockSeconds = 32;
    private const double TempoReachFractionCap = 0.04;
    private const double HistogramBinWidthBpm = 0.5;
    private const double TempoStepsPerBlock = 16;
    private const int TempoFineSearchHalfWidth = 16;
    private const double TempoFineSearchDivisor = 16;

    private static readonly double[] s_hannWindow = CreateHannWindow();

    // Analyzes decoded PCM samples, as the timeline's BPM estimate and the tests do.
    internal AudioRhythmAnalysis AnalyzePcm(
        ReadOnlySpan<float> monoSamples, int sampleRate, CancellationToken cancellationToken = default)
    {
        return AnalyzePcm(monoSamples, sampleRate, DefaultMinBpm, DefaultMaxBpm, 0, cancellationToken);
    }

    public ValueTask<AudioRhythmAnalysis> AnalyzeFileAsync(
        string path,
        double? startSeconds,
        double? durationSeconds,
        double? expectedBpmMin,
        double? expectedBpmMax,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        // Decoding and analysis take as long as the recording is long, so they leave the caller's thread.
        return new ValueTask<AudioRhythmAnalysis>(Task.Run(
            () => AnalyzeFile(path, startSeconds, durationSeconds, expectedBpmMin, expectedBpmMax, cancellationToken),
            cancellationToken));
    }

    private AudioRhythmAnalysis AnalyzeFile(
        string path,
        double? startSeconds,
        double? durationSeconds,
        double? expectedBpmMin,
        double? expectedBpmMax,
        CancellationToken cancellationToken)
    {
        using AudioRhythmFile file = OpenAudioFile(path);
        SoundSource.Resource resource = file.Resource;

        double normalizedStartSeconds = NormalizeStartSeconds(startSeconds);
        (double minBpm, double maxBpm) = NormalizeBpmRange(expectedBpmMin, expectedBpmMax);
        cancellationToken.ThrowIfCancellationRequested();

        int sampleRate = file.SampleRate;
        double sourceDurationSeconds = file.DurationSeconds;

        double availableDurationSeconds = Math.Max(0, sourceDurationSeconds - normalizedStartSeconds);
        double normalizedDurationSeconds = NormalizeDurationSeconds(durationSeconds, availableDurationSeconds);
        long startSample = checked((long)Math.Round(normalizedStartSeconds * sampleRate));
        long sampleLength = checked((long)Math.Round(normalizedDurationSeconds * sampleRate));
        if (sampleLength > int.MaxValue)
        {
            throw new AudioRhythmException(
                AudioRhythmError.ValidationRejected,
                "The requested analysis window is too long for a single PCM read.",
                path,
                "Pass durationSeconds to analyze a shorter window.");
        }

        if (sampleLength <= 0)
        {
            return Empty(sampleRate, normalizedStartSeconds, 0);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!resource.Read((int)Math.Min(startSample, int.MaxValue), (int)sampleLength, out AudioBuffer? audio))
        {
            throw new AudioRhythmException(
                AudioRhythmError.CodecUnavailable,
                $"Audio samples could not be read from '{file.FullPath}'.");
        }

        using (audio)
        {
            using var converted = AudioChannelMatrix.ConvertOrNull(audio, resource.ChannelLayout, AudioChannelLayout.Stereo);
            AudioBuffer stereo = converted ?? audio;
            // The analysis has always used the left channel only.
            float[] samples = stereo.GetChannelData(0).ToArray();

            cancellationToken.ThrowIfCancellationRequested();
            return AnalyzePcm(
                samples,
                audio.SampleRate,
                minBpm,
                maxBpm,
                normalizedStartSeconds,
                cancellationToken);
        }
    }

    internal AudioRhythmFile OpenAudioFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
        {
            throw new AudioRhythmException(
                AudioRhythmError.MediaNotFound,
                $"Media file not found: {fullPath}",
                fullPath);
        }

        var source = new SoundSource();
        source.ReadFrom(UriHelper.CreateFromPath(fullPath));
        var resource = (SoundSource.Resource)source.ToResource(new CompositionContext(MediaTime.Zero)
        {
            Decoders = decoders,
            DisableResourceShare = true
        });

        try
        {
            if (resource.MediaReader is null || resource.SampleRate <= 0)
            {
                throw new AudioRhythmException(
                    AudioRhythmError.CodecUnavailable,
                    $"No audio decoder could open '{fullPath}'.");
            }

            int sampleRate = resource.SampleRate;
            double durationSeconds = resource.Duration > MediaTime.Zero
                ? resource.Duration.ToSeconds()
                : resource.MediaReader.AudioInfo.NumSamples.ToDouble() / Math.Max(1, sampleRate);
            if (durationSeconds <= 0)
            {
                throw new AudioRhythmException(
                    AudioRhythmError.CodecUnavailable,
                    $"Audio duration could not be read from '{fullPath}'.");
            }

            return new AudioRhythmFile(resource, fullPath, sampleRate, durationSeconds);
        }
        catch
        {
            resource.Dispose();
            throw;
        }
    }

    private static AudioRhythmAnalysis AnalyzePcm(
        ReadOnlySpan<float> monoSamples,
        int sampleRate,
        double expectedBpmMin,
        double expectedBpmMax,
        double timeOffsetSeconds,
        CancellationToken cancellationToken)
    {
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), "Sample rate must be positive.");
        }

        (double minBpm, double maxBpm) = NormalizeBpmRange(expectedBpmMin, expectedBpmMax);
        double durationSeconds = monoSamples.Length / (double)sampleRate;
        if (monoSamples.Length == 0)
        {
            return Empty(sampleRate, timeOffsetSeconds, durationSeconds);
        }

        int frameCount = Math.Max(1, (int)Math.Ceiling(monoSamples.Length / (double)HopSize) + 1);
        double[] energyNovelty = new double[frameCount];
        double[] fluxNovelty = new double[frameCount];
        double[] previousSpectrum = new double[WindowSize / 2];
        double[] real = new double[WindowSize];
        double[] imaginary = new double[WindowSize];

        double previousEnergy = 0;
        for (int frame = 0; frame < frameCount; frame++)
        {
            if (frame % 1024 == 0)
                cancellationToken.ThrowIfCancellationRequested();

            int frameStart = (frame * HopSize) - (WindowSize / 2);
            Array.Clear(imaginary);
            double energy = 0;
            for (int i = 0; i < WindowSize; i++)
            {
                int sampleIndex = frameStart + i;
                double sample = sampleIndex >= 0 && sampleIndex < monoSamples.Length ? monoSamples[sampleIndex] : 0;
                double windowed = sample * s_hannWindow[i];
                real[i] = windowed;
                energy += windowed * windowed;
            }

            energy = Math.Log(1 + (energy / WindowSize));
            energyNovelty[frame] = Math.Max(0, energy - previousEnergy);
            previousEnergy = energy;

            Fft.Forward<double>(real, imaginary);
            double flux = 0;
            for (int bin = 0; bin < previousSpectrum.Length; bin++)
            {
                double magnitude = Math.Sqrt((real[bin] * real[bin]) + (imaginary[bin] * imaginary[bin]));
                flux += Math.Max(0, magnitude - previousSpectrum[bin]);
                previousSpectrum[bin] = magnitude;
            }

            fluxNovelty[frame] = flux / previousSpectrum.Length;
        }

        double[] novelty = CombineNovelty(energyNovelty, fluxNovelty);
        List<OnsetPeak> onsets = PickOnsets(novelty, sampleRate, timeOffsetSeconds);
        if (onsets.Count == 0)
        {
            return Empty(sampleRate, timeOffsetSeconds, durationSeconds);
        }

        double hopSeconds = HopSize / (double)sampleRate;
        RhythmEstimate estimate = EstimateTempo(
            onsets,
            durationSeconds,
            minBpm,
            maxBpm,
            timeOffsetSeconds,
            hopSeconds,
            cancellationToken);
        double[] strongOnsets = onsets
            .Select(onset => RoundSeconds(onset.TimeSeconds))
            .ToArray();

        return new AudioRhythmAnalysis(
            sampleRate,
            new AudioRhythmWindow(
                RoundSeconds(timeOffsetSeconds),
                RoundSeconds(durationSeconds)),
            RoundBpm(estimate.Bpm),
            Math.Round(estimate.Confidence, 3, MidpointRounding.AwayFromZero),
            estimate.BeatTimesSeconds.Select(RoundSeconds).ToArray(),
            strongOnsets);
    }

    private static AudioRhythmAnalysis Empty(int sampleRate, double timeOffsetSeconds, double durationSeconds)
    {
        return new AudioRhythmAnalysis(
            sampleRate,
            new AudioRhythmWindow(
                RoundSeconds(timeOffsetSeconds),
                RoundSeconds(durationSeconds)),
            0,
            0,
            [],
            []);
    }

    private static double[] CombineNovelty(double[] energyNovelty, double[] fluxNovelty)
    {
        double maxEnergy = Math.Max(1e-9, energyNovelty.Max());
        double maxFlux = Math.Max(1e-9, fluxNovelty.Max());
        double[] novelty = new double[energyNovelty.Length];
        for (int i = 0; i < novelty.Length; i++)
        {
            novelty[i] = (energyNovelty[i] / maxEnergy * 0.45) + (fluxNovelty[i] / maxFlux * 0.55);
        }

        if (novelty.Length < 3)
        {
            return novelty;
        }

        double[] smoothed = new double[novelty.Length];
        smoothed[0] = novelty[0];
        smoothed[^1] = novelty[^1];
        for (int i = 1; i < novelty.Length - 1; i++)
        {
            smoothed[i] = (novelty[i - 1] + (novelty[i] * 2) + novelty[i + 1]) / 4d;
        }

        return smoothed;
    }

    private static List<OnsetPeak> PickOnsets(double[] novelty, int sampleRate, double timeOffsetSeconds)
    {
        var peaks = new List<OnsetPeak>();
        int refractoryFrames = Math.Max(1, (int)Math.Round(PeakRefractorySeconds * sampleRate / HopSize));
        int lastPeak = -refractoryFrames;
        for (int i = 0; i < novelty.Length; i++)
        {
            double threshold = LocalThreshold(novelty, i);
            double previous = i == 0 ? double.NegativeInfinity : novelty[i - 1];
            double next = i == novelty.Length - 1 ? double.NegativeInfinity : novelty[i + 1];
            bool localMaximum = novelty[i] >= previous && novelty[i] > next;
            if (!localMaximum
                || novelty[i] < threshold
                || novelty[i] < MinimumPeakNovelty
                || i - lastPeak < refractoryFrames)
            {
                continue;
            }

            double timeSeconds = timeOffsetSeconds + (i * HopSize / (double)sampleRate);
            peaks.Add(new OnsetPeak(timeSeconds, novelty[i]));
            lastPeak = i;
        }

        return peaks;
    }

    private static double LocalThreshold(double[] novelty, int index)
    {
        int start = Math.Max(0, index - 6);
        int end = Math.Min(novelty.Length - 1, index + 6);
        double sum = 0;
        double sumSq = 0;
        int count = 0;
        for (int i = start; i <= end; i++)
        {
            sum += novelty[i];
            sumSq += novelty[i] * novelty[i];
            count++;
        }

        double mean = sum / count;
        double variance = Math.Max(0, (sumSq / count) - (mean * mean));
        return mean + Math.Sqrt(variance) * 0.35 + PeakThresholdOffset;
    }

    private static RhythmEstimate EstimateTempo(
        IReadOnlyList<OnsetPeak> onsets,
        double windowDurationSeconds,
        double minBpm,
        double maxBpm,
        double timeOffsetSeconds,
        double hopSeconds,
        CancellationToken cancellationToken)
    {
        if (onsets.Count < 2)
        {
            return new RhythmEstimate(0, 0, []);
        }

        const int binsPerBpm = 2;
        int minBin = (int)Math.Round(minBpm * binsPerBpm);
        int maxBin = (int)Math.Round(maxBpm * binsPerBpm);
        double[] histogram = new double[maxBin - minBin + 1];
        double totalWeight = 0;
        for (int i = 0; i < onsets.Count; i++)
        {
            for (int j = i + 1; j < onsets.Count; j++)
            {
                double interval = onsets[j].TimeSeconds - onsets[i].TimeSeconds;
                if (interval <= 0)
                {
                    continue;
                }

                for (int subdivision = 1; subdivision <= 4; subdivision++)
                {
                    double beatInterval = interval / subdivision;
                    double bpm = 60d / beatInterval;
                    if (bpm < minBpm || bpm > maxBpm)
                    {
                        continue;
                    }

                    int bin = (int)Math.Round(bpm * binsPerBpm) - minBin;
                    double weight = Math.Sqrt(onsets[i].Strength * onsets[j].Strength) / subdivision;
                    histogram[bin] += weight;
                    totalWeight += weight;
                }
