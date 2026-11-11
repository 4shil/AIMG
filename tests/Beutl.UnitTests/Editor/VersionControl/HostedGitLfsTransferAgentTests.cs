using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Beutl.Editor.VersionControl;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
public sealed class HostedGitLfsTransferAgentTests
{
    private const string Creation = "https://beutl.example/api/v3/git/repo.git/info/lfs/objects/oid/tus";
    private const string Credential = "Basic Z2l0OmJndF90b2tlbg==";
    private const long Part = HostedGitLfsTransferAgent.PartSize;

    [Test]
    public async Task Uploads_in_parts_and_completes_when_the_last_part_publishes_the_object()
    {
        var file = new VirtualFile(2 * Part + 3);
        var server = new TusServer(file);
        (int exitCode, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.Zero);
            Assert.That(server.Patches, Is.EqualTo(new[] { (0L, Part), (Part, Part), (2 * Part, 3L) }));
            Assert.That(server.Published, Is.True);
            Assert.That(server.Authorizations.Distinct(), Is.EqualTo(new[] { Credential }));
            Assert.That(Progress(messages), Is.EqualTo(new[] { Part, 2 * Part, 2 * Part + 3 }));
            Assert.That(Completion(messages).TryGetProperty("error", out _), Is.False);
        });
    }

    [Test]
    public async Task Sends_parts_concurrently_when_hosted_Git_takes_them_out_of_order()
    {
        // Exactly as many parts as go at once: the test runs unoptimized, where hashing is slow.
        var file = new VirtualFile(3 * Part + 3);
        var server = new TusServer(file) { Parallel = true, HoldUntilConcurrent = HostedGitLfsTransferAgent.ConcurrentParts };
        (int exitCode, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.Zero);
            Assert.That(Completion(messages).TryGetProperty("error", out _), Is.False);
            Assert.That(server.Published, Is.True);
            Assert.That(server.MaxConcurrentPatches, Is.EqualTo(HostedGitLfsTransferAgent.ConcurrentParts));
            Assert.That(server.Patches.Order(), Is.EqualTo(Enumerable.Range(0, 4)
                .Select(n => (n * Part, Math.Min(Part, file.Length - n * Part)))));
            Assert.That(Progress(messages), Is.Ordered.And.Length.EqualTo(4));
            Assert.That(Progress(messages)[^1], Is.EqualTo(file.Length));
            // One read hashes the file, and each part is read again for its upload.
            Assert.That(file.BytesRead, Is.EqualTo(2 * file.Length));
        });
    }

    [Test]
    public async Task Resumes_parallel_parts_from_the_state_hosted_Git_recorded()
    {
        var file = new VirtualFile(2 * Part + 5);
        var server = new TusServer(file) { Parallel = true };
        server.Accept(file, Part);
        long readBefore = file.BytesRead;
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(server.Published, Is.True);
            Assert.That(server.Patches.Order(), Is.EqualTo(new[] { (Part, Part), (2 * Part, 5L) }));
            Assert.That(Progress(messages)[0], Is.EqualTo(Part));
            Assert.That(Progress(messages)[^1], Is.EqualTo(file.Length));
            // The accepted bytes are neither hashed nor sent again.
            Assert.That(file.BytesRead - readBefore, Is.EqualTo(2 * (Part + 5)));
        });
    }

    [Test]
    public async Task Sends_a_part_again_after_its_response_was_lost()
    {
        var file = new VirtualFile(Part + 3);
        // The first part waits, so HEAD cannot show the lost part as passed and only a resend stores it.
        var server = new TusServer(file)
        {
            Parallel = true,
            LoseResponseAt = Part,
            HoldFirstUntil = s => s.Attempts.Count(offset => offset == Part) >= 2,
        };
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(server.Attempts.Count(offset => offset == Part), Is.EqualTo(2));
            Assert.That(server.Published, Is.True);
            Assert.That(Completion(messages).TryGetProperty("error", out _), Is.False);
            Assert.That(Progress(messages)[^1], Is.EqualTo(file.Length));
        });
    }

    [Test]
    public async Task Waits_for_earlier_parts_before_failing_a_part_whose_every_response_was_lost()
    {
        var file = new VirtualFile(Part + 3);
        // Every response to the second part is lost while the first part stays behind it, until HEAD
        // has answered after the last resend.
        var server = new TusServer(file)
        {
            Parallel = true,
            LoseResponseAt = Part,
            LostResponses = HostedGitLfsTransferAgent.MaxAttempts + 1,
            HoldFirstUntil = s => s.Attempts.Count(offset => offset == Part) == HostedGitLfsTransferAgent.MaxAttempts + 1
                && s.HeadsSinceLastPatch > 0,
        };
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(server.Attempts.Count(offset => offset == Part), Is.EqualTo(HostedGitLfsTransferAgent.MaxAttempts + 1));
            Assert.That(Completion(messages).TryGetProperty("error", out _), Is.False);
            Assert.That(server.Published, Is.True);
        });
    }

    [Test]
    public async Task Stops_every_part_when_the_file_no_longer_matches_its_object_ID()
    {
        var file = new VirtualFile(Part + 3);
        var server = new TusServer(new VirtualFile(Part + 3, seed: 7)) { Parallel = true };
        (_, List<JsonElement> messages) = await RunAsync(server, file, oid: new VirtualFile(Part + 3, seed: 7).Oid);
        Assert.Multiple(() =>
        {
            // The last part follows the local check, so hosted Git never answers for it first.
            Assert.That(ErrorMessage(messages), Is.EqualTo("The LFS file changed during its upload"));
            Assert.That(server.Published, Is.False);
            Assert.That(server.Patches.Select(patch => patch.Offset), Has.No.Member(Part));
        });
    }

    [Test]
    public async Task Sends_parts_in_order_when_the_accepted_offset_is_not_a_whole_part()
    {
        var file = new VirtualFile(Part + 7 * 1024 * 1024);
        var server = new TusServer(file) { Parallel = true };
        server.Accept(file, 5 * 1024 * 1024);
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(server.Published, Is.True);
            Assert.That(server.NamedStates, Is.Zero);
            Assert.That(server.Patches, Is.EqualTo(new[] { (5L * 1024 * 1024, Part), (5L * 1024 * 1024 + Part, 2L * 1024 * 1024) }));
            Assert.That(Completion(messages).TryGetProperty("error", out _), Is.False);
        });
    }

    [Test]
    public async Task Resumes_an_interrupted_upload_from_the_offset_hosted_Git_reports()
    {
        var file = new VirtualFile(2 * Part + 3);
        var server = new TusServer(file);
        server.Accept(file, Part);
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(server.Patches, Is.EqualTo(new[] { (Part, Part), (2 * Part, 3L) }));
            Assert.That(server.Published, Is.True);
            Assert.That(Progress(messages), Is.EqualTo(new[] { Part, 2 * Part, 2 * Part + 3 }));
        });
    }

    [Test]
    public async Task Finishes_after_the_response_to_the_last_part_is_lost()
    {
        var file = new VirtualFile(Part + 5);
        // The server stores the last part but its response never arrives; HEAD publishes it.
        var server = new TusServer(file) { LoseResponseAt = Part };
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(server.Patches, Is.EqualTo(new[] { (0L, Part), (Part, 5L) }));
            Assert.That(server.Published, Is.True);
            Assert.That(Completion(messages).TryGetProperty("error", out _), Is.False);
        });
    }

    [Test]
    public async Task Waits_while_another_request_still_holds_the_part()
    {
        var file = new VirtualFile(9);
        var server = new TusServer(file) { LockedResponses = 2 };
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(server.Patches, Is.EqualTo(new[] { (0L, 9L) }));
            // The size check, then each attempt reads its own stream in case the transport still sends an earlier one.
            Assert.That(file.Opened, Is.EqualTo(4));
            Assert.That(server.Published, Is.True);
            Assert.That(Completion(messages).TryGetProperty("error", out _), Is.False);
        });
    }

    [Test]
    public async Task Reports_content_that_does_not_match_the_object_without_retrying_it()
    {
        var file = new VirtualFile(9);
        var server = new TusServer(new VirtualFile(9, seed: 7));
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(server.Patches, Has.Count.EqualTo(1));
            Assert.That(server.Published, Is.False);
            Assert.That(ErrorMessage(messages), Does.Contain("HTTP 422 LFS SHA-256 mismatch"));
        });
    }

    [Test]
    public async Task Finishes_an_empty_object_when_it_is_created()
    {
        var file = new VirtualFile(0);
        var server = new TusServer(file);
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(server.Patches, Is.Empty);
            Assert.That(server.Published, Is.True);
            Assert.That(Completion(messages).TryGetProperty("error", out _), Is.False);
        });
    }

    [Test]
    public async Task Finds_the_stored_part_when_the_last_attempt_loses_its_response()
    {
        var file = new VirtualFile(9);
        // Every attempt is unavailable but the last; the last is stored but its response is lost.
        var server = new TusServer(file) { UnavailablePatches = HostedGitLfsTransferAgent.MaxAttempts, LoseResponseAt = 0 };
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(server.Published, Is.True);
            Assert.That(Completion(messages).TryGetProperty("error", out _), Is.False);
        });
    }

    [Test]
    public async Task Recovers_after_six_transient_part_failures()
    {
        var file = new VirtualFile(9);
        var server = new TusServer(file) { UnavailablePatches = HostedGitLfsTransferAgent.MaxAttempts - 2 };
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(server.Published, Is.True);
            Assert.That(Completion(messages).TryGetProperty("error", out _), Is.False);
        });
    }

    [Test]
    public async Task Does_not_retry_a_quota_429()
    {
        var file = new VirtualFile(9);
        var server = new TusServer(file) { QuotaResponses = 1 };
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(ErrorMessage(messages), Does.Contain("HTTP 429"));
            Assert.That(ErrorMessage(messages), Does.Contain("quota"));
            Assert.That(server.Published, Is.False);
        });
    }

    [Test]
    public async Task Retries_a_non_quota_429()
    {
        var file = new VirtualFile(9);
        var server = new TusServer(file) { RateLimitedResponses = 1 };
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(server.Published, Is.True);
            Assert.That(Completion(messages).TryGetProperty("error", out _), Is.False);
        });
    }

    [Test]
    public async Task Reports_the_retryable_status_when_a_part_never_succeeds()
    {
        var file = new VirtualFile(9);
        var server = new TusServer(file) { UnavailablePatches = 100 };
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(ErrorMessage(messages), Does.Contain("The tus upload did not advance"));
            Assert.That(ErrorMessage(messages), Does.Contain("HTTP 503"));
            Assert.That(server.Published, Is.False);
        });
    }

    [Test]
    public async Task Reports_the_retryable_status_for_a_parallel_part()
    {
        var file = new VirtualFile(Part + 1);
        var server = new TusServer(file) { Parallel = true, UnavailablePatches = 100 };
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(ErrorMessage(messages), Does.Contain("Hosted Git did not accept an LFS part"));
            Assert.That(ErrorMessage(messages), Does.Contain("HTTP 503"));
            Assert.That(server.Published, Is.False);
        });
    }

    [Test]
    public async Task Reports_the_transport_failure_when_a_part_never_reaches_hosted_Git()
    {
        var file = new VirtualFile(9);
        var server = new TusServer(file) { TransportFailures = 100 };
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(ErrorMessage(messages), Does.Contain("The tus upload did not advance"));
            Assert.That(ErrorMessage(messages), Does.Contain("connection reset"));
            Assert.That(server.Published, Is.False);
        });
    }

    [Test]
    public async Task Retries_a_temporary_proxy_error_that_carries_no_tus_header()
    {
        var file = new VirtualFile(9);
        var server = new TusServer(file) { ProxyErrors = 2 };
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(server.Published, Is.True);
            Assert.That(Completion(messages).TryGetProperty("error", out _), Is.False);
        });
    }

    [Test]
    public async Task Reports_the_status_when_an_error_body_stalls_or_never_ends()
    {
        var stalled = new TusServer(new VirtualFile(9, seed: 7)) { MismatchBody = () => new StalledStream() };
        var endless = new TusServer(new VirtualFile(9, seed: 7)) { MismatchBody = () => new EndlessStream() };
        var file = new VirtualFile(9);
        (_, List<JsonElement> stalledMessages) = await RunAsync(stalled, file, time: new InstantDelays(expireFailureDetails: true));
        (_, List<JsonElement> endlessMessages) = await RunAsync(endless, file);
        Assert.Multiple(() =>
        {
            Assert.That(ErrorMessage(stalledMessages), Is.EqualTo("Hosted Git rejected the LFS upload: HTTP 422"));
            Assert.That(ErrorMessage(endlessMessages), Is.EqualTo($"Hosted Git rejected the LFS upload: HTTP 422 {new string('x', 200)}"));
        });
    }

    [Test]
    public async Task Never_follows_a_redirect_with_the_actions_credentials()
    {
        using SocketsHttpHandler handler = HostedGitLfsTransferAgent.CreateHandler();
        var file = new VirtualFile(9);
        var server = new TusServer(file) { RedirectCreation = true };
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(handler.AllowAutoRedirect, Is.False);
            Assert.That(ErrorMessage(messages), Is.EqualTo("Hosted Git rejected the LFS upload: HTTP 307"));
            Assert.That(server.Requests, Is.EqualTo(1));
        });
    }

    // Credentials go only to an upload under the creation URL on the same origin.
    [TestCase("https://elsewhere.example/upload")]
    [TestCase("http://beutl.example/api/v3/git/repo.git/info/lfs/objects/oid/tus/id")]
    [TestCase("https://beutl.example:8443/api/v3/git/repo.git/info/lfs/objects/oid/tus/id")]
    [TestCase("https://u:p@beutl.example/api/v3/git/repo.git/info/lfs/objects/oid/tus/id")]
    [TestCase(Creation + "/id?x=1")]
    [TestCase(Creation + "/id#f")]
    [TestCase("https://beutl.example/api/v3/git/other/tus/id")]
    [TestCase(Creation + "x/id")]
    public async Task Rejects_a_creation_location_outside_the_creation_url(string location)
    {
        var file = new VirtualFile(9);
        var server = new TusServer(file) { Location = location };
        (_, List<JsonElement> messages) = await RunAsync(server, file);
        Assert.Multiple(() =>
        {
            Assert.That(ErrorMessage(messages), Does.Contain("Invalid tus upload URL"));
            Assert.That(server.Requests, Is.EqualTo(1));
        });
    }

    [TestCase("http://beutl.example/tus", true)]
    [TestCase("https://git:secret@beutl.example/tus", true)]
    [TestCase("http://127.0.0.1:8787/tus", false)]
    public async Task Sends_credentials_only_over_HTTPS_except_to_this_machine(string href, bool rejected)
    {
        var file = new VirtualFile(9);
        var server = new TusServer(file) { Location = $"{href}/1b4a4c4e-7d6b-4f1e-9f43-0a1b2c3d4e5f" };
        (_, List<JsonElement> messages) = await RunAsync(server, file, href);
        Assert.That(Completion(messages).TryGetProperty("error", out _), Is.EqualTo(rejected));
        if (rejected) Assert.That(server.Requests, Is.Zero);
    }

    [Test]
    public async Task Reports_a_file_whose_size_changed_before_any_request()
    {
        var file = new VirtualFile(9);
        var server = new TusServer(file);
        (_, List<JsonElement> messages) = await RunAsync(server, file, size: 10);
        Assert.Multiple(() =>
        {
            Assert.That(ErrorMessage(messages), Does.Contain("changed size"));
            Assert.That(server.Requests, Is.Zero);
        });
    }

    [TestCase("{\"event\":\"init\",\"operation\":\"download\"}")]
    [TestCase("{}")]
    [TestCase("not json")]
    public async Task Refuses_anything_but_an_upload_session(string init)
    {
        var server = new TusServer(new VirtualFile(0));
        using var http = new HttpClient(server);
        using var output = new StringWriter();
        int exitCode = await HostedGitLfsTransferAgent.RunAsync(
            new StringReader(init), output, http, _ => throw new AssertionException("No file is read"),
            new InstantDelays(), CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(exitCode, Is.EqualTo(1));
            Assert.That(output.ToString(), Does.Contain("uploads only"));
            Assert.That(server.Requests, Is.Zero);
        });
    }

    [Test]
    public void Offers_the_agent_for_uploads_through_process_scoped_Git_configuration()
    {
        Assert.Multiple(() =>
        {
            Assert.That(HostedGitLfsTransferAgent.GitConfigArguments("/Applications/Beutl.app/Contents/MacOS/Beutl", null), Is.EqualTo(new[]
            {
                "-c", "lfs.customtransfer.beutl-tus.path=/Applications/Beutl.app/Contents/MacOS/Beutl",
                "-c", "lfs.customtransfer.beutl-tus.args=--git-lfs-transfer",
                "-c", "lfs.customtransfer.beutl-tus.direction=upload",
            }));
            // A development run through the dotnet host passes the application assembly, quoted for the shell.
            Assert.That(HostedGitLfsTransferAgent.GitConfigArguments("/usr/local/share/dotnet/dotnet", "/src/it's here/Beutl.dll")[3],
                Is.EqualTo(@"lfs.customtransfer.beutl-tus.args='/src/it'\''s here/Beutl.dll' --git-lfs-transfer"));
            Assert.That(HostedGitLfsTransferAgent.GitConfigArguments(null, null), Is.Empty);
        });
    }

    private static async Task<(int ExitCode, List<JsonElement> Messages)> RunAsync(
        TusServer server, VirtualFile file, string href = Creation, long? size = null, TimeProvider? time = null, string? oid = null)
    {
