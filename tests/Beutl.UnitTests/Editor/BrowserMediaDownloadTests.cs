using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using Beutl.Editor.Components.WebBrowserTab;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.ProjectSystem;
using Beutl.UnitTests.TestInfrastructure;
using Moq;
using Reactive.Bindings;

namespace Beutl.UnitTests.Editor;

[TestFixture]
public class BrowserMediaDownloadTests
{
    [TestCase(null, null)]
    [TestCase(null, (int)BrowserReferrerPolicy.Origin)]
    [TestCase("", null)]
    [TestCase("", (int)BrowserReferrerPolicy.SameOrigin)]
    [TestCase("unknown, other", null)]
    [TestCase("unknown, other", (int)BrowserReferrerPolicy.NoReferrer)]
    [TestCase("never", null)]
    [TestCase("never", (int)BrowserReferrerPolicy.SameOrigin)]
    public void UnrecognizedReferrerPolicyHeadersPreserveTheGivenPolicy(string? value, int? policyValue)
    {
        var policy = (BrowserReferrerPolicy?)policyValue;
        Assert.That(BrowserMediaDownload.ParseReferrerPolicyHeader(value, policy), Is.EqualTo(policy));
    }

    [TestCase("no-referrer", (int)BrowserReferrerPolicy.NoReferrer)]
    [TestCase("same-origin", (int)BrowserReferrerPolicy.SameOrigin)]
    [TestCase("origin", (int)BrowserReferrerPolicy.Origin)]
    [TestCase("strict-origin", (int)BrowserReferrerPolicy.Origin)]
    [TestCase("origin-when-cross-origin", (int)BrowserReferrerPolicy.Origin)]
    [TestCase("strict-origin-when-cross-origin", (int)BrowserReferrerPolicy.Origin)]
    [TestCase("no-referrer-when-downgrade", (int)BrowserReferrerPolicy.Origin)]
    [TestCase("unsafe-url", (int)BrowserReferrerPolicy.Origin)]
    [TestCase("  NO-REFERRER\t", (int)BrowserReferrerPolicy.NoReferrer)]
    [TestCase("\tSaMe-OrIgIn ", (int)BrowserReferrerPolicy.SameOrigin)]
    [TestCase("no-referrer, same-origin", (int)BrowserReferrerPolicy.SameOrigin)]
    [TestCase("same-origin, no-referrer", (int)BrowserReferrerPolicy.NoReferrer)]
    [TestCase("no-referrer, unknown", (int)BrowserReferrerPolicy.NoReferrer)]
    public void ReferrerPolicyHeadersUseTheLastRecognizedToken(string value, int expectedValue)
    {
        var expected = (BrowserReferrerPolicy)expectedValue;
        Assert.That(BrowserMediaDownload.ParseReferrerPolicyHeader(value), Is.EqualTo(expected));
    }

    [Test]
    public async Task PartialContentCannotBePublishedAsACompleteDownload()
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        using var client = new HttpClient(new PartialContentHandler());
        var downloader = new BrowserMediaDownload(client);
        await Assert.ThrowsAsync<IOException>(async () =>
            await downloader.DownloadAsync(new Uri("https://files.example/Morning.mp3"), directory, null, null, default));
        Assert.That(Directory.Exists(directory), Is.False);
    }

    [Test]
    public void TheZoneIdentifierNamesWhereAFileCameFrom()
    {
        string zone = BrowserDownloadProvenance.FormatZoneIdentifier(
            new Uri("https://files.example/a b.zip?x=1#part"),
            new Uri("https://page.example/list#top"));

        Assert.That(zone, Is.EqualTo(
            "[ZoneTransfer]\r\nZoneId=3\r\nReferrerUrl=https://page.example/list\r\nHostUrl=https://files.example/a%20b.zip?x=1\r\n"));
    }

    [Test]
    public void AFileWithNoAddressOfItsOwnIsStillFromTheInternet()
    {
        const string Expected = "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=about:internet\r\n";

        Assert.Multiple(() =>
        {
            Assert.That(BrowserDownloadProvenance.FormatZoneIdentifier(null, null), Is.EqualTo(Expected));
            Assert.That(BrowserDownloadProvenance.FormatZoneIdentifier(new Uri("blob:https://page.example/1"), null), Is.EqualTo(Expected));
            Assert.That(BrowserDownloadProvenance.FormatZoneIdentifier(new Uri("https://user:secret@files.example/a.zip"), null), Is.EqualTo(Expected),
                "A sign-in is not written down.");
        });
    }

    [Test]
    public void TheZoneIdentifierStaysAsciiForAnInternationalAddress()
    {
        string zone = BrowserDownloadProvenance.FormatZoneIdentifier(new Uri("https://例え.example/音.zip"), null);

        Assert.That(zone, Does.Contain("HostUrl=https://xn--r8jz45g.example/%E9%9F%B3.zip"));
    }

    [Test]
    public void TheQuarantineValueNamesTheTimeAndTheProgram()
    {
        Assert.That(BrowserDownloadProvenance.FormatQuarantine(DateTimeOffset.FromUnixTimeSeconds(0x6ae9b771)),
            Is.EqualTo("0081;6ae9b771;Beutl;"));
    }

    [Test]
    public async Task ADownloadCarriesTheOperatingSystemsMarkOfItsOrigin()
    {
        AssumeTheOperatingSystemHasAMark();
        using var temporary = new TemporaryDirectory();
        using var client = new HttpClient(new MediaHandler());
        var downloader = new BrowserMediaDownload(client);

        string saved = await downloader.DownloadAsync(new Uri("https://files.example/Morning.mp4"), temporary.Path, null, null,
            CancellationToken.None, referrer: new Uri("https://page.example/list"));

        string mark = ReadMark(saved);
        if (OperatingSystem.IsWindows())
        {
            Assert.Multiple(() =>
            {
                Assert.That(mark, Does.Contain("ZoneId=3"));
                Assert.That(mark, Does.Contain("HostUrl=https://files.example/Morning.mp4"));
                Assert.That(mark, Does.Contain("ReferrerUrl=https://page.example/list"));
            });
        }
        else
        {
            Assert.That(mark, Does.Contain(";Beutl;"));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AnEnginesTransferCarriesTheMarkOncePublished(bool generated)
    {
        AssumeTheOperatingSystemHasAMark();
        using var temporary = new TemporaryDirectory();
        Directory.CreateDirectory(temporary.Path);
        string staged = Path.Combine(temporary.Path, "response");
        await File.WriteAllBytesAsync(staged, [1, 2, 3, 4]);

        string saved = await BrowserMediaDownload.PublishNativeFileAsync(staged, temporary.Path, "Morning.bin", generated, null,
            CancellationToken.None, new Uri("https://files.example/Morning.bin"));

        Assert.That(ReadMark(saved), Is.Not.Empty);
    }

    [Test]
    public void AMarkTheEngineAlreadyWroteStays()
    {
        AssumeTheOperatingSystemHasAMark();
        using var temporary = new TemporaryDirectory();
        Directory.CreateDirectory(temporary.Path);
        string path = Path.Combine(temporary.Path, "Morning.bin");
        File.WriteAllBytes(path, [1]);
        WriteMark(path, "engine");

        BrowserDownloadProvenance.Mark(path, new Uri("https://files.example/Morning.bin"));

        Assert.That(ReadMark(path).Trim(), Is.EqualTo("engine"));
    }

    [Test]
    public void AFileThatCannotBeMarkedIsNoFailure()
    {
        using var temporary = new TemporaryDirectory();

        Assert.DoesNotThrow(() => BrowserDownloadProvenance.Mark(Path.Combine(temporary.Path, "missing", "Morning.bin"), null));
    }

    private static void AssumeTheOperatingSystemHasAMark() =>
        Assume.That(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS(), "Linux has no mark for a download.");

    private static void WriteMark(string path, string value)
    {
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(path + ":Zone.Identifier", value);
            return;
        }

        using var process = Process.Start("xattr", ["-w", "com.apple.quarantine", value, path]);
        process.WaitForExit();
    }

    private static string ReadMark(string path)
    {
        if (OperatingSystem.IsWindows())
            return File.ReadAllText(path + ":Zone.Identifier");

        using var process = Process.Start(new ProcessStartInfo("xattr", ["-p", "com.apple.quarantine", path])
        {
            RedirectStandardOutput = true,
        })!;
        string value = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return value;
    }

    [Test]
    public async Task CompletedNativeFileMovesIntoCollisionSafeDestination()
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        string stagingDirectory = Path.Combine(directory, ".staging");
        Directory.CreateDirectory(stagingDirectory);
        string staged = Path.Combine(stagingDirectory, "response");
        await File.WriteAllBytesAsync(staged, [1, 2, 3, 4]);
        Directory.CreateDirectory(Path.Combine(directory, "Morning.mp3"));
        await File.WriteAllBytesAsync(Path.Combine(directory, "Morning (1).mp3"), [9]);

        string saved = await BrowserMediaDownload.ValidateAndPublishAsync(staged, directory, "Morning.mp3", null, default);
        Assert.That(Path.GetFileName(saved), Is.EqualTo("Morning (2).mp3"));
        Assert.That(File.ReadAllBytes(saved), Is.EqualTo(new byte[] { 1, 2, 3, 4 }));
        Assert.That(File.ReadAllBytes(Path.Combine(directory, "Morning (1).mp3")), Is.EqualTo(new byte[] { 9 }));
        Assert.That(File.Exists(staged), Is.False);
        Assert.That(Directory.GetFiles(directory, "*", SearchOption.AllDirectories), Has.Length.EqualTo(2));
    }

    [TestCase("<html><body>Not media</body></html>")]
    [TestCase("")]
    public async Task InvalidStagedPayloadsAreNotPublished(string payload)
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        string stagingDirectory = Path.Combine(directory, ".staging");
        Directory.CreateDirectory(stagingDirectory);
        string staged = Path.Combine(stagingDirectory, "response");
        File.WriteAllText(staged, payload);
        if (payload.Length == 0)
            await Assert.ThrowsAsync<IOException>(async () =>
                await BrowserMediaDownload.ValidateAndPublishAsync(staged, directory, "Morning.mp3", null, default));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await BrowserMediaDownload.ValidateAndPublishAsync(staged, directory, "Morning.mp3", "utf-8", default));
        Assert.That(File.Exists(staged), Is.True);
        Assert.That(File.Exists(Path.Combine(directory, "Morning.mp3")), Is.False);
    }

    [TestCase("https://cdn.example.net/8e072?signature=short-lived", "Morning_2.mp3", "audio/mpeg", "Morning_2.mp3")]
    [TestCase("https://files.example/download?filepath=bgm%2Ftrack.mp3&filename=Morning.mp3", "Morning.mp3", "audio/mpeg", "Morning.mp3")]
    [TestCase("https://files.example/download", "Morning.mp3", "application/octet-stream", "Morning.mp3")]
    [TestCase("https://files.example/download", "Morning.mp3", "text/html", null)]
    [TestCase("https://files.example/download", "installer.exe", "application/octet-stream", "installer.exe")]
    [TestCase("https://files.example/download", "Sound pack.zip", "application/zip", "Sound pack.zip")]
    [TestCase("https://files.example/manual.pdf", "manual.pdf", "application/pdf", "manual.pdf")]
    [TestCase("https://files.example/download", "page.html", "text/html", null)]
    [TestCase("https://user:password@files.example/download", "Morning.mp3", "audio/mpeg", null)]
    [TestCase("file:///tmp/Morning.mp3", "Morning.mp3", "audio/mpeg", null)]
    public void NativeResponseFileNamesRequireHttpFilesThatAreNotPages(string address, string name, string mediaType, string? expected)
    {
        Assert.That(BrowserMediaDownload.GetResponseFileName(new Uri(address), name, mediaType), Is.EqualTo(expected));
    }

    [TestCase("application/pdf", true, null, false)]
    [TestCase("text/plain", true, "inline", false)]
    [TestCase("text/plain", true, "attachments; filename=notes.txt", false)]
    [TestCase("application/pdf", true, "attachment; filename=\"manual.pdf\"", true)]
    [TestCase("text/plain", true, " Attachment ", true)]
    [TestCase("application/zip", false, null, true)]
    [TestCase(null, false, null, true)]
    [TestCase("video/mp4", true, null, true)]
    public void MainFrameResponsesBecomeDownloadsUnlessWebKitShowsThem(string? mediaType, bool canShow, string? disposition, bool expected)
    {
        Assert.That(BrowserMediaDownload.IsDownloadResponse(mediaType, canShow, disposition), Is.EqualTo(expected));
    }

    [TestCase("clip.MP4", true)]
    [TestCase("photo.jpeg", true)]
    [TestCase("Sound pack.zip", false)]
    [TestCase("clip.mp4.exe", false)]
    [TestCase("Setup", false)]
    public void OnlyFilesWithAMediaExtensionAreMedia(string fileName, bool expected)
    {
        Assert.That(BrowserMediaDownload.IsMediaFile(fileName), Is.EqualTo(expected));
    }

    [TestCase("application/zip", "download")]
    [TestCase("image/png", "download.png")]
    public void FilesWithoutAnyNameAreCalledDownload(string mediaType, string expected)
    {
        Assert.That(BrowserMediaDownload.CreateFileName(null, new Uri("https://example.com/"), mediaType), Is.EqualTo(expected));
    }

    [TestCase("blob:https://github.com/6c1f9e0e-4d7a-4f1b-9d0e-2f1a3b4c5d6e", true)]
    [TestCase("BLOB:https://github.com/6c1f9e0e", true)]
    [TestCase("data:text/plain;base64,SGVsbG8=", true)]
    [TestCase("https://example.com/data:notes.txt", false)]
    [TestCase("about:blank", false)]
    [TestCase("blob", false)]
    [TestCase(null, false)]
    public void OnlyBlobAndDataAddressesHoldGeneratedFiles(string? address, bool expected)
    {
        Assert.That(BrowserMediaDownload.IsGeneratedFileAddress(address), Is.EqualTo(expected));
    }

    [TestCase("blob:https://github.com/6c1f9e0e-4d7a-4f1b-9d0e-2f1a3b4c5d6e", "https://github.com/")]
    [TestCase("blob:http://localhost:8765/6c1f9e0e", "http://localhost:8765/")]
    [TestCase("blob:null/6c1f9e0e", null)]
    [TestCase("blob:file:///6c1f9e0e", null)]
    [TestCase("data:text/plain;base64,SGVsbG8=", null)]
    [TestCase(null, null)]
    public void OnlyABlobAddressNamesTheOriginThatCreatedTheFile(string? address, string? expected)
    {
        Assert.That(BrowserMediaDownload.GetGeneratedFileOrigin(address)?.AbsoluteUri, Is.EqualTo(expected));
    }

    [TestCase("README.md", "text/plain", "README.md")]
    [TestCase("index.html", "text/html", "index.html")]
    [TestCase("../../notes.txt", "text/plain", "notes.txt")]
    [TestCase("chart", "image/png", "chart.png")]
    [TestCase(null, "image/png", "download.png")]
    [TestCase("", "application/octet-stream", "download")]
    public void GeneratedFilesKeepThePagesNameEvenForAWebPage(string? suggestedName, string mediaType, string expected)
    {
        Assert.That(BrowserMediaDownload.CreateGeneratedFileName(suggestedName, mediaType), Is.EqualTo(expected));
    }

    // GitHub READMEs often start with HTML, and a page may save an empty file. A server's download is refused for
    // either, since a sign-in page could pass for it; a generated file is what its page made.
    [TestCase("<p align=\"center\">\n  <img src=\"logo.png\">\n</p>\n\n# Project\n")]
    [TestCase("")]
    public void GeneratedFilesArePublishedAsThePageMadeThem(string payload)
    {
        using var temporary = new TemporaryDirectory();
        string directory = temporary.Path;
        string stagingDirectory = Path.Combine(directory, ".staging");
        Directory.CreateDirectory(stagingDirectory);
        string staged = Path.Combine(stagingDirectory, "response");
        File.WriteAllText(staged, payload);
        Assert.That(async () => await BrowserMediaDownload.ValidateAndPublishAsync(staged, directory, "README.md", null, default),
            Throws.Exception);

        string saved = BrowserMediaDownload.PublishGeneratedFile(staged, directory, "README.md", default);
        Assert.That(saved, Is.EqualTo(Path.Combine(directory, "README.md")));
        Assert.That(File.ReadAllText(saved), Is.EqualTo(payload));
        Assert.That(File.Exists(staged), Is.False);
    }
