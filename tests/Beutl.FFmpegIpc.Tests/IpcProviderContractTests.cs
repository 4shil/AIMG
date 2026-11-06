using System.IO.Pipes;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Beutl.Audio;
using Beutl.FFmpegIpc;
using Beutl.FFmpegIpc.Protocol;
using Beutl.FFmpegIpc.Protocol.Messages;
using Beutl.FFmpegIpc.Providers;
using Beutl.FFmpegIpc.SharedMemory;
using Beutl.FFmpegIpc.Transport;
using Beutl.Media;
using static Beutl.FFmpegIpc.Tests.PipeTestHelpers;

namespace Beutl.FFmpegIpc.Tests;

/// <summary>
/// Pins the IPC client-side providers against a fake host driven over a real NamedPipe. The providers use the
/// non-multiplexed <see cref="IpcConnection.SendAndReceiveAsync"/> path, so the host answers requests sequentially.
/// </summary>
[TestFixture, NonParallelizable]
public class IpcProviderContractTests
{
    // 1x1 RgbaF16 frame: 4 channels * 2 bytes. The host writes a frame signature into the first
    // bytes of the shared buffer so the test can read back which frame the provider actually returned.
    private const int FrameDataLength = 8;
    private const int Bgra8888BytesPerPixel = 4;
    // RgbaF16 stride: 4 channels * 2 bytes. Distinct from FrameDataLength, a whole 1x1 frame.
    private const int RgbaF16BytesPerPixel = 8;
    // Interleaved stereo float: 2 channels * 4 bytes.
    private const int Stereo32BitFloatBytesPerSample = 8;
    private const long BufferCapacity = 4096;

    private const string PipePrefix = "beutl-ipc-prov-";

    private static string NewName() => PipePrefix + Guid.NewGuid().ToString("N")[..8];

    private static SharedMemoryBuffer[] CreateBuffers() =>
        [SharedMemoryBuffer.Create(NewName(), BufferCapacity), SharedMemoryBuffer.Create(NewName(), BufferCapacity)];

    private static long ReadFrameSignature(Bitmap bmp)
    {
        byte[] buf = new byte[FrameDataLength];
        Marshal.Copy(bmp.Data, buf, 0, FrameDataLength);
        return BitConverter.ToInt64(buf);
    }

    /// <summary>The fake host's answer to a request, after writing to the buffers what the answer points at.</summary>
    private delegate IpcMessage HostResponse(IpcMessage request, SharedMemoryBuffer[] buffers);

    /// <summary>
    /// A connected pipe pair, the shared buffers and a fake host that answers each request it reads with
    /// <c>respond</c>, one at a time as the providers' non-multiplexed connection expects. Disposing stops the
    /// host, then frees the buffers and the connection.
    /// </summary>
    private sealed class FakeHost : IAsyncDisposable
    {
        private readonly NamedPipeServerStream _server;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _task;

        public FakeHost(HostResponse respond)
        {
            (_server, NamedPipeClientStream client) = ConnectPair(PipePrefix);
            Buffers = CreateBuffers();
            _task = Task.Run(async () =>
            {
                while (!_cts.IsCancellationRequested)
                {
                    var req = await MessageSerializer.ReadMessageAsync(_server, _cts.Token);
                    if (req == null)
                        return;

                    await MessageSerializer.WriteMessageAsync(_server, respond(req, Buffers), _cts.Token);
                }
            }, _cts.Token);
            Connection = new IpcConnection(client);
        }

        public SharedMemoryBuffer[] Buffers { get; }

        public IpcConnection Connection { get; }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _server.Dispose();
            try { await _task; }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (ObjectDisposedException) { }

            foreach (var buffer in Buffers)
                buffer.Dispose();
            Connection.Dispose();
        }
    }

    private static IpcMessage ProvideFrame(
        IpcMessage request, int width, int height, int dataLength, int colorType = (int)BitmapColorType.RgbaF16)
    {
        return IpcMessage.Create(request.Id, MessageType.ProvideFrame, new ProvideFrameMessage
        {
            Width = width,
            Height = height,
            DataLength = dataLength,
            Premul = false,
            ColorType = colorType,
        });
    }

    // Serves the requested frame by writing its index, as the frame's signature, into the requested buffer slot.
    private static IpcMessage ServeFrame(IpcMessage request, SharedMemoryBuffer[] buffers)
    {
        var payload = request.GetPayload<RequestFrameMessage>()!;
        buffers[payload.BufferIndex].Write(BitConverter.GetBytes(payload.FrameIndex));
        return ProvideFrame(request, width: 1, height: 1, FrameDataLength);
    }

    // Serves each RequestFrame and records the received frame indices in order.
    private static HostResponse FrameServingHost(List<long> received, object gate)
    {
        return (request, buffers) =>
        {
            lock (gate)
                received.Add(request.GetPayload<RequestFrameMessage>()!.FrameIndex);
            return ServeFrame(request, buffers);
        };
    }

    // Replies to every request with one fixed ProvideFrame, so a test can drive the
    // provider's frame-validation guards with specific Width/Height/DataLength values.
    private static HostResponse MalformedFrameHost(
        int width, int height, int dataLength, int colorType = (int)BitmapColorType.RgbaF16)
    {
        return (request, _) => ProvideFrame(request, width, height, dataLength, colorType);
    }

    // Like the real host, answers with a CancelEncode whose id differs from the request's.
    private static HostResponse FreshIdCancelingHost()
    {
        // req.Id + 1_000_000 is guaranteed distinct from the in-flight request id, mirroring a
        // CancelEncode minted from a separate id sequence on the host side.
        return (request, _) => IpcMessage.CreateSimple(request.Id + 1_000_000, MessageType.CancelEncode);
    }

    // Fails the first request for frame 0 with a mismatched DataLength and serves the rest, recording frame indices.
    private static HostResponse Frame0BadDataLengthOnceHost(List<long> received, object gate)
    {
        bool frame0Failed = false;
        return (request, buffers) =>
        {
            long frameIndex = request.GetPayload<RequestFrameMessage>()!.FrameIndex;
            lock (gate)
                received.Add(frameIndex);

            if (frameIndex != 0 || frame0Failed)
                return ServeFrame(request, buffers);

            // Oversized DataLength would overrun the 1x1 RgbaF16 destination if not rejected.
            frame0Failed = true;
            return ProvideFrame(request, width: 1, height: 1, FrameDataLength * 2);
        };
    }

    // Fails the first request for frame 1 with an error response (so the provider's
    // prefetch task faults) and answers every other request — including the second frame 1 request —
    // normally. Lets a test prove a faulted prefetch is not pinned and a retry recovers.
    private static HostResponse PrefetchFaultsOnceHost()
    {
        bool frame1Faulted = false;
        return (request, buffers) =>
        {
            if (request.GetPayload<RequestFrameMessage>()!.FrameIndex == 1 && !frame1Faulted)
            {
                frame1Faulted = true;
                return IpcMessage.CreateError(request.Id, "injected prefetch failure");
            }

            return ServeFrame(request, buffers);
        };
    }

    [Test]
    public async Task ReadNextFrame_ReturnsTheFramesInOrder_ThenNull()
    {
        var received = new List<long>();
        var gate = new object();
        await using var host = new FakeHost(FrameServingHost(received, gate));
        var provider = new IpcFrameProvider(host.Connection, host.Buffers, frameCount: 3, frameRate: new Rational(30, 1), sourceWidth: 1, sourceHeight: 1);

        var signatures = new List<long>();
        while (await provider.ReadNextFrame() is { } frame)
        {
            using (frame)
                signatures.Add(ReadFrameSignature(frame));
        }

        long[] requests;
        lock (gate)
            requests = received.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(signatures, Is.EqualTo(new[] { 0L, 1L, 2L }));
            Assert.That(requests, Is.EqualTo(new[] { 0L, 1L, 2L }), "each frame is requested once, and none past the last");
        });
    }

    [Test]
    public async Task ReadNextFrame_WhenWorkerReportsBgra8888Frame_ReturnsBgra8888Bitmap()
    {
        await using var host = new FakeHost(MalformedFrameHost(
            width: 1, height: 1, dataLength: Bgra8888BytesPerPixel,
            colorType: (int)BitmapColorType.Bgra8888));
        var provider = new IpcFrameProvider(host.Connection, host.Buffers, frameCount: 1, frameRate: new Rational(30, 1), sourceWidth: 1, sourceHeight: 1);

        using Bitmap bitmap = (await provider.ReadNextFrame())!;

        Assert.Multiple(() =>
        {
            Assert.That(bitmap.ColorType, Is.EqualTo(BitmapColorType.Bgra8888));
            Assert.That(bitmap.ColorSpace, Is.EqualTo(BitmapColorSpace.Srgb));
            Assert.That(bitmap.BytesPerPixel, Is.EqualTo(Bgra8888BytesPerPixel));
            Assert.That(bitmap.ByteCount, Is.EqualTo(Bgra8888BytesPerPixel));
        });
    }

    // Two 8-byte formats share the same byte width; the color type must be honored so an
    // integer Rgba16161616 frame is not rebuilt as half-float RgbaF16 (which would corrupt colors).
    [Test]
    public async Task ReadNextFrame_WhenWorkerReportsRgba16161616_KeepsTheIntegerFormat()
    {
        await using var host = new FakeHost(MalformedFrameHost(
            width: 1, height: 1, dataLength: RgbaF16BytesPerPixel,
            colorType: (int)BitmapColorType.Rgba16161616));
        var provider = new IpcFrameProvider(host.Connection, host.Buffers, frameCount: 1, frameRate: new Rational(30, 1), sourceWidth: 1, sourceHeight: 1);

        using Bitmap bitmap = (await provider.ReadNextFrame())!;

        Assert.Multiple(() =>
        {
            Assert.That(bitmap.ColorType, Is.EqualTo(BitmapColorType.Rgba16161616));
            Assert.That(bitmap.ColorSpace, Is.EqualTo(BitmapColorSpace.Srgb));
        });
    }

    // Float frames are Beutl's linear render-target output whatever their channel layout, while integer frames, HDR
    // ones included, are sRGB-encoded, so the color space has to follow the explicit color type.
    [TestCase(BitmapColorType.RgbaF16, 8, true)]
    [TestCase(BitmapColorType.RgF16, 4, true)]
    [TestCase(BitmapColorType.RgbF16F16F16x, 8, true)]
    [TestCase(BitmapColorType.RF16, 2, true)]
    [TestCase(BitmapColorType.R16Unorm, 2, false)]
    [TestCase(BitmapColorType.Bgra10101010XR, 8, false)]
    public async Task ReadNextFrame_WhenWorkerReportsExplicitColorType_ReadsFloatFramesAsLinear(
        BitmapColorType colorType, int bytesPerPixel, bool linear)
    {
        await using var host = new FakeHost(MalformedFrameHost(
            width: 1, height: 1, dataLength: bytesPerPixel, colorType: (int)colorType));
        var provider = new IpcFrameProvider(host.Connection, host.Buffers, frameCount: 1, frameRate: new Rational(30, 1), sourceWidth: 1, sourceHeight: 1);

        using Bitmap bitmap = (await provider.ReadNextFrame())!;

        Assert.Multiple(() =>
        {
            Assert.That(bitmap.ColorType, Is.EqualTo(colorType));
            Assert.That(bitmap.ColorSpace,
                Is.EqualTo(linear ? BitmapColorSpace.LinearSrgb : BitmapColorSpace.Srgb));
        });
    }

    // A proxy's frames come straight from the decoder, in the video's color space, which the message names. Read as
    // sRGB, a BT.709 video's proxy lost its curve and an HDR one its range (#4291).
    [TestCase(BitmapColorType.Bgra8888, 4, false)]
    [TestCase(BitmapColorType.Rgba16161616, 8, true)]
    public async Task ReadNextFrame_ReadsTheFrameInTheColorSpaceItsMessageNames(
        BitmapColorType colorType, int bytesPerPixel, bool hdr)
    {
        BitmapColorSpace colorSpace = hdr
            ? BitmapColorSpaceMapping.BuildHdrColorSpace(BitmapColorTransfer.Pq, BitmapColorPrimaries.Rec2020)
            : BitmapColorSpaceMapping.BuildTargetColorSpace(BitmapColorTransfer.Bt709, BitmapColorPrimaries.Bt709);
        (float[] transferFn, float[] toXyzD50) = IpcColorSpace.ToArrays(colorSpace);
        await using var host = new FakeHost((request, _) => IpcMessage.Create(request.Id, MessageType.ProvideFrame,
            new ProvideFrameMessage
            {
                Width = 1,
                Height = 1,
                DataLength = bytesPerPixel,
                ColorType = (int)colorType,
                TransferFn = transferFn,
                ToXyzD50 = toXyzD50,
            }));
        var provider = new IpcFrameProvider(host.Connection, host.Buffers, frameCount: 1, frameRate: new Rational(30, 1), sourceWidth: 1, sourceHeight: 1);

        using Bitmap bitmap = (await provider.ReadNextFrame())!;

        Assert.Multiple(() =>
        {
            Assert.That(bitmap.ColorType, Is.EqualTo(colorType));
            Assert.That(bitmap.ColorSpace, Is.EqualTo(colorSpace));
            Assert.That(bitmap.ColorSpace, Is.Not.EqualTo(BitmapColorSpace.Srgb));
        });
    }

    // The DataLength/Capacity guards use the color type's width: a 4-byte DataLength for an 8-byte
    // Rgba16161616 frame must be rejected, not allocate/read a wider bitmap.
    [Test]
    public async Task ReadNextFrame_DataLengthNarrowerThanTheColorType_Throws()
    {
        await using var host = new FakeHost(MalformedFrameHost(
            width: 1, height: 1, dataLength: Bgra8888BytesPerPixel,
            colorType: (int)BitmapColorType.Rgba16161616));
        var provider = new IpcFrameProvider(host.Connection, host.Buffers, frameCount: 1, frameRate: new Rational(30, 1), sourceWidth: 1, sourceHeight: 1);

        Assert.That(async () => await provider.ReadNextFrame(),
            Throws.TypeOf<InvalidOperationException>(),
            "the color type's real 8 bytes/pixel must be used, so a 4-byte DataLength is a mismatch");
    }

    [TestCase(FrameDataLength * 2)]
    [TestCase(FrameDataLength / 2)]
    [TestCase(0)]
    public async Task ReadNextFrame_WhenWorkerReportsMismatchedDataLength_Throws(int dataLength)
    {
        await using var host = new FakeHost(MalformedFrameHost(width: 1, height: 1, dataLength: dataLength));
        // frameCount 1 makes frame 0 the last frame, so no prefetch is armed and nothing dangles.
        var provider = new IpcFrameProvider(host.Connection, host.Buffers, frameCount: 1, frameRate: new Rational(30, 1), sourceWidth: 1, sourceHeight: 1);

        Assert.That(async () => await provider.ReadNextFrame(),
            Throws.TypeOf<InvalidOperationException>(),
            "a DataLength that does not match the bitmap allocation must be rejected, not copied");
    }

    // The color type is no longer inferred from the byte width, so a frame without a valid one is refused.
    [TestCase(-1)]
    [TestCase(999)]
    public async Task ReadNextFrame_WhenFrameHasNoValidColorType_Throws(int colorType)
    {
        await using var host = new FakeHost(MalformedFrameHost(
            width: 1, height: 1, dataLength: Bgra8888BytesPerPixel, colorType: colorType));
        var provider = new IpcFrameProvider(host.Connection, host.Buffers, frameCount: 1, frameRate: new Rational(30, 1), sourceWidth: 1, sourceHeight: 1);

        Assert.That(async () => await provider.ReadNextFrame(),
            Throws.TypeOf<InvalidOperationException>()
                .With.Message.Contains("no valid color type"));
    }

    [TestCase(0, 1)]
    [TestCase(1, 0)]
    public async Task ReadNextFrame_WhenFrameDimensionsAreNonPositive_Throws(int width, int height)
    {
        // DataLength 0 matches a zero-area frame's expected size, so only an explicit dimension guard
        // rejects it — without one the provider would hand back an empty bitmap instead of throwing.
        await using var host = new FakeHost(MalformedFrameHost(width, height, dataLength: 0));
        var provider = new IpcFrameProvider(host.Connection, host.Buffers, frameCount: 1, frameRate: new Rational(30, 1), sourceWidth: 1, sourceHeight: 1);

        Assert.That(async () => await provider.ReadNextFrame(),
            Throws.TypeOf<InvalidOperationException>(),
            "a frame with a non-positive dimension must be rejected, not turned into an empty bitmap");
    }

    [Test]
    public async Task ReadNextFrame_WhenFrameExceedsBufferCapacity_ThrowsBeforeAllocating()
    {
        // 32x32 RgbaF16 = 8192 bytes > BufferCapacity (4096). The DataLength guard passes (8192 == the
        // 32x32 RgbaF16 size), so the capacity guard must reject the frame BEFORE the native bitmap is
        // allocated — otherwise a malformed/huge frame would trigger the large allocation only to fail
        // later in Read.
        const int oversizedDataLength = 32 * 32 * RgbaF16BytesPerPixel; // 8192 > BufferCapacity 4096
        await using var host = new FakeHost(MalformedFrameHost(width: 32, height: 32, dataLength: oversizedDataLength));
        // Negotiated source is 32x32 so the frame passes the dimension guard and the capacity guard is
        // what rejects it (the 32x32 RgbaF16 frame exceeds the 4096-byte buffer).
        var provider = new IpcFrameProvider(
            host.Connection, host.Buffers, frameCount: 1, frameRate: new Rational(30, 1), sourceWidth: 32, sourceHeight: 32);

        Assert.That(async () => await provider.ReadNextFrame(),
            Throws.TypeOf<InvalidOperationException>(),
            "a frame larger than the shared buffer must be rejected by the pre-allocation capacity guard");

        // The rejected render must not count as a completed frame (FramesRendered++ runs only
        // after BuildBitmap succeeds).
        Assert.That(provider.FramesRendered, Is.EqualTo(0),
            "a render rejected before allocation must not count as a completed frame");
    }

    [Test]
    public async Task ReadNextFrame_WhenFrameDimensionsExceedNegotiatedSource_Throws()
    {
        // A 2x1 BGRA frame clears the DataLength and capacity guards but would overrun the encoder's 1x1 MediaFrame.
        await using var host = new FakeHost(MalformedFrameHost(
            width: 2, height: 1, dataLength: 2 * 1 * Bgra8888BytesPerPixel,
            colorType: (int)BitmapColorType.Bgra8888));
        var provider = new IpcFrameProvider(
            host.Connection, host.Buffers, frameCount: 1, frameRate: new Rational(30, 1), sourceWidth: 1, sourceHeight: 1);

        Assert.That(async () => await provider.ReadNextFrame(),
            Throws.TypeOf<InvalidOperationException>(),
            "a frame with more pixels than the negotiated source must be rejected, not copied into the fixed frame");
        Assert.That(provider.FramesRendered, Is.EqualTo(0));
    }

    [Test]
    public async Task ReadNextFrame_WhenValidationFails_DoesNotArmPrefetch()
    {
        // A frame that fails the DataLength guard must not arm a prefetch, so the retry asks for frame 0 again.
        var received = new List<long>();
        var gate = new object();
        await using var host = new FakeHost(Frame0BadDataLengthOnceHost(received, gate));
