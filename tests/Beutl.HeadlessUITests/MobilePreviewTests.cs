using System.Buffers.Binary;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Beutl.Api;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Editor.Components.PreviewSettingsTab.ViewModels;
using Beutl.Editor.Models;
using Beutl.Editor.Services;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.PreviewStreaming;
using Beutl.RemoteControl;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Beutl.HeadlessUITests;

[NonParallelizable]
public sealed class MobilePreviewTests
{
    [TestCase(6)]
    [TestCase(8)]
    public void SampleAudio_FoldsCenterAndSurrounds(int channels)
    {
        var input = new float[960 * channels];
        for (int i = 0; i < 960; i++)
        {
            input[i * channels + 2] = 0.25f;
            input[i * channels + 4] = 0.125f;
        }
        var snapshot = new Beutl.Editor.Models.AudioFrameSnapshot(input, 48000, channels, MediaTime.Zero) { PlaybackId = 7 };
        var output = new float[960 * 2];
        Assert.That(MobilePreviewServer.SampleAudio([snapshot], 7, 0, output), Is.True);
        var matrix = AudioChannelMatrix.Create(AudioChannelLayout.GetDefault(channels), AudioChannelLayout.Stereo);
        Assert.That(output[0], Is.EqualTo(0.25f * matrix.GetCoefficient(0, 2) + 0.125f * matrix.GetCoefficient(0, 4)));
        Assert.That(output[1], Is.EqualTo(0.25f * matrix.GetCoefficient(1, 2)));
    }

    [TestCase(600, "10:00")]
    [TestCase(59.1, "1:00")]
    [TestCase(0.1, "0:01")]
    [TestCase(0, null)]
    [TestCase(-1, null)]
    public void Pairing_expiry_uses_remaining_time_across_midnight(double remainingSeconds, string? remaining)
    {
        var expires = new DateTimeOffset(2026, 10, 28, 0, 0, 0, TimeSpan.FromHours(9));
        var now = expires.ToUniversalTime().AddSeconds(-remainingSeconds);
        string expected = remaining is null ? Beutl.Language.Strings.MobilePreviewCodeExpired
            : string.Format(Beutl.Language.Strings.MobilePreviewExpires, remaining);
        Assert.That(MobilePreviewTabViewModel.FormatExpiry(expires, now), Is.EqualTo(expected));
    }

    [AvaloniaTest]
    public async Task Pairing_expiry_updates_while_sharing_and_renewing_the_code_resets_it()
    {
        await using var host = await RelayHost.StartAsync();
        var (_, _, editor) = await TestShell.OpenNewSceneAsync("mobile-preview-expiry");
        var mobile = new MobilePreviewTabViewModel(editor);
        var view = new MobilePreviewTabView { DataContext = mobile };
        var owner = new Window { Content = view, Width = 300, Height = 420 };
        try
        {
            owner.Show();
            Assert.That(editor.OpenToolTab(mobile), Is.True);
            await mobile.StartSharingAsync(host.Session);
            await host.AcceptAsync();
            string initialExpiry = mobile.Expiry.Value;
            Assert.That(mobile.Expiry.Value, Is.Not.EqualTo(Beutl.Language.Strings.MobilePreviewCodeExpired));
            await HeadlessTestHelpers.WaitUntilAsync(() => mobile.Expiry.Value != initialExpiry);
            await mobile.StopSharingAsync();
            await mobile.StartSharingAsync(host.Session with { CodeExpires = DateTimeOffset.UtcNow.AddSeconds(-1) });
            var relay = await host.AcceptAsync();
            HeadlessTestHelpers.Render();
            Assert.That(view.FindControl<Avalonia.Controls.TextBlock>("ExpiryText")!.Text, Is.EqualTo(Beutl.Language.Strings.MobilePreviewCodeExpired));
            HeadlessCapture.SaveIfRequested(owner, nameof(MobilePreviewTests), "desktop-code-expired");

            mobile.RenewCode();
            Assert.That(mobile.Expiry.Value, Is.EqualTo(string.Format(Beutl.Language.Strings.MobilePreviewExpires, "10:00")));
            var pairing = await ReadMessage(relay, m => m.GetProperty("type").GetString() == "pairing");
            Assert.That(pairing.GetProperty("expires").GetInt64(), Is.EqualTo(mobile.Server!.CodeExpires.ToUnixTimeMilliseconds()));
            HeadlessTestHelpers.Render();
            HeadlessCapture.SaveIfRequested(owner, nameof(MobilePreviewTests), "desktop-code-renewed");
        }
        finally
        {
            editor.CloseToolTab(mobile);
            await mobile.StopSharingAsync();
            owner.Close();
            await TestReset.ResetShellAsync();
        }
    }

    [Test]
    public async Task Signaling_clients_keep_only_the_latest_bitmap_and_disconnect_releases_it()
    {
        await using var host = await RelayHost.StartAsync();
        await using var server = await MobilePreviewServer.StartAsync(host.Session);
        using var red = SolidFrame(255, 0, 0);
        server.Publish(red, UIToneMappingOperator.None, 0, false);
        Assert.That(red.RefCount, Is.EqualTo(1));
        var socket = await host.AcceptAsync();
        await Roster(socket, ["one"]);
        await WaitUntil(() => server.GetClients().Length == 1);
        string id = server.GetClients().Single().Id;
        int released = 0;
        for (int i = 0; i < 100; i++)
        {
            using var transient = Ref<Bitmap>.Create(new Bitmap(16, 16), () => Interlocked.Increment(ref released));
            server.Publish(transient, UIToneMappingOperator.None, 0, true);
        }
        using var blue = SolidFrame(0, 0, 255);
        server.Publish(blue, UIToneMappingOperator.None, 0, false);
        await WaitUntil(() => Volatile.Read(ref released) == 100);
        Assert.That(blue.RefCount, Is.GreaterThanOrEqualTo(2));
        server.Disconnect(id);
        await Roster(socket, []);
        await WaitUntil(() => server.GetClients().Length == 0 && blue.RefCount == 1);
        Assert.That(server.GetDevices(), Is.Empty);
    }

    [Test]
    public async Task Relay_keeps_other_viewers_alive_after_malformed_signals_and_lists_offline_devices()
    {
        await using var host = await RelayHost.StartAsync();
        await using var server = await MobilePreviewServer.StartAsync(host.Session);
        var relay = await host.AcceptAsync();
        Task Send(object message) => SendMessage(relay, message);
        var devices = new[] { new { id = "one", address = "Phone 1" }, new { id = "two", address = "Phone 2" } };
        await Send(new { clients = devices, paired = devices });
        await WaitUntil(() => server.GetClients().Length == 2);
        Assert.That(server.GetDevices().All(d => d.Connected), Is.True);
        for (int i = 0; i < 1000; i++) server.PublishPlayback(true, i / 10.0, 0, 120, 30, true);
        server.RenewPairingCode();
        var pairing = await ReadMessage(relay, _ => true);
        Assert.That(pairing.GetProperty("type").GetString(), Is.EqualTo("pairing"),
            "Frequent playback updates must never enter the billed relay, even before WebRTC is ready.");
        Assert.That(pairing.GetProperty("code").GetString(), Is.EqualTo(server.PairingCode));

        server.ControlRequested = (id, _, _) => Task.FromResult(id == "two");
        foreach (string message in new[] { "null", "[]", "{\"type\":false}", "{\"type\":\"offer\"}",
                     "{\"type\":\"offer\",\"sdp\":17}", "{\"type\":\"candidate\"}",
                     "{\"type\":\"offer\",\"sdp\":\"invalid SDP\",\"hdr\":\"false\"}",
                     "{\"type\":\"candidate\",\"candidate\":{\"candidate\":17}}" })
            await Send(new { type = "signal", id = "one", signal = JsonSerializer.Deserialize<JsonElement>(message) });

        Task Offer(string id, string connectionId, object iceServers) => Send(new
        {
            type = "signal",
            id,
            signal = new { type = "offer", connectionId, sdp = PreviewTransportTests.Offer, iceServers }
        });
        async Task AssertAnswer(string connectionId)
        {
            var answer = await ReadSignal(relay, m => m.GetProperty("type").GetString() == "answer"
                && m.GetProperty("connectionId").GetString() == connectionId);
            Assert.That(answer.GetProperty("sdp").GetString(), Does.Contain("a=rtpmap:98 VP8/90000"));
            Assert.That(answer.GetProperty("hdr").GetBoolean(), Is.False);
        }
        await Offer("two", "connected", Array.Empty<PreviewIceServer>());
        await AssertAnswer("connected");
        foreach (string ice in new[] { "{}", "null", "[null]", "[{}]", "[{\"urls\":null}]", "[{\"urls\":[null]}]", "[{\"urls\":[17]}]" })
        {
            await Offer("one", "malformed", JsonSerializer.Deserialize<JsonElement>(ice));
            var error = await ReadSignal(relay, m => m.GetProperty("type").GetString() == "error"
                && m.GetProperty("connectionId").GetString() == "malformed");
            Assert.That(error.GetProperty("message").GetString(), Is.EqualTo("negotiation-failed"));
        }
        foreach (object candidate in new object[] { new { candidate = 17 }, "invalid", new { candidate = "" } })
            await Send(new { type = "signal", id = "two", signal = new { type = "candidate", connectionId = "connected", candidate } });
        await Offer("one", "recovered", Array.Empty<PreviewIceServer>());
        await AssertAnswer("recovered");
        await Send(new { type = "signal", id = "two", signal = new { type = "control", requestId = 1, action = "play" } });
        var result = await ReadMessage(relay, m => m.GetProperty("type").GetString() == "signal"
            && m.GetProperty("signal").GetProperty("type").GetString() == "control-result");
        Assert.That(result.GetProperty("id").GetString(), Is.EqualTo("two"));
        Assert.That(result.GetProperty("signal").GetProperty("ok").GetBoolean(), Is.True);

        await Send(new { clients = devices[1..], paired = devices });
        await WaitUntil(() => server.GetClients().Length == 1);
        Assert.That(server.GetDevices().Single(d => d.Id == "one").Connected, Is.False);
        server.Disconnect("one");
        var disconnect = await ReadMessage(relay, m => m.GetProperty("type").GetString() == "disconnect");
        Assert.That(disconnect.GetProperty("id").GetString(), Is.EqualTo("one"));
        await Send(new { clients = devices[1..], paired = devices[1..] });
        await WaitUntil(() => server.GetDevices().Length == 1);

        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.RelayDisconnected += (_, _) => disconnected.TrySetResult();
        await relay.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Test complete", CancellationToken.None);
        await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(server.GetClients(), Is.Empty);
    }

    [Test]
    public async Task A_viewer_whose_offer_fails_is_no_longer_encoded_for()
    {
        await using var host = await RelayHost.StartAsync();
        await using var server = await MobilePreviewServer.StartAsync(host.Session);
        var relay = await host.AcceptAsync();
        var devices = new[] { new { id = "one", address = "Phone 1" } };
        await SendMessage(relay, new { clients = devices, paired = devices });
        await WaitUntil(() => server.GetClients().Length == 1);

        await SendMessage(relay, new
        {
            type = "signal",
            id = "one",
            signal = new { type = "offer", connectionId = "rejected", sdp = "invalid SDP" }
        });
        var error = await ReadSignal(relay, m => m.GetProperty("type").GetString() == "error"
            && m.GetProperty("connectionId").GetString() == "rejected");
        Assert.That(error.GetProperty("message").GetString(), Is.EqualTo("negotiation-failed"));

        // The encoders pick their profiles, and the audio loop decides whether to run, from these viewers.
        var peers = (Dictionary<string, MobilePreviewServer.Viewer>)typeof(MobilePreviewServer)
            .GetField("_peers", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(server)!;
        await WaitUntil(() => peers.Count == 0);
    }

    [Test]
    public async Task Viewers_keep_whether_their_offer_allows_only_a_turn_relay()
    {
        await using var host = await RelayHost.StartAsync();
        await using var server = await MobilePreviewServer.StartAsync(host.Session);
        var relay = await host.AcceptAsync();
        await Roster(relay, ["one", "two"]);
        await WaitUntil(() => server.GetClients().Length == 2);
        var peers = (Dictionary<string, MobilePreviewServer.Viewer>)typeof(MobilePreviewServer)
            .GetField("_peers", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(server)!;

        foreach (var (id, relayOnly) in new[] { ("one", true), ("two", false) })
            await SendMessage(relay, new
            {
                type = "signal",
                id,
                signal = new { type = "offer", connectionId = id, sdp = PreviewTransportTests.Offer, relayOnly }
            });
        await WaitUntil(() => peers.Count == 2);
        Assert.That(peers["one"], Is.EqualTo(new MobilePreviewServer.Viewer(false, true)));
        Assert.That(peers["two"], Is.EqualTo(new MobilePreviewServer.Viewer(false, false)));
    }

    [Test]
    public async Task A_viewer_that_asks_for_less_never_lowers_what_another_viewer_gets()
    {
        await using var host = await RelayHost.StartAsync();
        await using var server = await MobilePreviewServer.StartAsync(host.Session);
        var relay = await host.AcceptAsync();
        await Roster(relay, ["one", "two"]);
        await WaitUntil(() => server.GetClients().Length == 2);
        const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var peers = (Dictionary<string, MobilePreviewServer.Viewer>)typeof(MobilePreviewServer).GetField("_peers", flags)!.GetValue(server)!;
        var keyFrame = typeof(MobilePreviewServer).GetField("_keyFrame", flags)!;
        foreach (string id in new[] { "one", "two" })
            await SendMessage(relay, new
            {
                type = "signal",
                id,
                signal = new { type = "offer", connectionId = id, sdp = PreviewTransportTests.Offer }
            });
        await WaitUntil(() => peers.Count == 2);
        var direct = new MobilePreviewServer.StreamSettings(Relayed: false, Background: false);
        Assert.That(server.Settings, Is.EqualTo(direct));

        // With nothing published, a key frame request stays pending, so it shows when a switch asks for one.
        bool SwitchStartsAgain(string id, RemotePreviewQuality quality)
        {
            keyFrame.SetValue(server, 0);
            server.SetQuality(id, quality);
            return (int)keyFrame.GetValue(server)! == 1;
        }

        foreach (var less in new[] { RemotePreviewQuality.Reduced, RemotePreviewQuality.Background })
        {
            Assert.That(SwitchStartsAgain("one", less), Is.False, "nothing the viewers get changed");
            Assert.That(server.Settings, Is.EqualTo(direct), "the other viewer still shows the preview");
        }

        Assert.That(SwitchStartsAgain("two", RemotePreviewQuality.Reduced), Is.True, "the lower settings start from a key frame");
        Assert.That(server.Settings, Is.EqualTo(direct with { Relayed = true }), "the best that a viewer asks for");
        Assert.That(SwitchStartsAgain("two", RemotePreviewQuality.Background), Is.True);
        Assert.That(server.Settings, Is.EqualTo(direct with { Background = true }));

        Assert.That(SwitchStartsAgain("one", RemotePreviewQuality.Full), Is.True);
        Assert.That(server.Settings, Is.EqualTo(direct), "one viewer back on the preview restores the full settings");
    }

    [TestCase(RemotePreviewQuality.Full, false, 30, 1920, 8_000_000, 12_000_000)]
    [TestCase(RemotePreviewQuality.Full, true, 15, 1280, 2_000_000, 4_000_000)]
    [TestCase(RemotePreviewQuality.Reduced, false, 15, 1280, 2_000_000, 4_000_000)]
    [TestCase(RemotePreviewQuality.Reduced, true, 15, 1280, 2_000_000, 4_000_000)]
    [TestCase(RemotePreviewQuality.Background, false, 4, 640, 250_000, 400_000)]
    [TestCase(RemotePreviewQuality.Background, true, 4, 640, 250_000, 400_000)]
    public async Task Each_quality_picks_its_settings_on_a_direct_and_on_a_relayed_path(RemotePreviewQuality quality, bool relayOnly,
        int frameRate, int width, int bitRate, int hdrBitRate)
    {
        await using var server = MobilePreviewServer.StartDirect("phone", (_, _) => { });
        server.SetQuality("phone", quality);
        await server.SignalAsync("phone", JsonSerializer.SerializeToElement(new
        {
            type = "offer",
            connectionId = "one",
            sdp = PreviewTransportTests.Offer,
            relayOnly
        }), CancellationToken.None);
        var settings = server.Settings;
        using var bitmap = new Bitmap(2560, 1440);
        Assert.Multiple(() =>
        {
            Assert.That(settings.FrameRate, Is.EqualTo(frameRate));
            Assert.That(MobilePreviewServer.FrameSize(bitmap, settings.Relayed, settings.Background).Width, Is.EqualTo(width));
            Assert.That(settings.VideoBitRate(hdr: false), Is.EqualTo(bitRate));
            Assert.That(settings.VideoBitRate(hdr: true), Is.EqualTo(hdrBitRate));
        });
    }

    [Test]
    public void A_background_stream_takes_a_small_picture()
    {
        using var bitmap = new Bitmap(2560, 1440);
        Assert.That(MobilePreviewServer.FrameSize(bitmap, relayed: false, background: true), Is.EqualTo((640, 360)));
        Assert.That(MobilePreviewServer.FrameSize(bitmap, relayed: true, background: true), Is.EqualTo((640, 360)));
    }

    [Test]
    public void Direct_viewers_get_a_larger_picture_than_relayed_ones()
    {
        using var bitmap = new Bitmap(2560, 1440);
        Assert.That(MobilePreviewServer.FrameSize(bitmap, relayed: true), Is.EqualTo((1280, 720)));
        Assert.That(MobilePreviewServer.FrameSize(bitmap, relayed: false), Is.EqualTo((1920, 1080)));
    }

    [Test]
    public void A_paused_frame_is_coded_again_until_enough_frames_follow_its_last_key_frame()
    {
        const int count = MobilePreviewServer.StillRefinement.Count;
        var still = new MobilePreviewServer.StillRefinement();
        // Codes a paused frame for as long as the refinement asks, and returns how often it was coded.
        int Coded(long frame, bool keyFrames = false, bool firstIsKeyFrame = false)
        {
            for (int times = 1; ; times++)
            {
                if (!still.Coded(frame, playing: false, keyFrame: keyFrames || (firstIsKeyFrame && times == 1)))
                    return times;
            }
        }

        Assert.That(still.Coded(1, playing: true, keyFrame: false), Is.False, "Playback keeps sending new frames.");
        Assert.That(Coded(2), Is.EqualTo(count));
        Assert.That(still.Coded(2, playing: false, keyFrame: false), Is.False, "A refined frame is not coded again.");
        Assert.That(Coded(3), Is.EqualTo(count), "A new paused frame starts over.");
        // A key frame, requested or scheduled, falls back to one frame's budget, so the count restarts after it,
        // however often the frame was refined before.
        Assert.That(Enumerable.Range(0, 4).Select(_ => Coded(3, firstIsKeyFrame: true)).ToArray(), Is.All.EqualTo(count));
        // Key frames that keep arriving while a frame is refined cannot make it be coded forever.
        Assert.That(Coded(4, keyFrames: true), Is.EqualTo(count * 3));
        Assert.That(Coded(4, firstIsKeyFrame: true), Is.EqualTo(count), "A key frame asked for after that is refined again.");
    }

    [TestCase(new byte[] { 0x10, 0x02, 0x00 }, false, true)]
    [TestCase(new byte[] { 0x31, 0x02, 0x00 }, false, false)]
    [TestCase(new byte[] { 0x92, 0x49, 0x83 }, true, true)]
    [TestCase(new byte[] { 0x96, 0x00, 0x00 }, true, false)]
    [TestCase(new byte[] { 0x98, 0x00, 0x00 }, true, false)]
    [TestCase(new byte[0], false, false)]
    public void Key_frames_are_read_from_the_first_byte(byte[] data, bool hdr, bool keyFrame)
    {
        // VP8: the frame tag's lowest bit is 0 on a key frame. VP9 profile 2: 10 (marker), 0 1 (profile),
        // then show_existing_frame and frame_type, both 0 on a key frame.
        Assert.That(MobilePreviewServer.IsKeyFrame(data, hdr), Is.EqualTo(keyFrame));
    }

    [TestCase(320, 200, 320, 200, UIToneMappingOperator.None)]
    [TestCase(480, 300, 320, 200, UIToneMappingOperator.None)]
    [TestCase(320, 200, 320, 200, UIToneMappingOperator.ACES)]
    [TestCase(480, 300, 320, 200, UIToneMappingOperator.ACES)]
    public void Converting_a_frame_in_bands_matches_drawing_it_in_one_piece(int width, int height, int targetWidth, int targetHeight,
        UIToneMappingOperator toneMapping)
    {
        using var bitmap = new Bitmap(width, height, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);
        var random = new Random(1);
        // Values up to 4 give the tone mapper highlights to compress.
        foreach (ref var pixel in bitmap.GetPixelSpan<RgbaF16>())
            pixel = new RgbaF16((Half)(random.NextSingle() * 4), (Half)(random.NextSingle() * 4), (Half)(random.NextSingle() * 4), (Half)1);
        // Four bands whatever the processor count, so every machine checks the band edges.
        using var converter = new MobilePreviewServer.FrameConverter(targetWidth, targetHeight, hdr: false, bands: 4);
        byte[] banded = converter.Convert(bitmap, toneMapping, 0);

        using var whole = new SKBitmap(targetWidth, targetHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(whole))
        {
            canvas.Clear(SKColors.Black);
            // The converter skips resampling for a frame already at its size.
            Beutl.Controls.PreviewFrameRenderer.Draw(canvas, bitmap, SKRect.Create(width, height), SKRect.Create(targetWidth, targetHeight),
                width == targetWidth ? Avalonia.Media.Imaging.BitmapInterpolationMode.None : Avalonia.Media.Imaging.BitmapInterpolationMode.HighQuality,
                toneMapping, 0);
        }
        byte[] expected = whole.Bytes;
        Assert.That(banded.Zip(expected, (a, b) => Math.Abs(a - b)).Max(), Is.LessThanOrEqualTo(1));
    }

    [TestCase(1)]
    [TestCase(2)]
    public void Audio_continues_between_low_rate_video_frames_and_stops_on_pause(int frameRate)
    {
        var blocks = new[] { new AudioFrameSnapshot(Enumerable.Repeat(0.25f, 48000 * 2).ToArray(),
            48000, 2, MediaTime.Zero) { PlaybackId = 7 } };
        using var frame = new MobilePreviewServer.PendingFrame(SolidFrame(0, 0, 0), UIToneMappingOperator.None,
            0, true, 0, 7, 0);
        long nextSample = 0;
        var samples = new float[960 * 2];
        for (int packet = 0; packet < 50 / frameRate; packet++)
        {
            Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, frame, packet * 0.02, ref nextSample, samples), Is.True,
                $"Audio packet {packet} between {frameRate} fps frames.");
            Assert.That(samples, Is.All.EqualTo(0.25f));
            nextSample += 960;
        }
        Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, frame with { Playing = false }, 1, ref nextSample, samples), Is.False);
        Assert.That(nextSample, Is.Zero);
        Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, frame with { PlaybackId = 8 }, 1, ref nextSample, samples), Is.False);
    }

    [Test]
    public async Task Republishing_a_frame_preserves_audio_time_but_new_playback_resets_it()
    {
        await using var host = await RelayHost.StartAsync();
        await using var server = await MobilePreviewServer.StartAsync(host.Session);
        var relay = await host.AcceptAsync();
        await Roster(relay, ["one"]);
        await WaitUntil(() => server.GetClients().Length == 1);
        using var image = SolidFrame(0, 0, 0);
        var latest = typeof(MobilePreviewServer).GetField("_latest", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        MobilePreviewServer.PendingFrame Frame() => (MobilePreviewServer.PendingFrame)latest.GetValue(server)!;

        server.Publish(image, UIToneMappingOperator.None, 0, true, 0, 7);
        double clock = Frame().Clock;
        await Task.Delay(100);
        server.Publish(image, UIToneMappingOperator.ACES, 1, true, 0, 7);
        Assert.That(Frame().Clock, Is.EqualTo(clock));
        var samples = Enumerable.Repeat(0.25f, 24000 * 2).Concat(Enumerable.Repeat(0.5f, 24000 * 2)).ToArray();
        var blocks = new[] { new AudioFrameSnapshot(samples, 48000, 2, MediaTime.Zero) { PlaybackId = 7 } };
        long nextSample = (long)((clock + 0.55) * 48000);
        var packet = new float[960 * 2];
        Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, Frame(), clock + 0.55, ref nextSample, packet), Is.True);
        Assert.That(packet, Is.All.EqualTo(0.5f));

        server.Publish(image, UIToneMappingOperator.None, 0, true, 1, 7);
        Assert.That(Frame().Clock, Is.GreaterThan(clock), "A new video frame reanchors the audio timeline.");
        clock = Frame().Clock;
        await Task.Delay(20);
        server.Publish(image, UIToneMappingOperator.None, 0, true, 1, 8);
        Assert.That(Frame().Clock, Is.GreaterThan(clock), "A new playback session must not inherit the old clock.");
        server.PublishStopped();
        clock = Frame().Clock;
        await Task.Delay(20);
        server.Publish(image, UIToneMappingOperator.None, 0, true, 1, 8);
        Assert.That(Frame().Clock, Is.GreaterThan(clock), "Resuming playback must reset the paused clock.");
    }

    [Test]
    public void Audio_selects_the_visible_time_and_playback_and_crosses_block_boundaries()
    {
        var blocks = new[] {
            new AudioFrameSnapshot(Enumerable.Repeat(0.25f, 48000 * 2).ToArray(), 48000, 2, MediaTime.Zero) { PlaybackId = 7 },
            new AudioFrameSnapshot(Enumerable.Repeat(0.5f, 48000 * 2).ToArray(), 48000, 2, MediaTime.FromSeconds(1)) { PlaybackId = 7 },
            new AudioFrameSnapshot(Enumerable.Repeat(-0.25f, 48000 * 2).ToArray(), 48000, 2, MediaTime.Zero) { PlaybackId = 8 }
        };
        var sample = new float[960 * 2];
        Assert.That(MobilePreviewServer.SampleAudio(blocks, 7, 0.99, sample), Is.True);
        Assert.That(sample[0], Is.EqualTo(0.25f));
        Assert.That(sample[^1], Is.EqualTo(0.5f));
        Assert.That(MobilePreviewServer.SampleAudio(blocks, 8, 0, sample), Is.True);
        Assert.That(sample[0], Is.EqualTo(-0.25f));
        Assert.That(MobilePreviewServer.SampleAudio(blocks, 9, 0, sample), Is.False);
    }

    [Test]
    public void Playback_clock_keeps_audio_on_the_playhead_when_a_frame_renders_late()
    {
        var blocks = new[] {
            new AudioFrameSnapshot(Enumerable.Repeat(0.25f, 48000 * 2).ToArray(), 48000, 2, MediaTime.Zero) { PlaybackId = 7 },
            new AudioFrameSnapshot(Enumerable.Repeat(0.5f, 48000 * 2).ToArray(), 48000, 2, MediaTime.FromSeconds(1)) { PlaybackId = 7 }
        };
        // The frame shows time 0, but it was published at clock 0.5 after a slow render.
        using var frame = new MobilePreviewServer.PendingFrame(SolidFrame(0, 0, 0), UIToneMappingOperator.None,
            0, true, 0, 7, 0.5);
        var sample = new float[960 * 2];
        long nextSample = (long)(1.2 * 48000);
        Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, frame, 1.2, ref nextSample, sample, playbackClock: (0, 0)), Is.True);
        Assert.That(sample, Is.All.EqualTo(0.5f), "the elapsed render time does not hold the audio at frame time 0");

        nextSample = (long)(1.2 * 48000);
        Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, frame, 1.2, ref nextSample, sample), Is.True);
        Assert.That(sample, Is.All.EqualTo(0.25f), "without a playback clock the frame's publish time defines the sample");

        // Consecutive packets advance by 960 samples even when timer ticks are 25 ms apart.
        nextSample = 0;
        Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, frame with { Clock = 0 }, 0.976, ref nextSample, sample, playbackClock: (0, 0)), Is.True);
        Assert.That(sample, Is.All.EqualTo(0.25f));
        nextSample += 960;
        Assert.That(MobilePreviewServer.SampleCurrentAudio(blocks, frame with { Clock = 0 }, 1.001, ref nextSample, sample, playbackClock: (0, 0)), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(sample[0], Is.EqualTo(0.25f), "the next 20 ms starts where the last packet ended, not at the late tick");
            Assert.That(sample[^1], Is.EqualTo(0.5f));
        });
    }

    [Test]
    public void Hdr_conversion_preserves_highlights_above_reference_white()
    {
        using var bitmap = new Bitmap(32, 32, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);
        var (width, height) = MobilePreviewServer.FrameSize(bitmap, relayed: true);
        using var converter = new MobilePreviewServer.FrameConverter(width, height, hdr: true);
        bitmap.GetPixelSpan<RgbaF16>().Fill(new RgbaF16((Half)1, (Half)1, (Half)1, (Half)1));
        ushort white = BinaryPrimitives.ReadUInt16LittleEndian(converter.Convert(bitmap, UIToneMappingOperator.ACES, 0));
        bitmap.GetPixelSpan<RgbaF16>().Fill(new RgbaF16((Half)4, (Half)4, (Half)4, (Half)1));
        ushort highlight = BinaryPrimitives.ReadUInt16LittleEndian(converter.Convert(bitmap, UIToneMappingOperator.ACES, 0));
        Assert.That(white / 65535d, Is.EqualTo(0.581).Within(0.01), "PQ reference white is 203 nits.");
        Assert.That(highlight / 65535d, Is.EqualTo(0.73).Within(0.02));
        Assert.That(highlight, Is.GreaterThan(white));
    }

    [TestCase(UIToneMappingOperator.None, 0f, 0.25f, 137)]
    [TestCase(UIToneMappingOperator.None, 0f, 2f, 255)]
    // An SDR preview shows no HDR, so Auto clips as None does where FitToDisplay rolls off.
    [TestCase(UIToneMappingOperator.Auto, 0f, 1f, 255)]
    [TestCase(UIToneMappingOperator.Auto, 0f, 2f, 255)]
    [TestCase(UIToneMappingOperator.Reinhard, 0f, 0.25f, 124)]
    [TestCase(UIToneMappingOperator.Reinhard, 1f, 0.25f, 156)]
    [TestCase(UIToneMappingOperator.Reinhard, 0f, 4f, 231)]
    [TestCase(UIToneMappingOperator.ACES, 0f, 4f, 252)]
    [TestCase(UIToneMappingOperator.Hable, 0f, 4f, 220)]
    [TestCase(UIToneMappingOperator.FitToDisplay, 0f, 0.25f, 137)]
    [TestCase(UIToneMappingOperator.FitToDisplay, 0f, 1f, 229)]
    [TestCase(UIToneMappingOperator.FitToDisplay, 0f, 2f, 250)]
    [TestCase(UIToneMappingOperator.FitToDisplay, -1f, 4f, 250)]
    public void Linear_frames_are_tone_mapped_and_encoded_as_sdr(UIToneMappingOperator mode, float exposure, float intensity, int expected)
    {
        using var bitmap = new Bitmap(32, 32, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);
        bitmap.GetPixelSpan<RgbaF16>().Fill(new RgbaF16((Half)intensity, (Half)intensity, (Half)intensity, (Half)1));
        using var decoded = SdrBitmap(bitmap, mode, exposure);
        SKColor pixel = decoded.GetPixel(16, 16);
        Assert.That(pixel.Red, Is.EqualTo(expected).Within(3));
        Assert.That(pixel.Green, Is.EqualTo(expected).Within(3));
        Assert.That(pixel.Blue, Is.EqualTo(expected).Within(3));
    }

    [Test]
    public void Fit_to_display_rolls_colors_off_without_shifting_their_hue()
    {
        using var bitmap = new Bitmap(32, 32, BitmapColorType.RgbaF16, BitmapAlphaType.Premul, BitmapColorSpace.LinearSrgb);
        bitmap.GetPixelSpan<RgbaF16>().Fill(new RgbaF16((Half)4, (Half)2, (Half)1, (Half)1));
        using var clipped = SdrBitmap(bitmap, UIToneMappingOperator.None, 0);
        using var fitted = SdrBitmap(bitmap, UIToneMappingOperator.FitToDisplay, 0);

        // Every channel is above 1.0, so clipping each one turns the orange white.
        SKColor white = clipped.GetPixel(16, 16);
        Assert.That((white.Red, white.Green, white.Blue), Is.EqualTo(((byte)255, (byte)255, (byte)255)));

        // The largest channel rolls off just under 1.0 and the others keep their 4:2:1 ratio to it.
        SKColor pixel = fitted.GetPixel(16, 16);
        Assert.That(pixel.Red, Is.EqualTo(255).Within(3));
        Assert.That(pixel.Green, Is.EqualTo(187).Within(3));
        Assert.That(pixel.Blue, Is.EqualTo(137).Within(3));
    }

    // Below the roll-off, FitToDisplay leaves every color sRGB holds as it is, the saturated ones on its edge included.
    [TestCase(0.4f, 0f, 0f)]
    [TestCase(0f, 0.4f, 0f)]
    [TestCase(0f, 0f, 0.4f)]
    [TestCase(0.3f, 0.1f, 0.02f)]
    public void Fit_to_display_leaves_colors_inside_srgb_as_they_are(float red, float green, float blue)
    {
        using var bitmap = LinearFrame(red, green, blue);
        using var clipped = SdrBitmap(bitmap, UIToneMappingOperator.None, 0);
        using var fitted = SdrBitmap(bitmap, UIToneMappingOperator.FitToDisplay, 0);

        SKColor expected = clipped.GetPixel(16, 16);
        SKColor pixel = fitted.GetPixel(16, 16);
        Assert.That((int)pixel.Red, Is.EqualTo((int)expected.Red).Within(red == 0 ? 0 : 1));
        Assert.That((int)pixel.Green, Is.EqualTo((int)expected.Green).Within(green == 0 ? 0 : 1));
        Assert.That((int)pixel.Blue, Is.EqualTo((int)expected.Blue).Within(blue == 0 ? 0 : 1));
