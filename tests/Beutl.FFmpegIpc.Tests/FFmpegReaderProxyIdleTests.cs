using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Beutl.Audio;
using Beutl.Extensions.FFmpeg.Decoding;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;
using Beutl.Media.Decoding;

namespace Beutl.FFmpegIpc.Tests;

/// <summary>
/// Suspension and reopening of <see cref="FFmpegReaderProxy"/> against an in-process fake worker, so the
/// lifecycle is exercised without FFmpeg natives (the process-level contract tests skip without them).
/// </summary>
[TestFixture, NonParallelizable]
public class FFmpegReaderProxyIdleTests
{
    private FakeWorker _worker = null!;
    private FFmpegReaderIdleTracker _tracker = null!;

    [SetUp]
    public void SetUp()
    {
        _worker = new FakeWorker();
        _tracker = new FFmpegReaderIdleTracker(new FFmpegReaderIdlePolicy.Limits(0, 0, 0), sweepInterval: null);
    }

    [TearDown]
    public void TearDown()
    {
        _tracker.Dispose();
        _worker.Dispose();
    }

    [Test]
    public void ReadVideo_ReturnsTheFrameTheWorkerWrote()
    {
        using var reader = CreateVideoProxy();

        Assert.That(ReadFirstByte(reader, 3), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 3)));
    }

    [Test]
    public void Sweep_SuspendsTheReader_AndTheNextReadReopensIt()
    {
        int reopenCount = 0;
        using var reader = CreateVideoProxy(() =>
        {
            reopenCount++;
            return (_worker.Connection, _worker.OpenVideo());
        });
        int firstId = reader.ReaderId;
        ReadFirstByte(reader, 0);

        _tracker.Sweep(Environment.TickCount64 + 1);

        Assert.Multiple(() =>
        {
            Assert.That(reader.IsSuspended, Is.True);
            Assert.That(_tracker.TrackedCount, Is.Zero);
        });
        _worker.WaitForClose(firstId);

        Assert.Multiple(() =>
        {
            Assert.That(ReadFirstByte(reader, 2), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 2)));
            Assert.That(reader.ReaderId, Is.Not.EqualTo(firstId));
            Assert.That(reader.IsSuspended, Is.False);
            Assert.That(reopenCount, Is.EqualTo(1));
            Assert.That(_tracker.TrackedCount, Is.EqualTo(1), "a resumed reader is tracked again");
        });
    }

    // Reopening starts a new worker when the old one exited, which comes with a new connection.
    [Test]
    public void Resume_ReadsOverTheConnectionReturnedByReopen()
    {
        using var restartedWorker = new FakeWorker(firstReaderId: 9);
        using var reader = CreateVideoProxy(() => (restartedWorker.Connection, restartedWorker.OpenVideo()));
        Suspend(reader);

        // The original worker does not know reader 9, so a read over the stale connection would fail.
        Assert.Multiple(() =>
        {
            Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(9, 1)));
            Assert.That(reader.ReaderId, Is.EqualTo(9));
        });
    }

    [Test]
    public void FailedReopen_ReturnsFalse_AndTheNextReadRetries()
    {
        int attempts = 0;
        using var reader = CreateVideoProxy(() =>
        {
            if (++attempts == 1)
                throw new FFmpegWorkerException("The file is missing.", null, null);
            return (_worker.Connection, _worker.OpenVideo());
        });
        Suspend(reader);

        Assert.Multiple(() =>
        {
            Assert.That(reader.ReadVideo(0, out var image), Is.False);
            Assert.That(image, Is.Null);
            Assert.That(reader.IsSuspended, Is.True);
        });

        Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 1)));
        Assert.That(attempts, Is.EqualTo(2));
    }

    [Test]
    public void ReopenWithOtherStreams_ClosesTheNewReader_AndStopsReturningMedia()
    {
        int attempts = 0;
        int reopenedId = 0;
        using var reader = CreateVideoProxy(() =>
        {
            attempts++;
            OpenFileResponse response = _worker.OpenVideo(frameRateNum: 60);
            reopenedId = response.ReaderId;
            return (_worker.Connection, response);
        });
        int suspendedId = reader.ReaderId;
        Suspend(reader);

        Assert.That(reader.ReadVideo(0, out _), Is.False);
        _worker.WaitForClose(reopenedId);

        Assert.Multiple(() =>
        {
            Assert.That(reader.ReadVideo(0, out _), Is.False);
            Assert.That(attempts, Is.EqualTo(1), "a replaced file is not reopened on every read");
            Assert.That(reader.ReaderId, Is.EqualTo(suspendedId));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ReadAfterDispose_ReturnsFalse(bool suspendFirst)
    {
        int reopenCount = 0;
        var reader = CreateVideoProxy(() =>
        {
            reopenCount++;
            return (_worker.Connection, _worker.OpenVideo());
        });
        int readerId = reader.ReaderId;
        if (suspendFirst)
            Suspend(reader);

        reader.Dispose();
        _worker.WaitForClose(readerId);

        Assert.Multiple(() =>
        {
            Assert.That(reader.ReadVideo(0, out var image), Is.False);
            Assert.That(image, Is.Null);
            Assert.That(reopenCount, Is.Zero);
            Assert.That(_tracker.TrackedCount, Is.Zero);
        });
    }

    [Test]
    public void TrySuspend_Declines_WhenTheReaderWasReadAfterTheObservedAccess()
    {
        using var reader = CreateVideoProxy();
        var suspendable = (IIdleSuspendableReader)reader;
        long observed = suspendable.LastAccessTicks;
        Thread.Sleep(50);
        ReadFirstByte(reader, 0);

        Assert.Multiple(() =>
        {
            Assert.That(suspendable.TrySuspend(observed), Is.False);
            Assert.That(reader.IsSuspended, Is.False);
        });
    }

    [TestCase(1, true)]
    [TestCase(2, true)]
    [TestCase(6, true)]
    [TestCase(6, false)]
    public void AudioOnlyReader_IsNotTracked_AndReadsAudio(int channels, bool positions)
    {
        OpenFileResponse response = _worker.OpenAudio(sampleRate: 8000, channels, positions);
        using var reader = new FFmpegReaderProxy(
            _worker.Connection, response.ReaderId, response,
            () => (_worker.Connection, _worker.OpenAudio(sampleRate: 8000, channels, positions)), _tracker);

        Assert.That(_tracker.TrackedCount, Is.Zero);
        Assert.That(reader.AudioInfo.NumChannels, Is.EqualTo(channels));
        Assert.That(reader.AudioInfo.ChannelLayout, Is.EqualTo(positions
            ? AudioChannelLayout.GetDefault(channels) : AudioChannelLayout.Discrete(channels)));
        Assert.That(reader.ReadAudio(17, 100, out var single), Is.True);
        using (single)
            AssertAudio(single!, channels, 17, 100);

        // Longer than one second, so the proxy splits the request into chunks.
        Assert.That(reader.ReadAudio(23, 9000, out var chunked), Is.True);
        using (chunked)
            AssertAudio(chunked!, channels, 23, 9000);
        Assert.That(reader.ReadAudio(0, 0, out var empty), Is.True);
        using (empty)
            AssertAudio(empty!, channels, 0, 0);
    }

    [TestCase(2)]
    [TestCase(6)]
    public void ReadAudio_AtEof_ReturnsTheDecodedChannelsAndLength(int channels)
    {
        _worker.AudioEnd = 8500;
        OpenFileResponse response = _worker.OpenAudio(8000, channels);
        using var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);
        // Exercise a zero-length reply before there is any shared-memory mapping.
        Assert.That(reader.ReadAudio(8500, 100, out var empty), Is.True);
        using (empty)
            AssertAudio(empty!, channels, 8500, 0);
        Assert.That(reader.ReadAudio(8400, 200, out var shortRead), Is.True);
        using (shortRead)
            AssertAudio(shortRead!, channels, 8400, 100);
        Assert.That(reader.ReadAudio(0, 9000, out var chunked), Is.True);
        using (chunked)
            AssertAudio(chunked!, channels, 0, 8500);
    }

    [TestCase(2, -4)]
    [TestCase(2, 4)]
    [TestCase(6, -4)]
    [TestCase(6, 4)]
    public void ReadAudio_MismatchedDataLength_IsRejectedBeforeCopying(int channels, int delta)
    {
        OpenFileResponse response = _worker.OpenAudio(8000, channels);
        using var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);
        _worker.ChangeAudioResponse = r => r.DataLength += delta;
        Assert.That(() => reader.ReadAudio(0, 100, out _), Throws.TypeOf<InvalidOperationException>()
            .With.Message.Contains("Audio response"));
        _worker.ChangeAudioResponse = null;
        Assert.That(reader.ReadAudio(0, 100, out var recovered), Is.True);
        using (recovered)
            AssertAudio(recovered!, channels, 0, 100);
    }

    [TestCase(0)]
    [TestCase(2)]
    public void ReadAudio_ChannelCountMustMatchTheOpenResponse(int reportedChannels)
    {
        OpenFileResponse response = _worker.OpenAudio(8000, 6);
        using var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);
        _worker.ChangeAudioResponse = r => r.NumChannels = reportedChannels;
        Assert.That(() => reader.ReadAudio(0, 100, out _), Throws.TypeOf<InvalidOperationException>()
            .With.Message.Contains("Audio response"));
    }

    [TestCase(-1)]
    [TestCase(101)]
    public void ReadAudio_SampleCountMustFitTheRequest(int samples)
    {
        OpenFileResponse response = _worker.OpenAudio(8000, 6);
        using var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);
        _worker.ChangeAudioResponse = r =>
        {
            r.NumSamples = samples;
            r.DataLength = samples * r.NumChannels * sizeof(float);
        };
        Assert.That(() => reader.ReadAudio(0, 100, out _), Throws.TypeOf<InvalidOperationException>()
            .With.Message.Contains("Audio response"));
    }

    // The worker owns the buffers, so killing it must leave nothing behind (#5806): the host removes the name of each buffer as
    // soon as it has mapped it, and no read opens a buffer by name again.
    [Test]
    [Platform(Exclude = "Win", Reason = "A Windows section has no name to remove: it vanishes with its last handle.")]
    public void ReadVideo_removes_the_name_of_every_ring_buffer_it_maps()
    {
        using var reader = CreateVideoProxy();
        string first = _worker.BufferName(reader.ReaderId);
        Assert.That(SharedMemoryBackingTests.NameExists(first), Is.True, "the host maps the buffer on the first read");

        Assert.That(ReadFirstByte(reader, 0), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 0)));
        Assert.That(SharedMemoryBackingTests.NameExists(first), Is.False);

        // A larger ring buffer has a name of its own, and is mapped and removed the same way.
        _worker.RecreateVideoBufferOnNextRead(reader.ReaderId);
        Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 1)));
        string second = _worker.BufferName(reader.ReaderId);
        Assert.That(second, Is.Not.EqualTo(first));
        Assert.That(SharedMemoryBackingTests.NameExists(second), Is.False);
        Assert.That(ReadFirstByte(reader, 2), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 2)));
    }

    [Test]
    [Platform(Exclude = "Win", Reason = "A Windows section has no name to remove: it vanishes with its last handle.")]
    public void A_resumed_reader_removes_the_names_of_its_new_buffers()
    {
        using var reader = CreateVideoProxy();
        ReadFirstByte(reader, 0);
        Suspend(reader);

        Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 1)));

        Assert.That(SharedMemoryBackingTests.NameExists(_worker.BufferName(reader.ReaderId)), Is.False);
    }

    [Test]
    [Platform(Exclude = "Win", Reason = "A Windows section has no name to remove: it vanishes with its last handle.")]
    public void ReadAudio_maps_the_whole_buffer_and_removes_its_name_when_the_worker_gives_its_size()
    {
        OpenFileResponse response = _worker.OpenAudio(8000, channels: 2);
        using var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);

        // The first read needs a small part of the buffer.
        Assert.That(reader.ReadAudio(0, 100, out var small), Is.True);
        using (small)
            AssertAudio(small!, 2, 0, 100);
        Assert.That(SharedMemoryBackingTests.NameExists(response.AudioSharedMemoryName!), Is.False);

        // A longer one needs more of it, and finds it mapped: no read opens the buffer by name again.
        Assert.That(reader.ReadAudio(100, 8000, out var large), Is.True);
        using (large)
            AssertAudio(large!, 2, 100, 8000);
    }

    [Test]
    [Platform(Exclude = "Win", Reason = "A Windows section has no name to remove: it vanishes with its last handle.")]
    public void ReadAudio_keeps_the_name_of_a_buffer_whose_size_the_worker_does_not_give()
    {
        // An older worker does not say how large its buffer is, so a longer read opens it by name again.
        OpenFileResponse response = _worker.OpenAudio(8000, channels: 2, reportBufferSize: false);
        using var reader = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);

        Assert.That(reader.ReadAudio(0, 100, out var small), Is.True);
        using (small)
            AssertAudio(small!, 2, 0, 100);
        Assert.That(SharedMemoryBackingTests.NameExists(response.AudioSharedMemoryName!), Is.True);

        Assert.That(reader.ReadAudio(100, 8000, out var large), Is.True);
        using (large)
            AssertAudio(large!, 2, 100, 8000);
    }

    private static void AssertAudio(AudioBuffer audio, int channels, int start, int count)
    {
        Assert.That(audio.SampleCount, Is.EqualTo(count));
        Assert.That(audio.ChannelCount, Is.EqualTo(channels));
        Assert.That(audio.SampleRate, Is.EqualTo(8000));
        for (int channel = 0; channel < channels; channel++)
            Assert.That(audio.GetChannelData(channel).ToArray(),
                Is.EqualTo(Enumerable.Range(start, count).Select(i => FakeWorker.SampleValue(channel, i)).ToArray()));
    }

    [Test]
    public void ReadAudio_OfAVideoOnlyReader_ReturnsFalse()
    {
        using var reader = CreateVideoProxy();

        Assert.Multiple(() =>
        {
            Assert.That(reader.ReadAudio(0, 100, out var sound), Is.False);
            Assert.That(sound, Is.Null);
        });
    }

    // The sweep runs on a timer thread; it must never close the worker reader under a read in progress.
    [Test]
    public void TrySuspend_Declines_WhileAReadIsInProgress()
    {
        using var reader = CreateVideoProxy();
        var suspendable = (IIdleSuspendableReader)reader;
        _worker.ReleaseReads.Reset();
        Task<byte> read = Task.Run(() => ReadFirstByte(reader, 4));
        try
        {
            Assert.That(_worker.ReadVideoReceived.Wait(TimeSpan.FromSeconds(5)), Is.True);

            Assert.That(suspendable.TrySuspend(suspendable.LastAccessTicks), Is.False);
        }
        finally
        {
            _worker.ReleaseReads.Set();
        }

        Assert.Multiple(() =>
        {
            Assert.That(read.Wait(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(read.Result, Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 4)));
            Assert.That(reader.IsSuspended, Is.False);
        });
    }

    // Disposal runs on UI and render paths, so it must not wait for a read stuck on the worker; the read
    // that holds the reader closes it once it finishes.
    [Test]
    public void Dispose_DuringARead_ReturnsAtOnce_AndTheReadClosesTheReader()
    {
        var reader = CreateVideoProxy();
        int readerId = reader.ReaderId;
        _worker.ReleaseReads.Reset();
        Task<byte>? read = null;
        try
        {
            read = Task.Run(() => ReadFirstByte(reader, 5));
            Assert.That(_worker.ReadVideoReceived.Wait(TimeSpan.FromSeconds(5)), Is.True);

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            reader.Dispose();
            stopwatch.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(1)), "Dispose must not wait for the read");
                Assert.That(_worker.IsClosed(readerId), Is.False, "the worker reader is still serving the read");
            });
        }
        finally
        {
            _worker.ReleaseReads.Set();
        }

        Assert.That(read!.Wait(TimeSpan.FromSeconds(5)), Is.True);
        _worker.WaitForClose(readerId);
        Assert.Multiple(() =>
        {
            Assert.That(reader.ReadVideo(0, out var image), Is.False);
            Assert.That(image, Is.Null);
            Assert.That(_tracker.TrackedCount, Is.Zero);
        });
    }

    [Test]
    public void TrySuspend_Declines_ForSuspendedDisposedOrNonReopenableReaders()
    {
        using var suspended = CreateVideoProxy();
        Suspend(suspended);
        var disposed = CreateVideoProxy();
        disposed.Dispose();
        OpenFileResponse response = _worker.OpenVideo();
        using var withoutReopen = new FFmpegReaderProxy(_worker.Connection, response.ReaderId, response);

        Assert.Multiple(() =>
        {
            Assert.That(TrySuspend(suspended), Is.False, "already suspended");
            Assert.That(TrySuspend(disposed), Is.False, "disposed");
            Assert.That(TrySuspend(withoutReopen), Is.False, "cannot be reopened");
            Assert.That(withoutReopen.IsSuspended, Is.False);
        });
    }

    // Audio-only readers are not swept, but suspending one directly must still reopen it correctly.
    [Test]
    public void AudioOnlyReader_ReopensAfterSuspension_AndReturnsFalseOnceDisposed()
    {
        int reopenCount = 0;
        OpenFileResponse response = _worker.OpenAudio(sampleRate: 8000);
        var reader = new FFmpegReaderProxy(
            _worker.Connection, response.ReaderId, response,
            () =>
            {
                reopenCount++;
                return (_worker.Connection, _worker.OpenAudio(sampleRate: 8000));
            },
            _tracker);
        int firstId = reader.ReaderId;
        Assert.That(ReadSamples(reader, 100), Is.EqualTo(100));

        Suspend(reader);
        Assert.Multiple(() =>
        {
            Assert.That(ReadSamples(reader, 100), Is.EqualTo(100));
            Assert.That(reader.ReaderId, Is.Not.EqualTo(firstId));
            Assert.That(reopenCount, Is.EqualTo(1));
            Assert.That(_tracker.TrackedCount, Is.Zero, "audio-only readers are not tracked");
        });

        reader.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(reader.ReadAudio(0, 100, out var sound), Is.False);
            Assert.That(sound, Is.Null);
        });
    }

    [Test]
    public void ReadVideo_FollowsTheSharedMemoryTheWorkerRecreated()
    {
        using var reader = CreateVideoProxy();
        _worker.RecreateVideoBufferOnNextRead(reader.ReaderId);

        Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 1)));
        // Later reads report no name, so the proxy must keep the recreated mapping.
        Assert.That(ReadFirstByte(reader, 2), Is.EqualTo(FakeWorker.PixelValue(reader.ReaderId, 2)));
    }

    [Test]
    public void DecoderInfo_Open_SendsTheDecodingSettings_AndTracksTheReader()
    {
        var settings = new FFmpegDecodingSettings
        {
            ThreadCount = { Value = 3 },
            Acceleration = { Value = FFmpegDecodingSettings.AccelerationOptions.D3D11VA },
        };
        var decoderInfo = new FFmpegDecoderInfo(settings, _ => _worker.Connection, _tracker);

        using var reader = decoderInfo.Open("clip.mp4", new MediaOptions(MediaMode.Video)) as FFmpegReaderProxy;

        Assert.That(reader, Is.Not.Null);
        Assert.That(_worker.OpenRequests.TryDequeue(out OpenFileRequest? request), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(request!.FilePath, Is.EqualTo("clip.mp4"));
            Assert.That(request.StreamsToLoad, Is.EqualTo((int)MediaMode.Video));
            Assert.That(request.ThreadCount, Is.EqualTo(3));
            Assert.That(request.Acceleration, Is.EqualTo((int)FFmpegDecodingSettings.AccelerationOptions.D3D11VA));
            Assert.That(_tracker.TrackedCount, Is.EqualTo(1));
            Assert.That(ReadFirstByte(reader!, 0), Is.EqualTo(FakeWorker.PixelValue(reader!.ReaderId, 0)));
        });
    }

    [Test]
    public void DecoderInfo_Reopen_SendsTheCurrentDecodingSettings()
    {
        var settings = new FFmpegDecodingSettings { ThreadCount = { Value = 2 } };
        var decoderInfo = new FFmpegDecoderInfo(settings, _ => _worker.Connection, _tracker);
        using var reader = (FFmpegReaderProxy)decoderInfo.Open("clip.mp4", new MediaOptions(MediaMode.Video))!;
        Assert.That(_worker.OpenRequests.TryDequeue(out _), Is.True);

        settings.ThreadCount.Value = 6;
        Suspend(reader);
        ReadFirstByte(reader, 0);

        Assert.That(_worker.OpenRequests.TryDequeue(out OpenFileRequest? reopenRequest), Is.True);
        Assert.That(reopenRequest!.ThreadCount, Is.EqualTo(6));
    }

    // The options pick the worker, so a background reader whose worker exits reopens on the background worker.
    [Test]
    public void DecoderInfo_ReopensWithTheOpenOptions_AfterTheWorkerExits()
    {
        using var restartedWorker = new FakeWorker(firstReaderId: 9);
        var connected = new List<MediaOptions>();
        var decoderInfo = new FFmpegDecoderInfo(new FFmpegDecodingSettings(), options =>
        {
            connected.Add(options);
            return connected.Count == 1 ? _worker.Connection : restartedWorker.Connection;
        }, _tracker);
        var background = new MediaOptions(MediaMode.Video) { IsBackground = true };
        using var reader = (FFmpegReaderProxy)decoderInfo.Open("clip.mp4", background)!;

        _worker.Exit();

        Assert.Multiple(() =>
        {
            Assert.That(ReadFirstByte(reader, 1), Is.EqualTo(FakeWorker.PixelValue(9, 1)));
            Assert.That(connected, Is.EqualTo(new[] { background, background }));
        });
    }

    // The idle budget counts the ring buffer the worker allocated: HDR slots take 8 bytes per pixel, and
    // the worker grows the buffer for larger frames without ever shrinking it.
    [Test]
    public void MemoryBytes_IsTheRingBufferTheWorkerAllocated()
    {
        OpenFileResponse hdr = _worker.OpenVideo(slotCount: 4, bytesPerPixel: 8);
        using var hdrReader = new FFmpegReaderProxy(_worker.Connection, hdr.ReaderId, hdr);

        Assert.That(((IIdleSuspendableReader)hdrReader).MemoryBytes, Is.EqualTo(4 * (4 * 4 * 8 + 64)));
    }

    [Test]
    public void MemoryBytes_FollowsTheRingBufferAcrossResizeAndReopen()
    {
        using var reader = CreateVideoProxy();
        var suspendable = (IIdleSuspendableReader)reader;
        long opened = suspendable.MemoryBytes;
        Assert.That(opened, Is.EqualTo(4 * 4 * 4 + 64));

        _worker.ResizeVideoOnNextRead(reader.ReaderId, 8, 8);
        Assert.That(reader.ReadVideo(0, out var image), Is.True);
        using (image)
            Assert.That(image!.Value.Width, Is.EqualTo(8));
        Assert.That(suspendable.MemoryBytes, Is.EqualTo(_worker.SlotSizeOf(reader.ReaderId)).And.GreaterThan(opened));

        Suspend(reader);
        ReadFirstByte(reader, 0);
        Assert.That(suspendable.MemoryBytes, Is.EqualTo(opened), "a reopened reader starts with a fresh ring buffer");
    }

    // A close stuck behind a long decode must neither put a second decoder next to the old one nor drop the
    // frame: an export would save it without the clip.
    [Test]
    public void Resume_KeepsWaitingForASlowClose_AndStillReturnsTheFrame()
    {
        int reopenCount = 0;
        OpenFileResponse response = _worker.OpenVideo();
        using var reader = new FFmpegReaderProxy(
            _worker.Connection, response.ReaderId, response,
            () =>
            {
                reopenCount++;
                return (_worker.Connection, _worker.OpenVideo());
            },
            _tracker)
        {
            CloseWarningDelay = TimeSpan.FromMilliseconds(50),
        };

