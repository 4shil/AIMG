using System.Reflection;
using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.Editor.VersionControl;
using Beutl.Language;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
[Parallelizable(ParallelScope.Self)]
public sealed class RemoteOperationsTests : RealGitTestRepository
{
    [Test]
    public async Task Hosted_connection_checks_all_effective_push_destinations_before_changing_origin()
    {
        const string original = "https://example.invalid/other.git";
        const string selected = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", original);
        using var service = CreateService();
        GitRemoteUrl remote = GitRemoteUrl.WithHostedCredentials(new Uri(selected), "example-token");
        string rewrite = $"url.{original}.pushInsteadOf";
        await RunGitAsync("config", "--local", rewrite, selected);
        await AssertPushDestinationMismatchAsync();
        await RunGitAsync("config", "--local", "--unset", rewrite);

        await RunGitAsync("config", "--add", "remote.origin.pushurl", selected);
        await RunGitAsync("config", "--add", "remote.origin.pushurl", original);
        await AssertPushDestinationMismatchAsync();

        await service.SetRemoteAsync("https://example.invalid/custom.git", CancellationToken.None);
        Assert.That((await RunGitAsync("remote", "get-url", "--push", "--all", "origin")).Stdout.Split(
            ['\r', '\n'], StringSplitOptions.RemoveEmptyEntries), Is.EqualTo(new[] { selected, original }));

        async Task AssertPushDestinationMismatchAsync()
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.SetRemoteAsync(remote, original, CancellationToken.None));
            Assert.That(failure!.Message, Is.EqualTo(Strings.HostedGit_PushDestinationMismatch));
            Assert.That((await RunGitAsync("config", "--get", "remote.origin.url")).Stdout.Trim(), Is.EqualTo(original));
        }
    }

    // Storing a credential fails: a folder stands where the cache wants its socket.
    private async Task BlockCredentialCacheAsync()
    {
        // Git runs the helper in a shell, to which a backslash is an escape.
        string socket = Path.Combine(Root, "credential-socket").Replace('\\', '/');
        Directory.CreateDirectory(socket);
        await RunGitAsync("config", "--local", "credential.helper", $"cache --socket {socket} --timeout=3600");
    }

    [Test]
    public async Task Hosted_connection_does_not_reject_removed_local_origin_urls()
    {
        const string original = "https://example.invalid/other.git";
        const string selected = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", original);
        await BlockCredentialCacheAsync();
        using var service = CreateService();
        GitRemoteUrl remote = GitRemoteUrl.WithHostedCredentials(new Uri(selected), "example-token");

        await Assert.ThrowsAsync<GitCredentialStorageException>(
            () => service.SetRemoteAsync(remote, original, CancellationToken.None));

        Assert.That((await RunGitAsync("remote", "get-url", "origin")).Stdout.Trim(),
            Is.EqualTo(original));
    }

    [Test]
    public async Task Hosted_connection_checks_origin_urls_from_included_configuration()
    {
        const string selected = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        const string extra = "https://example.invalid/other.git";
        await RunGitAsync("remote", "add", "origin", selected);
        string includePath = Path.Combine(Root, "extra.gitconfig");
        await File.WriteAllTextAsync(includePath, $"[remote \"origin\"]\n\turl = {extra}\n");
        await RunGitAsync("config", "--local", "include.path", includePath);
        using var service = CreateService();
        GitRemoteUrl remote = GitRemoteUrl.WithHostedCredentials(new Uri(selected), "example-token");
        string expectedOrigin = (await RunGitAsync("remote", "get-url", "origin")).Stdout.Trim();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SetRemoteAsync(remote, expectedOrigin, CancellationToken.None));
        string originAfter = (await RunGitAsync("remote", "get-url", "origin")).Stdout.Trim();

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Message, Is.EqualTo(Strings.HostedGit_PushDestinationMismatch));
            Assert.That(originAfter, Is.EqualTo(expectedOrigin));
        });
    }

    [Test]
    public async Task Hosted_connection_checks_included_origin_urls_after_empty_local_values()
    {
        const string selected = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        const string extra = "https://example.invalid/other.git";
        await RunGitAsync("remote", "add", "origin", selected);
        await RunGitAsync("config", "--local", "--add", "remote.origin.url", "");
        string includePath = Path.Combine(Root, "extra.gitconfig");
        await File.WriteAllTextAsync(includePath, $"[remote \"origin\"]\n\turl = {extra}\n");
        await RunGitAsync("config", "--local", "include.path", includePath);
        using var service = CreateService();
        GitRemoteUrl remote = GitRemoteUrl.WithHostedCredentials(new Uri(selected), "example-token");
        string expectedOrigin = (await RunGitAsync("remote", "get-url", "origin")).Stdout.Trim();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.SetRemoteAsync(remote, expectedOrigin, CancellationToken.None));
        string originAfter = (await RunGitAsync("remote", "get-url", "origin")).Stdout.Trim();

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Message, Is.EqualTo(Strings.HostedGit_PushDestinationMismatch));
            Assert.That(originAfter, Is.EqualTo(expectedOrigin));
        });
    }

    [Test]
    public async Task Hosted_connection_without_origin_checks_the_proposed_url()
    {
        const string selected = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await BlockCredentialCacheAsync();
        using var service = CreateService();
        GitRemoteUrl remote = GitRemoteUrl.WithHostedCredentials(new Uri(selected), "example-token");

        await Assert.ThrowsAsync<GitCredentialStorageException>(
            () => service.SetRemoteAsync(remote, null, CancellationToken.None));

        Assert.That((await RunGitAsync("remote")).Stdout.Trim(), Is.Empty);
    }

    [Test]
    public async Task Canceled_hosted_reconnect_restores_the_previous_credential_configuration()
    {
        const string url = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        const string token = "example-reconnect-token";
        string prefix = $"credential.{url}.";
        await RunGitAsync("remote", "add", "origin", url);
        await RunGitAsync("config", "--local", "--add", prefix + "username", "previous-user");
        await RunGitAsync("config", "--local", "--add", prefix + "helper", "cache --timeout=700");
        await RunGitAsync("config", "--local", "--add", prefix + "helper", "");
        await RunGitAsync("config", "--local", "--add", prefix + "helper", "osxkeychain");

        using var cancellation = new CancellationTokenSource();
        GitRemoteUrl remote = GitRemoteUrl.WithHostedCredentials(new Uri(url), token);
        using var service = CreateService(runner: new CancelHostedReconnectRunner(Runner, remote, token, cancellation));
        await Assert.CatchAsync<OperationCanceledException>(() => service.SetRemoteAsync(remote, url, cancellation.Token));

        Assert.That((await RunGitAsync("config", "--local", "--get", prefix + "username")).Stdout.Trim(), Is.EqualTo("previous-user"));
        Assert.That((await RunGitAsync("config", "--local", "--null", "--get-all", prefix + "helper")).Stdout,
            Is.EqualTo("cache --timeout=700\0\0osxkeychain\0"));
        await Assert.ThrowsAsync<GitOperationException>(() => RunGitAsync("config", "--local", "--get", prefix + "useHttpPath"));

        await service.SetRemoteAsync(remote, url, CancellationToken.None);
        Assert.That((await RunGitAsync("config", "--local", "--get", prefix + "username")).Stdout.Trim(), Is.EqualTo(remote.Username));
    }

    [Test]
    public async Task Push_only_origin_is_detected_and_protected_from_an_implicit_replacement()
    {
        const string original = "https://example.invalid/push.git";
        await RunGitAsync("config", "remote.origin.pushurl", original);
        using var service = new GitCliVersionControlService(CreateInstalledLocator(), Repository, watcher: null, _ => Runner);

        Assert.That(await service.GetRemotesAsync(CancellationToken.None), Is.EqualTo(new[] { new RemoteInfo("origin", original) }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SetRemoteAsync(
            GitRemoteUrl.Parse("https://example.invalid/other.git"), expectedOrigin: null, CancellationToken.None));
        Assert.That((await RunGitAsync("config", "--get", "remote.origin.pushurl")).Stdout.Trim(), Is.EqualTo(original));
        await Assert.ThrowsAsync<GitOperationException>(() => RunGitAsync("config", "--get", "remote.origin.url"));
    }

    [Test]
    public async Task SetRemote_and_push_publish_head_with_progress_and_upstream()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        var progress = new RecordingProgress();

        await service.SetRemoteAsync(remoteRoot, CancellationToken.None);
        RemoteOpResult result = await service.PushAsync(progress, CancellationToken.None);
        IReadOnlyList<RemoteInfo> remotes = await service.GetRemotesAsync(CancellationToken.None);
        string upstream = (await RunGitAsync("for-each-ref", "--format=%(upstream:short)", "refs/heads/main"))
            .Stdout.Trim();
        string localHead = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        string remoteHead = await ReadRemoteHeadAsync(remoteRoot);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(remotes, Is.EqualTo(new[] { new RemoteInfo("origin", remoteRoot) }));
            Assert.That(upstream, Is.EqualTo("origin/main"));
            Assert.That(remoteHead, Is.EqualTo(localHead));
            Assert.That(progress.Messages, Is.Not.Empty);
        });
    }

    [Test]
    public async Task Hosted_push_retries_once_after_a_transient_LFS_failure()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string hostedUrl = "https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", hostedUrl);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        var runner = new FirstPushRejectedRunner(CreateRunner(), """
            error transferring "563b57327630e2e6bf7f4e3e40447406c5fafb39d5c98ab50e61127e42c41747": [2] Hosted Git did not accept an LFS part (connection reset)
            error: failed to push some refs to 'https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git'
            """, reportedPushUrl: hostedUrl);
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);
        string localHead = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        string remoteHead = await ReadRemoteHeadAsync(remoteRoot);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(2));
            Assert.That(runner.PushArguments[1][^1], Is.EqualTo($"{localHead}:refs/heads/main"));
            Assert.That(remoteHead, Is.EqualTo(localHead));
        });
    }

    [Test]
    public async Task Hosted_push_retries_once_after_a_transient_LFS_upload_status()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string hostedUrl = "https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", hostedUrl);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        var runner = new FirstPushRejectedRunner(CreateRunner(),
            """error transferring "563b": [2] Hosted Git rejected the LFS upload: HTTP 503 ServiceUnavailable""",
            reportedPushUrl: hostedUrl);
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task Non_hosted_push_does_not_retry_a_transient_LFS_failure()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        await RunGitAsync("remote", "add", "origin", remoteRoot);
        var runner = new FirstPushRejectedRunner(CreateRunner(),
            """error transferring "563b": [2] Hosted Git did not accept an LFS part""");
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Failed>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Hosted_push_does_not_retry_a_rejected_LFS_upload()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string hostedUrl = "https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", hostedUrl);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        var runner = new FirstPushRejectedRunner(CreateRunner(),
            """error transferring "563b": [2] Hosted Git rejected the LFS upload: HTTP 422 LFS SHA-256 mismatch""",
            reportedPushUrl: hostedUrl);
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Failed>());
            Assert.That(((RemoteOpResult.Failed)result).Stderr, Does.Contain("HTTP 422"));
            Assert.That(runner.PushArguments, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Hosted_push_retries_after_an_advertised_Git_origin()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string advertised = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", advertised);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        // An empty push URL listing makes the service fall back to the advertised fetch origin.
        var runner = new FirstPushRejectedRunner(CreateRunner(),
            """error transferring "563b": [2] Hosted Git did not accept an LFS part""", reportedPushUrl: "");
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task Hosted_push_does_not_retry_when_the_effective_push_url_is_not_hosted()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string hostedUrl = "https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", hostedUrl);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        // The real push URL is the local bare path; the hosted fetch URL must not enable the retry.
        var runner = new FirstPushRejectedRunner(CreateRunner(),
            """error transferring "563b": [2] Hosted Git did not accept an LFS part""");
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Failed>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Non_hosted_fetch_with_a_hosted_push_url_retries()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        await RunGitAsync("remote", "add", "origin", remoteRoot);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        const string hostedPushUrl = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        var runner = new FirstPushRejectedRunner(CreateRunner(),
            """error transferring "563b": [2] Hosted Git did not accept an LFS part""",
            reportedPushUrl: hostedPushUrl);
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public async Task Hosted_push_does_not_retry_when_a_permanent_LFS_failure_accompanies_a_transient_one()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string hostedUrl = "https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", hostedUrl);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        var runner = new FirstPushRejectedRunner(CreateRunner(), """
            error transferring "a": [2] Hosted Git rejected the LFS upload: HTTP 422 LFS SHA-256 mismatch
            error transferring "b": [2] Hosted Git did not accept an LFS part
            """, reportedPushUrl: hostedUrl);
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Failed>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Hosted_push_does_not_retry_a_quota_failure()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string hostedUrl = "https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", hostedUrl);
        await RunGitAsync("remote", "set-url", "--add", "--push", "origin", remoteRoot);
        var runner = new FirstPushRejectedRunner(CreateRunner(), """
            error transferring "a": [2] Hosted Git did not accept an LFS part (HTTP 429)
            error: batch response: Account storage quota exceeded
            """, reportedPushUrl: hostedUrl);
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Failed>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task HasConfiguredUpstream_rejects_a_valueless_remote_entry()
    {
        await RunGitAsync("config", "--local", "branch.main.remote", "origin");
        await RunGitAsync("config", "--local", "branch.main.merge", "refs/heads/main");
        await File.AppendAllTextAsync(Path.Combine(Root, ".git", "config"), "\tremote\n");
        using var service = CreateService();

        Assert.That(await service.HasConfiguredUpstreamAsync(CancellationToken.None), Is.False);
    }

    [Test]
    public async Task Push_repairs_a_half_written_upstream()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await service.SetRemoteAsync(remoteRoot, CancellationToken.None);
        await RunGitAsync("config", "--local", "branch.main.remote", "origin");

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);
        string remote = (await RunGitAsync("config", "--local", "--get", "branch.main.remote")).Stdout.Trim();
        string merge = (await RunGitAsync("config", "--local", "--get", "branch.main.merge")).Stdout.Trim();

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(remote, Is.EqualTo("origin"));
            Assert.That(merge, Is.EqualTo("refs/heads/main"));
        });
    }

    [Test]
    public async Task Push_succeeds_when_setting_the_upstream_fails()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        var runner = new FailingUpstreamRunner(CreateRunner());
        using var service = CreateService(runner: runner);
        await service.SetRemoteAsync(remoteRoot, CancellationToken.None);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);
        GitOperationException? remote = await Assert.ThrowsAsync<GitOperationException>(
            () => RunGitAsync("config", "--local", "--get", "branch.main.remote"));
        GitOperationException? merge = await Assert.ThrowsAsync<GitOperationException>(
            () => RunGitAsync("config", "--local", "--get", "branch.main.merge"));

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(remote!.ExitCode, Is.EqualTo(1));
            Assert.That(merge!.ExitCode, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Hosted_push_retries_after_a_pushInsteadOf_rewrite()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        const string hostedUrl = "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git";
        await RunGitAsync("remote", "add", "origin", remoteRoot);
        await RunGitAsync("config", "--local", $"url.{hostedUrl}.pushInsteadOf", remoteRoot);
        var runner = new FirstPushRejectedRunner(CreateRunner(),
            """error transferring "563b": [2] Hosted Git did not accept an LFS part""",
            succeedAfterFirst: true);
        using var service = CreateService(runner: runner);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(runner.PushArguments, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public void Hosted_remote_classification_accepts_advertised_origins()
    {
        Assert.Multiple(() =>
        {
            Assert.That(GitCliVersionControlService.IsHostedRemote(
                "https://beutl.beditor.net/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git"), Is.True);
            Assert.That(GitCliVersionControlService.IsHostedRemote(
                "https://git.example.invalid/api/v3/git/a3a8927c-bcf4-4f6e-91f4-64897320378e.git"), Is.True);
            Assert.That(GitCliVersionControlService.IsHostedRemote("https://example.invalid/other.git"), Is.False);
            Assert.That(GitCliVersionControlService.IsHostedRemote(null), Is.False);
        });
    }

    [Test]
    public async Task Push_offers_Beutls_LFS_agent_to_Git_LFS_for_uploads_only()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        var runner = new RecordingGitCliRunner(CreateRunner());
        using var service = CreateService(runner: runner);
        await service.SetRemoteAsync(remoteRoot, CancellationToken.None);

        RemoteOpResult result = await service.PushAsync(progress: null, CancellationToken.None);
        IReadOnlyList<string> expected = HostedGitLfsTransferAgent.GitConfigArguments(
            Environment.ProcessPath, Assembly.GetEntryAssembly()?.Location);
        IReadOnlyList<string> push = runner.Commands
            .Select(static command => command.Arguments)
            .Single(static arguments => GetGitSubcommand(arguments) == "push");
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(expected, Is.Not.Empty);
            Assert.That(push.Take(expected.Count), Is.EqualTo(expected));
        });

        // Git LFS reads the configuration and offers the agent for uploads, never downloads.
        try
        {
            await RunGitAsync("lfs", "version");
        }
        catch (GitOperationException)
        {
            Assert.Ignore("Git LFS is not installed");
        }

        GitCommandResult environment = await RunGitAsync([.. expected, "lfs", "env"]);

        Assert.Multiple(() =>
        {
            Assert.That(environment.Stdout, Does.Match(@"(?m)^UploadTransfers=.*\bbeutl-tus\b"));
            Assert.That(environment.Stdout, Does.Not.Match(@"(?m)^DownloadTransfers=.*\bbeutl-tus\b"));
        });
    }

    [Test]
    public async Task Branch_list_includes_origin_only_branches_without_blocking_a_local_name()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        await PublishOriginOnlyBranchAsync("feature", "feature\n");
        await RunGitAsync("remote", "set-head", "origin", "main");

        IReadOnlyList<BranchInfo> branches = await service.GetBranchesAsync(CancellationToken.None);
        bool canCreateSameName = await service.ExecuteExclusiveAsync(
            transaction => transaction.CanCreateBranchAsync("feature", CancellationToken.None),
            CancellationToken.None);

        await Assert.MultipleAsync(async () =>
        {
            // origin/HEAD only names the default branch, and origin/main already has a local branch.
            Assert.That(
                branches,
                Is.EqualTo(new[]
                {
                    new BranchInfo("main", true),
                    new BranchInfo("feature", false, IsRemote: true),
                }));
            Assert.That(canCreateSameName, Is.True);
            await Assert.ThrowsAsync<ArgumentException>(
                async () => await service.ExecuteExclusiveAsync(
                    transaction => transaction.SwitchBranchAsync("origin/feature", CancellationToken.None),
                    CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(
                async () => await service.ExecuteExclusiveAsync(
                    transaction => transaction.SwitchBranchAsync("Feature", CancellationToken.None),
                    CancellationToken.None));
        });
    }

    [Test]
    public async Task SwitchBranchAsync_checks_out_an_origin_only_branch_and_tracks_it()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        await PublishOriginOnlyBranchAsync("feature", "feature\n");
        string originTip = (await RunGitAsync("rev-parse", "refs/remotes/origin/feature"))
            .Stdout.Trim();

        // A branch switch prefetches the LFS content of the target before it checks it out.
        await service.ExecuteExclusiveAsync(
            async transaction =>
            {
                await transaction.PrefetchBranchLfsObjectsAsync("feature", CancellationToken.None);
                await transaction.SwitchBranchAsync("feature", CancellationToken.None);
            },
            CancellationToken.None);

        string currentBranch = (await RunGitAsync("branch", "--show-current")).Stdout.Trim();
        string localTip = (await RunGitAsync("rev-parse", "refs/heads/feature")).Stdout.Trim();
        string upstream = (await RunGitAsync(
                "for-each-ref",
                "--format=%(upstream:short)",
                "refs/heads/feature"))
            .Stdout.Trim();
        Assert.Multiple(() =>
        {
            Assert.That(currentBranch, Is.EqualTo("feature"));
            Assert.That(localTip, Is.EqualTo(originTip));
            Assert.That(upstream, Is.EqualTo("origin/feature"));
            Assert.That(
                File.ReadAllText(Path.Combine(Root, "project.bep")),
                Is.EqualTo("feature\n"));
        });
    }

    [Test]
    public async Task Push_uses_the_configured_origin_destination_when_branch_names_differ()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string originRoot = await CreateBareRemoteAsync();
        var interceptingRunner = new InterceptingRunner(
            CreateRunner(),
            static (_, arguments, _) => GetGitSubcommand(arguments) == "push",
            async (_, _, _) => await RunGitAsync("switch", "main"),
            interceptOnMatch: 2);
        using var service = CreateService(runner: interceptingRunner);
        await PublishAsync(service, originRoot);
        await RunGitAsync("switch", "-c", "release");
        await RunGitAsync("branch", "--set-upstream-to=origin/main", "release");
        await RunGitAsync("update-ref", "-d", "refs/remotes/origin/main");
        await CommitFileAsync("project.bep", "release\n", "release update");
        string releaseTip = (await RunGitAsync("rev-parse", "refs/heads/release"))
            .Stdout.Trim();

        RemoteOpResult result = await service.PushAsync(
            progress: null,
            CancellationToken.None);
        string originMain = await ReadRemoteRefAsync(originRoot, "refs/heads/main");
        string originRelease = await ListRemoteRefAsync(originRoot, "refs/heads/release");
        string upstream = (await RunGitAsync(
                "for-each-ref",
                "--format=%(upstream:short)",
                "refs/heads/release"))
            .Stdout.Trim();
        string currentBranch = (await RunGitAsync("branch", "--show-current")).Stdout.Trim();

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(interceptingRunner.InterceptionCount, Is.EqualTo(1));
            Assert.That(currentBranch, Is.EqualTo("main"));
            Assert.That(originMain, Is.EqualTo(releaseTip));
            Assert.That(originRelease, Is.Empty);
            Assert.That(upstream, Is.EqualTo("origin/main"));
        });
    }

    [Test]
    public async Task Push_preserves_other_remote_tracking_and_targets_same_named_origin_branch()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string originRoot = await CreateBareRemoteAsync();
        string upstreamRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, originRoot);
        string originMainBefore = await ReadRemoteRefAsync(originRoot, "refs/heads/main");
        await RunGitAsync("remote", "add", "upstream", upstreamRoot);
        await RunGitAsync("switch", "-c", "release");
        await RunGitAsync("push", "upstream", "refs/heads/release:refs/heads/integration");
        await RunGitAsync("branch", "--set-upstream-to=upstream/integration", "release");
        await RunGitAsync("update-ref", "-d", "refs/remotes/upstream/integration");
        string upstreamIntegrationBefore = await ReadRemoteRefAsync(
            upstreamRoot,
            "refs/heads/integration");
        await CommitFileAsync("project.bep", "release\n", "release update");
        string releaseTip = (await RunGitAsync("rev-parse", "refs/heads/release"))
            .Stdout.Trim();

        RemoteOpResult result = await service.PushAsync(
            progress: null,
            CancellationToken.None);
        string originMainAfter = await ReadRemoteRefAsync(originRoot, "refs/heads/main");
        string originRelease = await ReadRemoteRefAsync(originRoot, "refs/heads/release");
        string upstreamIntegrationAfter = await ReadRemoteRefAsync(
            upstreamRoot,
            "refs/heads/integration");
        string upstream = (await RunGitAsync(
                "for-each-ref",
                "--format=%(upstream:short)",
                "refs/heads/release"))
            .Stdout.Trim();

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(originMainAfter, Is.EqualTo(originMainBefore));
            Assert.That(originRelease, Is.EqualTo(releaseTip));
            Assert.That(upstreamIntegrationAfter, Is.EqualTo(upstreamIntegrationBefore));
            Assert.That(upstream, Is.EqualTo("upstream/integration"));
        });
    }

    [Test]
    public async Task SetRemote_keeps_separate_push_urls()
    {
        // Like git remote set-url, changing the URL leaves push URLs the user configured on purpose.
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string originalRemote = await CreateBareRemoteAsync();
        string pushRemote = await CreateBareRemoteAsync();
        string secondPushRemote = await CreateBareRemoteAsync();
        string replacementRemote = await CreateBareRemoteAsync();
        using var service = CreateService();
        await service.SetRemoteAsync(originalRemote, CancellationToken.None);
        await RunGitAsync(
            "remote",
            "set-url",
            "--push",
            "origin",
            pushRemote);
        await RunGitAsync(
            "remote",
            "set-url",
            "--add",
            "--push",
            "origin",
            secondPushRemote);

        await service.SetRemoteAsync(replacementRemote, CancellationToken.None);
        string fetchUrl = (await RunGitAsync("remote", "get-url", "origin")).Stdout.Trim();
        string[] pushUrls = (await RunGitAsync(
                "remote",
                "get-url",
                "--push",
                "--all",
                "origin"))
            .Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Multiple(() =>
        {
            Assert.That(fetchUrl, Is.EqualTo(replacementRemote));
            Assert.That(pushUrls, Is.EqualTo(new[] { pushRemote, secondPushRemote }));
        });
    }

    [Test]
    public async Task PullFastForward_updates_the_worktree_from_a_local_bare_remote()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        RepositoryInfo peer = await CloneRemoteAsync(remoteRoot);
        await CommitInRepositoryAsync(peer, "project.bep", "from peer\n", "peer update");
        var progress = new RecordingProgress();

        RemoteOpResult pull = await PullAsync(service, progress);

        Assert.Multiple(() =>
        {
            Assert.That(pull, Is.TypeOf<RemoteOpResult.Success>());
            Assert.That(progress.Messages, Has.Some.Contains("Counting objects:"));
            Assert.That(
                File.ReadAllText(Path.Combine(Root, "project.bep")),
                Is.EqualTo("from peer\n"));
        });
    }

    [Test]
    public async Task Lfs_upload_and_prefetch_report_progress_with_redirected_output()
    {
        try
        {
            await RunGitAsync("lfs", "version");
        }
        catch (GitOperationException)
        {
            Assert.Ignore("Git LFS is not installed");
        }

        await CommitFileAsync("project.bep", "initial\n", "initial");
        string remoteRoot = await CreateBareRemoteAsync();
        using var service = CreateService();
        await PublishAsync(service, remoteRoot);
        RepositoryInfo peer = await CloneRemoteAsync(remoteRoot);

        await RunGitAsync("lfs", "install", "--local");
        await RunGitAsync("lfs", "track", "*.mp4");
        await RunGitAsync("add", "--", ".gitattributes");
        await CommitFileAsync("media.mp4", "media bytes\n", "add LFS media");
        var uploadProgress = new RecordingProgress();
        RemoteOpResult push = await service.PushAsync(uploadProgress, CancellationToken.None);
        Assert.That(push, Is.TypeOf<RemoteOpResult.Success>());
        Assert.That(uploadProgress.Messages, Has.Some.StartsWith("Uploading LFS objects:"));

        using var peerService = new GitCliVersionControlService(
            CreateInstalledLocator(lfsInstalled: true), peer, watcher: null, _ => CreateRunner());
        var downloadProgress = new RecordingProgress();
        await peerService.ExecuteExclusiveAsync(async transaction =>
        {
            CheckedOutBranchTip tip = await transaction.GetCheckedOutBranchTipAsync(CancellationToken.None);
            PullPreflightResult preflight = await transaction.PreflightPullAsync(tip, CancellationToken.None);
            Assert.That(preflight.UpstreamCommit, Is.Not.Null);
            await transaction.PrefetchCommitLfsObjectsAsync(
                preflight.UpstreamCommit!, LfsPrefetchScope.RepositoryWide, CancellationToken.None, downloadProgress);
        }, CancellationToken.None);

        Assert.That(downloadProgress.Messages, Has.Some.StartsWith("Downloading LFS objects:"));
    }
