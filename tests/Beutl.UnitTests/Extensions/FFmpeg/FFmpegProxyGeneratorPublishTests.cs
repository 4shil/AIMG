using Beutl.Extensions.FFmpeg;
using Beutl.Extensions.FFmpeg.Encoding;
using Beutl.Extensions.FFmpeg.Proxy;
using Beutl.FFmpegIpc;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Proxy;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Extensions.FFmpeg;

[TestFixture]
public sealed class FFmpegProxyGeneratorPublishTests
{
    // A hard-coded H.264 level (4.0) rejects legal high-FPS proxies — a 4K60 source encodes a
    // 1080p60 proxy that exceeds level 4.0's macroblock rate. No level is set so libx264 picks one.
    [Test]
    public void Configure_DoesNotForceH264Level()
    {
        var controller = new FFmpegEncodingControllerProxy(
            Path.Combine(ProxyTestScope.CreateRoot(), "proxy.mp4"), new FFmpegEncodingSettings());
        var videoInfo = new VideoStreamInfo("h264", numFrames: 60, new PixelSize(3840, 2160), new Rational(60, 1));

        FFmpegProxyGenerator.Configure(controller, videoInfo, new PixelSize(1920, 1080), ProxyPreset.Half);

        Assert.That(controller.VideoSettings.Options.Value.Any(o => o.Name.Value == "level"), Is.False);
    }

    [Test]
    public void IsAvailable_RemainsFalseDuringVerification()
    {
        FFmpegLibraryState.MarkInstalled();
        var generator = new FFmpegProxyGenerator(new TransitionRecordingStore(ProxyTestScope.CreateRoot()), new Beutl.Media.Decoding.DecoderRegistry(new()));

        try
        {
            Assert.That(generator.IsAvailable, Is.True);

            FFmpegLibraryState.MarkVerificationStarted();

            Assert.That(generator.IsAvailable, Is.False,
                "proxy generation must stay paused while FFmpeg installation is being verified");
        }
        finally
        {
            FFmpegLibraryState.MarkInstalled();
        }
    }

    // An animated APNG/GIF/WebP is exposed as multi-frame video by the animated-image readers, so the
    // extension guard must not reject it before opening a reader; only genuinely single-frame formats
    // (jpg/bmp/tiff) are skipped up front, and stillness for the animatable containers is decided later
    // by frame count.
    [TestCase("clip.gif", false, true)]
    [TestCase("clip.webp", false, true)]
    [TestCase("clip.png", false, true)]
    [TestCase("clip.apng", false, true)]
    [TestCase("photo.jpg", true, false)]
    [TestCase("photo.jpeg", true, false)]
    [TestCase("photo.bmp", true, false)]
    [TestCase("photo.tif", true, false)]
    [TestCase("photo.tiff", true, false)]
    [TestCase("movie.mov", false, false)]
    [TestCase("movie.mp4", false, false)]
    public void ImageClassification_SplitsAlwaysStillFromAnimatable(string fileName, bool alwaysStill, bool animatable)
    {
        Assert.Multiple(() =>
        {
            Assert.That(FFmpegProxyGenerator.IsAlwaysStillImage(fileName), Is.EqualTo(alwaysStill));
            Assert.That(FFmpegProxyGenerator.IsAnimatableImage(fileName), Is.EqualTo(animatable));
        });
    }

    [Test]
    public async Task MoveWithRetryAsync_RetriesTransientFailuresThenSucceeds()
    {
        string root = ProxyTestScope.CreateRoot();
        string source = Path.Combine(root, "src.mp4");
        string dest = Path.Combine(root, "dst.mp4");
        File.WriteAllBytes(source, [1, 2, 3, 4]);
        int attempts = 0;

        await FFmpegProxyGenerator.MoveWithRetryAsync(
            source,
            dest,
            CancellationToken.None,
            moveAttempt: (s, d) =>
            {
                attempts++;
                if (attempts < 3)
                    return false;
                File.Move(s, d, overwrite: true);
                return true;
            },
            maxAttempts: 5,
            retryDelay: TimeSpan.FromMilliseconds(1));

        Assert.Multiple(() =>
        {
            Assert.That(attempts, Is.EqualTo(3), "the first two transient failures must be retried");
            Assert.That(File.Exists(dest), Is.True);
            Assert.That(File.Exists(source), Is.False);
        });
    }

    [Test]
    public async Task MoveWithRetryAsync_WhenAlwaysFails_ThrowsIOExceptionAfterMaxAttempts()
    {
        string root = ProxyTestScope.CreateRoot();
        string source = Path.Combine(root, "src.mp4");
        string dest = Path.Combine(root, "dst.mp4");
        File.WriteAllBytes(source, [1, 2, 3, 4]);
        int attempts = 0;

        await Assert.ThrowsAsync<IOException>(async () =>
            await FFmpegProxyGenerator.MoveWithRetryAsync(
                source,
                dest,
                CancellationToken.None,
                moveAttempt: (_, _) =>
                {
                    attempts++;
                    return false;
                },
                maxAttempts: 3,
                retryDelay: TimeSpan.FromMilliseconds(1)));

        Assert.Multiple(() =>
        {
            Assert.That(attempts, Is.EqualTo(3), "must give up after maxAttempts");
            Assert.That(File.Exists(source), Is.True, "source must remain when the move never succeeds");
            Assert.That(File.Exists(dest), Is.False);
        });
    }

    [Test]
    public async Task MoveWithRetryAsync_WhenDelegateThrowsIOException_RetriesAndRethrowsLastError()
    {
        string root = ProxyTestScope.CreateRoot();
        string source = Path.Combine(root, "src.mp4");
        string dest = Path.Combine(root, "dst.mp4");
        File.WriteAllBytes(source, [1, 2, 3, 4]);
        int attempts = 0;
        IOException thrown0 = new("share violation 0");
        IOException thrown1 = new("share violation 1");

        IOException ex = (await Assert.ThrowsAsync<IOException>(async () =>
            await FFmpegProxyGenerator.MoveWithRetryAsync(
                source,
                dest,
                CancellationToken.None,
                moveAttempt: (_, _) =>
                {
                    attempts++;
                    throw attempts == 1 ? thrown0 : thrown1;
                },
                maxAttempts: 2,
                retryDelay: TimeSpan.FromMilliseconds(1))))!;

        Assert.Multiple(() =>
        {
            Assert.That(attempts, Is.EqualTo(2));
            Assert.That(ex, Is.SameAs(thrown1), "the last thrown IOException must be rethrown after exhausting attempts");
            Assert.That(File.Exists(source), Is.True);
        });
    }

    [Test]
    public async Task MoveWithRetryAsync_PropagatesOperationCanceledExceptionFromDelegate()
    {
        string root = ProxyTestScope.CreateRoot();
        string source = Path.Combine(root, "src.mp4");
        string dest = Path.Combine(root, "dst.mp4");
        File.WriteAllBytes(source, [1, 2, 3, 4]);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await FFmpegProxyGenerator.MoveWithRetryAsync(
                source,
                dest,
                cts.Token,
                moveAttempt: (_, _) => throw new OperationCanceledException(cts.Token)));
    }

    [Test]
    public async Task MoveWithRetryAsync_RespectsCancellationDuringRetryDelay()
    {
        string root = ProxyTestScope.CreateRoot();
        string source = Path.Combine(root, "src.mp4");
        string dest = Path.Combine(root, "dst.mp4");
        File.WriteAllBytes(source, [1, 2, 3, 4]);
        using var cts = new CancellationTokenSource();
        int attempts = 0;

        // Task.Delay(delay, ct) throws TaskCanceledException (a derived OperationCanceledException),
        // so accept the base type or any derived type.
        await Assert.CatchAsync<OperationCanceledException>(async () =>
            await FFmpegProxyGenerator.MoveWithRetryAsync(
                source,
                dest,
                cts.Token,
                moveAttempt: (_, _) =>
                {
                    attempts++;
                    cts.Cancel();
                    return false;
                },
                maxAttempts: 5,
                retryDelay: TimeSpan.FromMilliseconds(50)));

        Assert.That(attempts, Is.EqualTo(1), "the retry delay after the first failure must observe the canceled token and stop");
    }

    [Test]
    public async Task MoveWithRetryAsync_PreCanceledToken_ThrowsBeforeFirstAttempt()
    {
        string root = ProxyTestScope.CreateRoot();
        string source = Path.Combine(root, "src.mp4");
        string dest = Path.Combine(root, "dst.mp4");
        File.WriteAllBytes(source, [1, 2, 3, 4]);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        int attempts = 0;

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await FFmpegProxyGenerator.MoveWithRetryAsync(
                source,
                dest,
                cts.Token,
                moveAttempt: (_, _) =>
                {
                    attempts++;
                    return true;
                }));

        Assert.That(attempts, Is.EqualTo(0), "a pre-canceled token must fail fast before invoking the delegate");
    }

    [Test]
    public async Task PublishAsync_CancelDuringMove_DeletesMovedArtifactAndDoesNotRegister()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new CountingStore(root, failuresBeforeSuccess: 0);
        var generator = new FFmpegProxyGenerator(store, new Beutl.Media.Decoding.DecoderRegistry(new()));
        string source = Path.Combine(root, "src.mov");
        File.WriteAllBytes(source, [1, 2, 3, 4]);
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(source);
        string tempPath = Path.Combine(root, "tmp.mov");
        string finalPath = Path.Combine(root, "hash", "quarter.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        File.WriteAllBytes(tempPath, [9, 9, 9, 9, 9]);
        var job = new ProxyJob(fingerprint, ProxyPreset.Quarter);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await generator.PublishAsync(
                tempPath,
                finalPath,
                job,
                "hash/quarter.mp4",
                new PixelSize(64, 48),
                new PixelSize(32, 24),
                cts.Token,
                moveAttempt: (s, d) =>
                {
                    File.Move(s, d, overwrite: true);
                    cts.Cancel();
                    return true;
                }));

        Assert.Multiple(() =>
        {
            Assert.That(File.Exists(finalPath), Is.False, "the moved artifact must be cleaned up so it is not left as an orphan claiming to be the proxy");
            Assert.That(store.RegisterAttempts, Is.EqualTo(0), "a cancel after the move must not register the proxy");
            Assert.That(store.LastRegistered, Is.Null);
        });
    }

    [Test]
    public async Task PublishAsync_RetriesTransientMoveFailureThenRegisters()
    {
        string root = ProxyTestScope.CreateRoot();
        var store = new CountingStore(root, failuresBeforeSuccess: 0);
        var generator = new FFmpegProxyGenerator(store, new Beutl.Media.Decoding.DecoderRegistry(new()));
        string source = Path.Combine(root, "src.mov");
        File.WriteAllBytes(source, [1, 2, 3, 4]);
        ProxyFingerprint fingerprint = ProxyFingerprint.FromFile(source);
        string tempPath = Path.Combine(root, "tmp.mov");
        string finalPath = Path.Combine(root, "hash", "quarter.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
        File.WriteAllBytes(tempPath, [9, 9, 9, 9, 9]);
        var job = new ProxyJob(fingerprint, ProxyPreset.Quarter);
        int attempts = 0;

        await Assert.DoesNotThrowAsync(async () =>
            await generator.PublishAsync(
                tempPath,
                finalPath,
                job,
                "hash/quarter.mp4",
                new PixelSize(64, 48),
                new PixelSize(32, 24),
                CancellationToken.None,
                moveAttempt: (s, d) =>
                {
                    attempts++;
                    if (attempts < 2)
                        return false;
                    File.Move(s, d, overwrite: true);
                    return true;
                }));

        Assert.Multiple(() =>
        {
            Assert.That(attempts, Is.EqualTo(2), "the transient move failure must be retried");
            Assert.That(File.Exists(finalPath), Is.True);
            Assert.That(store.RegisterAttempts, Is.EqualTo(1), "the proxy must be registered once the move succeeds");
            Assert.That(store.LastRegistered, Is.Not.Null);
        });
    }

    [Test]
    public async Task PublishAsync_ExistingDestination_DoesNotOverwriteOrRegister()
