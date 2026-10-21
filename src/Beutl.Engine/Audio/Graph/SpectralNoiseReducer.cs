using System.Numerics;

namespace Beutl.Audio.Graph;

/// <summary>Per-frame controls of <see cref="SpectralNoiseReducer"/>, already clamped to their ranges.</summary>
internal readonly record struct NoiseReductionSettings(
    float ReductionDb,
    float SensitivityDb,
    float Smoothing,
    float AdaptationSeconds);

// Short-time spectral noise reduction for a stream addressed by absolute sample positions.
// Channel pairs share a complex FFT per 75%-overlapped Hann frame, and all channels share one
// gain per bin, so suppression cannot move the spatial image. Minimum
// statistics track the noise floor, and a two-step decision-directed Wiener rule turns it into gains no
// lower than the requested reduction. The filtered difference is added to the dry input, so unity gain
// reproduces the input exactly.
internal sealed class SpectralNoiseReducer : IReadAheadInput
{
    // The noise floor is the bias-corrected minimum of the smoothed power over this many sub-windows,
    // which together span the adaptation time.
    private const int SubWindowCount = 8;

    // Per-frame smoothing of the power the minimum is taken from (about 40 ms at a 5.3 ms hop).
    private const float PowerSmoothing = 0.875f;

    private const float MinPriorSnr = 1e-4f;
    private const float MaxPriorSnr = 1e20f;
    private const float MinNoisePower = 1e-30f;

    // A frame whose real content carries less window energy than this is treated as silence.
    private const double MinFrameEnergyFraction = 1e-3;

    // A fresh recursive average still remembers its first periodogram this long; the minimum skips
    // those frames, because a single periodogram can sit far below the mean.
    private static readonly int s_warmUpFrames = (int)Math.Ceiling(Math.Log(0.1) / Math.Log(PowerSmoothing));

    private readonly int _frameSize;
    private readonly int _hopSize;
    private readonly int _bins;
    private readonly double _hopSeconds;
    private readonly float[] _window;
    private readonly double[] _windowEnergy;
    private readonly float _synthesisScale;

    private readonly int _channels;
    private readonly float[][] _real;
    private readonly float[][] _imag;
    private readonly float[] _power;
    private readonly float[] _smoothedPower;
    private readonly float[] _subWindowMin;
    private readonly float[] _subWindowMins;

    // The frames each stored minimum covers. A changed adaptation time alters only the sub-windows
    // collected after it, so the bias must follow the frames actually stored.
    private readonly int[] _subWindowLengths;
    private readonly float[] _noise;
    private readonly float[] _cleanPower;
    private readonly float[] _gain;
    private readonly float[][] _overlap;
    private readonly float[][] _block;
    private readonly float[][] _input;
    private long _inputBase;
    private long _inputEnd;
    private long _origin;
    private long _paddingStart;
    private long _nextFrame;
    private long _outputPosition;
    private long _blockPosition;
    private int _blockOffset;
    private int _blockCount;

    private int _trackedFrames;
    private long _trackedUntil;
    private bool _seeded;
    private bool _hasCleanPower;
    private int _subWindowFrames;
    private int _ringCount;
    private int _ringIndex;

    public SpectralNoiseReducer(int sampleRate, int channels = 2)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        _channels = channels;
        _frameSize = GetFrameSize(sampleRate);
        _hopSize = _frameSize / 4;
        _bins = _frameSize / 2 + 1;
        _hopSeconds = _hopSize / (double)sampleRate;

        _window = new float[_frameSize];
        _windowEnergy = new double[_frameSize + 1];
        for (int n = 0; n < _frameSize; n++)
        {
            double w = 0.5 * (1 - Math.Cos(2 * Math.PI * n / _frameSize));
            _window[n] = (float)w;
            _windowEnergy[n + 1] = _windowEnergy[n] + w * w;
        }

        // The periodic Hann window applied twice overlap-adds to exactly 1.5 at a quarter-frame hop,
        // and the inverse transform below is unnormalized.
        _synthesisScale = 1f / (_frameSize * 1.5f);

        _real = CreateChannels((channels + 1) / 2, _frameSize);
        _imag = CreateChannels((channels + 1) / 2, _frameSize);
        _power = new float[_bins];
        _smoothedPower = new float[_bins];
        _subWindowMin = new float[_bins];
        _subWindowMins = new float[_bins * SubWindowCount];
        _subWindowLengths = new int[SubWindowCount];
        _noise = new float[_bins];
        _cleanPower = new float[_bins];
        _gain = new float[_bins];
        _overlap = CreateChannels(channels, _frameSize);
        _block = CreateChannels(channels, _hopSize);
        _input = CreateChannels(channels, _frameSize * 2);

        Reset(0, 0);
    }

    private static float[][] CreateChannels(int channels, int length)
        => Enumerable.Range(0, channels).Select(_ => new float[length]).ToArray();

    // Test-only (via InternalsVisibleTo); production code reads only HopSize.
    public int FrameSize => _frameSize;

    public int HopSize => _hopSize;

    public int ChannelCount => _channels;

    /// <summary>The absolute position after the last written input sample.</summary>
    public long InputEnd => _inputEnd;

    long IReadAheadInput.End => _inputEnd;

    void IReadAheadInput.WriteSilence(int frames) => WritePadding(frames);

    void IReadAheadInput.TruncateAt(long position) => EndInputAt(position);

    /// <summary>The absolute position of the next output sample <see cref="Read"/> produces.</summary>
    public long OutputPosition => _outputPosition;

    /// <summary>The current noise power per bin, on the scale of a Hann-windowed periodogram.</summary>
    // Test-only (via InternalsVisibleTo).
    internal ReadOnlySpan<float> NoiseEstimate => _noise;

    // At least 20 ms, rounded up to a power of two for the radix-2 FFT: 1024 at 44.1 and 48 kHz.
    internal static int GetFrameSize(int sampleRate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        return (int)BitOperations.RoundUpToPowerOf2((uint)Math.Clamp(sampleRate / 50, 256, 8192));
    }

    /// <summary>
    /// Starts a new stream whose input begins at <paramref name="origin"/>, a multiple of the hop size,
    /// and whose output begins at <paramref name="outputStart"/>. Input before the origin is silence,
    /// and outputs between the origin and the output start are computed and discarded. With
    /// <paramref name="keepNoiseFloor"/>, the learned noise floor and gain history survive, and frames
    /// replayed from the same timeline are not counted again.
    /// </summary>
    public void Reset(long origin, long outputStart, bool keepNoiseFloor = false)
    {
        if (FloorMod(origin, _hopSize) != 0)
            throw new ArgumentException("The origin must lie on the hop grid.", nameof(origin));
        ArgumentOutOfRangeException.ThrowIfLessThan(outputStart, origin);

        int history = _frameSize - _hopSize;
        _origin = origin;
        _inputBase = origin - history;
        _inputEnd = origin;
        _paddingStart = long.MaxValue;
        _nextFrame = _inputBase;
        _outputPosition = outputStart;
        for (int channel = 0; channel < _channels; channel++)
        {
            Array.Clear(_input[channel], 0, history);
            Array.Clear(_overlap[channel]);
        }
        _blockOffset = 0;
        _blockCount = 0;
        if (keepNoiseFloor)
            return;

        _trackedFrames = 0;
        _trackedUntil = long.MinValue;
        _seeded = false;
        _hasCleanPower = false;
        _subWindowFrames = 0;
        _ringCount = 0;
        _ringIndex = 0;
        Array.Fill(_subWindowMin, float.PositiveInfinity);
        Array.Clear(_subWindowLengths);
        Array.Clear(_noise);
    }

    /// <summary>Appends interleaved input. Non-finite samples are replaced with silence.</summary>
    public void Write(ReadOnlySpan<float> interleaved)
    {
        int channels = _channels;
        if (interleaved.Length % channels != 0)
            throw new ArgumentException("Interleaved input must contain whole frames.", nameof(interleaved));
        if (_paddingStart != long.MaxValue)
            throw new InvalidOperationException("Cannot append audio after the stream was padded with silence.");

        int count = interleaved.Length / channels;
        int offset = PrepareWrite(count);
        for (int channel = 0; channel < channels; channel++)
        {
            Span<float> destination = _input[channel].AsSpan(offset, count);
            for (int i = 0; i < count; i++)
            {
                float sample = interleaved[i * channels + channel];
                destination[i] = float.IsFinite(sample) ? sample : 0f;
            }
        }

        _inputEnd += count;
    }

    /// <summary>
    /// Appends silence that marks the end of the stream. Frames that reach into it are judged by their
    /// real content only and no longer update the noise floor.
    /// </summary>
    public void WritePadding(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (_paddingStart == long.MaxValue)
            _paddingStart = _inputEnd;

        int offset = PrepareWrite(count);
        foreach (float[] channel in _input)
            Array.Clear(channel, offset, count);
        _inputEnd += count;
    }

    /// <summary>The input end <see cref="Read"/> needs before it can produce output up to <paramref name="outputEnd"/>.</summary>
    public long GetRequiredInputEnd(long outputEnd)
    {
        // Every frame that starts before outputEnd contributes to it; the last of them ends a frame later.
        return outputEnd <= _outputPosition
            ? _inputBase
            : FloorToHop(outputEnd - 1, _hopSize) + _frameSize;
    }

    /// <summary>
    /// Starts the noise floor from the complete frames between the origin and <paramref name="end"/>.
    /// A stream that begins in the middle of speech would otherwise treat the first syllable as noise
    /// until a pause arrives. Does nothing when too little input is available.
    /// </summary>
    public void Seed(long end)
    {
        long limit = Math.Min(Math.Min(end, _inputEnd), _paddingStart);
        Span<float> minimum = _subWindowMin;
        minimum.Fill(float.PositiveInfinity);
        int frames = 0;
        long lastFrame = long.MinValue;
        for (long start = _origin; start + _frameSize <= limit; start += _hopSize)
        {
            AnalyzeFrame(start);
            lastFrame = start;
            if (frames == 0)
            {
                _power.CopyTo(_smoothedPower, 0);
            }
            else
            {
                SmoothPower();
            }

            if (++frames > s_warmUpFrames)
            {
                for (int k = 0; k < _bins; k++)
                    minimum[k] = MathF.Min(minimum[k], _smoothedPower[k]);
            }
        }

        int counted = frames - s_warmUpFrames;
        if (counted <= 0)
        {
            minimum.Fill(float.PositiveInfinity);
            return;
        }

        // The seed becomes one stored minimum over the frames it saw and ages out of the window like
        // any other sub-window.
        minimum.CopyTo(_subWindowMins);
        _subWindowLengths[0] = counted;
        minimum.Fill(float.PositiveInfinity);
        _ringCount = 1;
        _ringIndex = 1;
        _subWindowFrames = 0;
        _seeded = true;

        // Reading revisits these frames from the origin; counting them again would double the
        // evidence the bias assumes. The smoothed power continues from the last of them.
        _trackedUntil = lastFrame;
        UpdateNoise();
    }

    /// <summary>
    /// Ends the real input at <paramref name="end"/>, between <see cref="OutputPosition"/> and
    /// <see cref="InputEnd"/>. Input after it becomes silence, and the frames that reach the output
    /// position are recomputed from the input kept before it, so no later audio leaks into the output.
    /// The noise floor is kept.
    /// </summary>
    public void EndInputAt(long end)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(end, _outputPosition);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(end, _inputEnd);

        // Frames that start a full frame before the output position never reach it, and PrepareWrite
        // keeps a frame of input before the next frame for exactly this replay.
        long replay = FloorToHop(_outputPosition, _hopSize) - (_frameSize - _hopSize);
        if (replay < _inputBase)
            throw new InvalidOperationException("The input needed to recompute the output was discarded.");

        long cut = Math.Min(end, _paddingStart);
        int count = (int)Math.Max(0, cut - replay);
        int offset = (int)(replay - _inputBase);
        var interleaved = new float[count * _channels];
        for (int channel = 0; channel < _channels; channel++)
            for (int i = 0; i < count; i++)
                interleaved[i * _channels + channel] = _input[channel][offset + i];

        Reset(replay, _outputPosition, keepNoiseFloor: true);
        Write(interleaved);
        WritePadding(0);
    }

    /// <summary>
    /// Produces the next output samples. <paramref name="settingsAt"/> receives the absolute position
    /// of each frame's center. Throws when <see cref="GetRequiredInputEnd"/> has not been satisfied.
    /// </summary>
    public void Read(AudioBuffer output, Func<long, NoiseReductionSettings> settingsAt)
    {
        ArgumentNullException.ThrowIfNull(settingsAt);
        if (output.ChannelCount != _channels)
            throw new ArgumentException("Output channel count must match the reducer.", nameof(output));
        if (output.SampleCount > 0 && _inputEnd < GetRequiredInputEnd(_outputPosition + output.SampleCount))
            throw new InvalidOperationException("The reducer needs more input before it can produce this output.");
        int written = 0;
        while (written < output.SampleCount)
        {
            int n = PrepareBlock(output.SampleCount - written, settingsAt);
            for (int channel = 0; channel < _channels; channel++)
                _block[channel].AsSpan(_blockOffset, n).CopyTo(output.GetChannelData(channel).Slice(written, n));
            Advance(n);
            written += n;
        }
