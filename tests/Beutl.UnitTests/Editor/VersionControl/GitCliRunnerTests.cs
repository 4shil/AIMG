using System.Diagnostics;
using System.Text;
using Beutl.Configuration;
using Beutl.Editor.VersionControl;
using Beutl.UnitTests.TestInfrastructure;
using Microsoft.Extensions.Time.Testing;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
public class GitCliRunnerTests : RealGitTestRepository
{
    [Test]
    public async Task Failed_process_start_clears_the_active_process_count()
    {
        string missingExecutable = Path.Combine(
            Root,
            $"missing-git-{Guid.NewGuid():N}");
        var runner = new GitCliRunner(missingExecutable);

        await Assert.ThrowsAsync<GitOperationException>(async () => await runner.RunAsync(
            Repository,
            ["status"],
            GitCommandOptions.Local,
            CancellationToken.None));
        Assert.That(runner.HasActiveProcess, Is.False);
    }

    [Test]
    public void CreateStartInfo_uses_argument_list_and_required_environment()
    {
        var runner = new GitCliRunner(GitPath);

        var startInfo = runner.CreateStartInfo(
            Repository,
            ["show", "--format=value with spaces", "HEAD"],
            GitExecutionPolicy.LocalTimeout);

        Assert.Multiple(() =>
        {
            Assert.That(startInfo.UseShellExecute, Is.False);
            Assert.That(startInfo.RedirectStandardInput, Is.True);
            Assert.That(startInfo.WorkingDirectory, Is.EqualTo(Repository.RepoRoot));
            Assert.That(startInfo.ArgumentList,
                Is.EqualTo(new[] { "show", "--format=value with spaces", "HEAD" }));
            Assert.That(startInfo.Environment["GIT_TERMINAL_PROMPT"], Is.EqualTo("0"));
            Assert.That(startInfo.Environment["GIT_OPTIONAL_LOCKS"], Is.EqualTo("0"));
            Assert.That(startInfo.Environment["GIT_LITERAL_PATHSPECS"], Is.EqualTo("1"));
            Assert.That(startInfo.Environment["LC_ALL"], Is.EqualTo("C"));
            Assert.That(startInfo.Environment.TryGetValue("GIT_CONFIG_GLOBAL", out string? globalConfig),
                Is.EqualTo(Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL") is not null));
            Assert.That(globalConfig, Is.EqualTo(Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL")));
            Assert.That(startInfo.Environment.TryGetValue("GIT_CONFIG_NOSYSTEM", out string? noSystemConfig),
                Is.EqualTo(Environment.GetEnvironmentVariable("GIT_CONFIG_NOSYSTEM") is not null));
            Assert.That(noSystemConfig, Is.EqualTo(Environment.GetEnvironmentVariable("GIT_CONFIG_NOSYSTEM")));
        });
    }

    [Test]
    [NonParallelizable]
    public async Task Push_uploads_lfs_media_with_a_minimal_mac_app_path()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.Ignore("This reproduces the PATH inherited by a macOS GUI application.");
        }
        if (!File.Exists("/opt/homebrew/bin/git-lfs") && !File.Exists("/usr/local/bin/git-lfs"))
        {
            Assert.Ignore("Git LFS must be installed in a standard Homebrew location.");
        }

        const string appPath = "/usr/bin:/bin:/usr/sbin:/sbin";
        string? originalPath = Environment.GetEnvironmentVariable("PATH");
        try
        {
            Environment.SetEnvironmentVariable("PATH", appPath);
            var locator = new GitInstallationLocator(new VersionControlConfig
            {
                GitExecutablePath = { Value = "/usr/bin/git" },
            });
            GitAvailability availability = await locator.LocateAsync();
            Assert.That(availability.LfsInstalled, Is.True,
                "Discovery must find Homebrew's Git LFS when it is absent from the app's PATH.");

            var runner = new GitCliRunner(
                availability.GitPath!, TimeSpan.FromSeconds(10), IsolatedGitEnvironment);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            Task<GitCommandResult> RunAsync(params string[] arguments)
                => runner.RunAsync(Repository, arguments, GitCommandOptions.Local, cancellation.Token);

            string bareRepository = Path.Combine(CreateTemporaryDirectory(), "remote.git");
            await RunAsync("init", "--bare", bareRepository);
            await RunAsync("remote", "add", "origin", bareRepository);
            await RunAsync("lfs", "install", "--local");
            await File.WriteAllTextAsync(Path.Combine(Root, ".gitattributes"),
                "*.dat filter=lfs diff=lfs merge=lfs -text\n");
            byte[] media = [0, 1, 2, 3, 255];
            await File.WriteAllBytesAsync(Path.Combine(Root, "media.dat"), media);
            await RunAsync("add", "--", ".gitattributes", "media.dat");
            await RunAsync("commit", "-m", "test: commit LFS media");
            GitCommandResult pointer = await RunAsync("show", "HEAD:media.dat");
            Assert.That(pointer.Stdout, Does.StartWith("version https://git-lfs.github.com/spec/v1\n"));

            await runner.RunAsync(Repository, ["push", "origin", "main"],
                GitCommandOptions.Network, cancellation.Token);

            string objectPath = Directory.EnumerateFiles(
                Path.Combine(bareRepository, "lfs", "objects"), "*", SearchOption.AllDirectories).Single();
            Assert.That(await File.ReadAllBytesAsync(objectPath, cancellation.Token), Is.EqualTo(media),
                "The pre-push hook must upload the media, not just its Git LFS pointer.");
            GitCommandResult remoteRef = await RunAsync(
                "-C", bareRepository, "rev-parse", "refs/heads/main");
            Assert.That(remoteRef.Stdout.Trim(), Is.EqualTo((await RunAsync("rev-parse", "HEAD")).Stdout.Trim()));
            Assert.That(Environment.GetEnvironmentVariable("PATH"), Is.EqualTo(appPath),
                "Only Git's child environment should change.");
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
        }
    }

    [Test]
    public void CreateStartInfo_removes_ambient_discovery_ceiling()
    {
        string? original = Environment.GetEnvironmentVariable("GIT_CEILING_DIRECTORIES");
        try
        {
            Environment.SetEnvironmentVariable("GIT_CEILING_DIRECTORIES", Repository.RepoRoot);
            var runner = new GitCliRunner(
                GitPath,
                TimeSpan.FromSeconds(10),
                IsolatedGitEnvironment);

            ProcessStartInfo startInfo = runner.CreateStartInfo(
                Repository,
                ["rev-parse", "--show-toplevel"],
                GitExecutionPolicy.LocalTimeout);

            Assert.That(startInfo.Environment.ContainsKey("GIT_CEILING_DIRECTORIES"), Is.False);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_CEILING_DIRECTORIES", original);
        }
    }

    [Test]
    public async Task LocalWithLfs_commands_use_caller_cancellation_without_local_timeout()
    {
        // SSH configuration is probed with the local deadline first. Allow Git to start on Windows,
        // then keep the caller deadline later so applying the local timeout to the command still fails.
        var runner = new GitCliRunner(
            GitPath,
            TimeSpan.FromSeconds(2),
            IsolatedGitEnvironment);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await runner.RunAsync(
            Repository,
            ["-c", "alias.wait=!sleep 30", "wait"],
            new GitCommandOptions(GitCommandExecutionKind.LocalWithLfs),
            cancellation.Token));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CreateStartInfo_adds_batch_mode_for_default_open_ssh(
        bool localWithLfs)
    {
        GitCliRunner runner = CreateSshIsolatedRunner();
        GitCommandOptions options = localWithLfs
            ? new GitCommandOptions(GitCommandExecutionKind.LocalWithLfs)
            : GitCommandOptions.Network;

        var startInfo = await runner.CreateStartInfoAsync(
            Repository,
            ["push", "origin", "HEAD"],
            options);

        Assert.That(
            startInfo.Environment["GIT_SSH_COMMAND"],
            Is.EqualTo("ssh -oBatchMode=yes"));
    }

    [TestCase("GIT_SSH_COMMAND", "custom-ssh --identity test-key")]
    [TestCase("GIT_SSH", "custom-ssh")]
    [TestCase("GIT_SSH_VARIANT", "plink")]
    public async Task CreateStartInfo_preserves_inherited_ssh_environment(
        string variable,
        string value)
    {
        Dictionary<string, string?> environment = CreateSshIsolatedEnvironment();
        environment[variable] = value;
        var runner = new GitCliRunner(
            GitPath,
            TimeSpan.FromSeconds(10),
            environment);

        var startInfo = await runner.CreateStartInfoAsync(
            Repository,
            ["push", "origin", "HEAD"],
            GitCommandOptions.Network);

        Assert.Multiple(() =>
        {
            Assert.That(startInfo.Environment[variable], Is.EqualTo(value));
            if (variable != "GIT_SSH_COMMAND")
            {
                Assert.That(startInfo.Environment.ContainsKey("GIT_SSH_COMMAND"), Is.False);
            }
        });
    }

    [Test]
    public async Task CreateStartInfo_adds_batch_mode_for_inherited_open_ssh_variant()
    {
        Dictionary<string, string?> environment = CreateSshIsolatedEnvironment();
        environment["GIT_SSH_VARIANT"] = "ssh";
        var runner = new GitCliRunner(
            GitPath,
            TimeSpan.FromSeconds(10),
            environment);

        var startInfo = await runner.CreateStartInfoAsync(
            Repository,
            ["push", "origin", "HEAD"],
            GitCommandOptions.Network);

        Assert.Multiple(() =>
        {
            Assert.That(startInfo.Environment["GIT_SSH_VARIANT"], Is.EqualTo("ssh"));
            Assert.That(
                startInfo.Environment["GIT_SSH_COMMAND"],
                Is.EqualTo("ssh -oBatchMode=yes"));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CreateStartInfo_preserves_repository_or_global_core_ssh_command(
        bool useGlobalConfig)
    {
        const string customSshCommand = "custom-ssh-wrapper --nonstandard-option";
        Dictionary<string, string?> environment = CreateSshIsolatedEnvironment();
        if (useGlobalConfig)
        {
            string globalConfigPath = Path.Combine(CreateTemporaryDirectory(), "gitconfig");
            await RunGitAsync(
                "config",
                "--file",
                globalConfigPath,
                "core.sshCommand",
                customSshCommand);
            environment["GIT_CONFIG_GLOBAL"] = globalConfigPath;
        }
        else
        {
            await RunGitAsync("config", "core.sshCommand", customSshCommand);
        }

        var runner = new GitCliRunner(
            GitPath,
            TimeSpan.FromSeconds(10),
            environment);

        var startInfo = await runner.CreateStartInfoAsync(
            Repository,
            ["push", "origin", "HEAD"],
            GitCommandOptions.Network);

        Assert.That(startInfo.Environment.ContainsKey("GIT_SSH_COMMAND"), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CreateStartInfo_preserves_repository_or_global_ssh_variant(
        bool useGlobalConfig)
    {
        Dictionary<string, string?> environment = CreateSshIsolatedEnvironment();
        if (useGlobalConfig)
        {
            string globalConfigPath = Path.Combine(CreateTemporaryDirectory(), "gitconfig");
            await RunGitAsync(
                "config",
                "--file",
                globalConfigPath,
                "ssh.variant",
                "plink");
            environment["GIT_CONFIG_GLOBAL"] = globalConfigPath;
        }
        else
        {
            await RunGitAsync("config", "ssh.variant", "plink");
        }

        var runner = new GitCliRunner(
            GitPath,
            TimeSpan.FromSeconds(10),
            environment);

        var startInfo = await runner.CreateStartInfoAsync(
            Repository,
            ["push", "origin", "HEAD"],
            GitCommandOptions.Network);

        Assert.That(startInfo.Environment.ContainsKey("GIT_SSH_COMMAND"), Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CreateStartInfo_adds_batch_mode_for_repository_or_global_open_ssh_variant(
        bool useGlobalConfig)
    {
        Dictionary<string, string?> environment = CreateSshIsolatedEnvironment();
        if (useGlobalConfig)
        {
            string globalConfigPath = Path.Combine(CreateTemporaryDirectory(), "gitconfig");
            await RunGitAsync(
                "config",
                "--file",
                globalConfigPath,
                "ssh.variant",
                "ssh");
            environment["GIT_CONFIG_GLOBAL"] = globalConfigPath;
        }
        else
        {
            await RunGitAsync("config", "ssh.variant", "ssh");
        }

        var runner = new GitCliRunner(
            GitPath,
            TimeSpan.FromSeconds(10),
            environment);

        var startInfo = await runner.CreateStartInfoAsync(
            Repository,
            ["push", "origin", "HEAD"],
            GitCommandOptions.Network);

        Assert.That(
            startInfo.Environment["GIT_SSH_COMMAND"],
            Is.EqualTo("ssh -oBatchMode=yes"));
    }

    [Test]
    public async Task Per_command_environment_overrides_constructor_environment()
    {
        const string constructorIndex = "/constructor/index";
        const string commandIndex = "/command/index";
        Dictionary<string, string?> environment = CreateSshIsolatedEnvironment();
        environment["GIT_INDEX_FILE"] = constructorIndex;
        var runner = new GitCliRunner(
            GitPath,
            TimeSpan.FromSeconds(10),
            environment);
        var options = new GitCommandOptions(
            GitCommandExecutionKind.Local,
            new Dictionary<string, string?>
            {
                ["GIT_INDEX_FILE"] = commandIndex,
                ["GIT_TERMINAL_PROMPT"] = "1",
            });

        var startInfo = await runner.CreateStartInfoAsync(
            Repository,
            ["status"],
            options);

        Assert.Multiple(() =>
        {
            Assert.That(startInfo.Environment["GIT_INDEX_FILE"], Is.EqualTo(commandIndex));
            Assert.That(startInfo.Environment["GIT_TERMINAL_PROMPT"], Is.EqualTo("0"));
        });
    }

    [Test]
    [NonParallelizable]
    public async Task CreateStartInfo_removes_ambient_repository_and_identity_environment_before_overrides()
    {
        string[] localEnvironmentVariables =
        [
            "GIT_ALTERNATE_OBJECT_DIRECTORIES",
            "GIT_AUTHOR_DATE",
            "GIT_AUTHOR_EMAIL",
            "GIT_AUTHOR_NAME",
            "GIT_COMMITTER_DATE",
            "GIT_COMMITTER_EMAIL",
            "GIT_COMMITTER_NAME",
            "GIT_CONFIG",
            "GIT_CONFIG_PARAMETERS",
            "GIT_CONFIG_COUNT",
            "GIT_OBJECT_DIRECTORY",
            "GIT_DIR",
            "GIT_WORK_TREE",
            "GIT_IMPLICIT_WORK_TREE",
            "GIT_GRAFT_FILE",
            "GIT_INDEX_FILE",
            "GIT_NO_REPLACE_OBJECTS",
            "GIT_NAMESPACE",
            "GIT_REPLACE_REF_BASE",
            "GIT_PREFIX",
            "GIT_SHALLOW_FILE",
            "GIT_COMMON_DIR",
        ];
        var originalValues = localEnvironmentVariables.ToDictionary(
            static name => name,
            Environment.GetEnvironmentVariable);
        ProcessStartInfo startInfo;
        try
        {
            foreach (string name in localEnvironmentVariables)
            {
                Environment.SetEnvironmentVariable(name, "ambient-poison");
            }

            Dictionary<string, string?> constructorEnvironment =
                IsolatedGitEnvironment.ToDictionary(
                    static pair => pair.Key,
                    static pair => (string?)pair.Value);
            constructorEnvironment["GIT_INDEX_FILE"] = "/beutl/constructor-index";
            constructorEnvironment["GIT_AUTHOR_NAME"] = "Constructor Author";
            var runner = new GitCliRunner(
                GitPath,
                TimeSpan.FromSeconds(10),
                constructorEnvironment);
            var options = new GitCommandOptions(
                GitCommandExecutionKind.Local,
                new Dictionary<string, string?>
                {
                    ["GIT_COMMITTER_DATE"] = "2030-04-05T06:07:08Z",
                    ["GIT_COMMITTER_EMAIL"] = "command@example.invalid",
                    ["GIT_WORK_TREE"] = "/beutl/command-worktree",
                });

            startInfo = await runner.CreateStartInfoAsync(
                Repository,
                ["status"],
                options);
        }
        finally
        {
            foreach ((string name, string? value) in originalValues)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }

        Assert.Multiple(() =>
        {
            Assert.That(
                startInfo.Environment["GIT_INDEX_FILE"],
                Is.EqualTo("/beutl/constructor-index"));
            Assert.That(
                startInfo.Environment["GIT_WORK_TREE"],
                Is.EqualTo("/beutl/command-worktree"));
            Assert.That(
                startInfo.Environment["GIT_AUTHOR_NAME"],
                Is.EqualTo("Constructor Author"));
            Assert.That(
                startInfo.Environment["GIT_AUTHOR_DATE"],
                Is.EqualTo(IsolatedGitEnvironment["GIT_AUTHOR_DATE"]));
            Assert.That(
                startInfo.Environment["GIT_COMMITTER_DATE"],
                Is.EqualTo("2030-04-05T06:07:08Z"));
            Assert.That(
                startInfo.Environment["GIT_COMMITTER_EMAIL"],
                Is.EqualTo("command@example.invalid"));
            Assert.That(
                localEnvironmentVariables
                    .Except([
                        "GIT_AUTHOR_DATE",
                        "GIT_AUTHOR_NAME",
                        "GIT_COMMITTER_DATE",
                        "GIT_COMMITTER_EMAIL",
                        "GIT_INDEX_FILE",
                        "GIT_WORK_TREE",
                    ])
                    .Where(startInfo.Environment.ContainsKey),
                Is.Empty);
        });
    }

    [Test]
    [NonParallelizable]
    public async Task Push_ignores_ambient_namespace_and_updates_the_normal_bare_ref()
    {
        await CommitFileAsync("namespace.txt", "normal namespace\n", "initial");
        string bareRepository = Path.Combine(CreateTemporaryDirectory(), "remote.git");
        await RunGitAsync("init", "--bare", bareRepository);
        await RunGitAsync("remote", "add", "namespace-target", bareRepository);

        string? originalNamespace = Environment.GetEnvironmentVariable("GIT_NAMESPACE");
        try
        {
            Environment.SetEnvironmentVariable("GIT_NAMESPACE", "ambient-poison");
            await RunGitAsync(
                "push",
                "namespace-target",
                "HEAD:refs/heads/main");
        }
        finally
        {
            Environment.SetEnvironmentVariable("GIT_NAMESPACE", originalNamespace);
        }

        GitCommandResult normalRef = await RunGitAsync(
            "-C",
            bareRepository,
            "rev-parse",
            "--verify",
            "refs/heads/main");

        Assert.Multiple(() =>
        {
            Assert.That(normalRef.Stdout.Trim(), Has.Length.EqualTo(40));
            Assert.That(
                Directory.Exists(Path.Combine(
                    bareRepository,
                    "refs",
                    "namespaces",
                    "ambient-poison")),
                Is.False);
        });
    }

    [Test]
    public void SplitNullSeparated_preserves_spaces_and_omits_terminal_empty_record()
    {
        IReadOnlyList<string> values = GitCliRunner.SplitNullSeparated("one\0two words\0three\0");

        Assert.That(values, Is.EqualTo(new[] { "one", "two words", "three" }));
    }

    [Test]
    public async Task RunAsync_writes_explicit_null_separated_standard_input()
    {
        string excludePath = Path.Combine(Root, ".git", "info", "exclude");
        await File.AppendAllTextAsync(excludePath, "ignored-*\nignored dir/\n");

        GitCommandResult result = await Runner.RunAsync(
            Repository,
            ["check-ignore", "--stdin", "-z"],
            new GitCommandOptions(
                GitCommandExecutionKind.Local,
                StandardInput: "ignored-file\0ignored dir/file.txt\0visible.txt\0",
                UseLiteralPathspecs: false),
            CancellationToken.None);

        Assert.That(
            GitCliRunner.SplitNullSeparated(result.Stdout),
            Is.EqualTo(new[] { "ignored-file", "ignored dir/file.txt" }));
    }

    [Test]
    public async Task RunAsync_closes_standard_input_when_payload_is_null()
    {
        GitCommandResult result = await Runner.RunAsync(
            Repository,
            ["hash-object", "--stdin"],
            GitCommandOptions.Local,
            CancellationToken.None);

        Assert.That(
            result.Stdout.Trim(),
            Is.EqualTo("e69de29bb2d1d6434b8b29ae775ad8c2e48c5391"));
    }

    [Test]
    public async Task Progress_reader_reports_carriage_return_updates_and_preserves_stderr()
    {
        const string stderr = "Counting objects: 10%\rCounting objects: 100%\r\nDone\n";
        var progress = new RecordingProgress();

        string captured = await GitCliRunner.ReadStandardErrorAsync(
            new StringReader(stderr),
            progress);

        Assert.Multiple(() =>
        {
            Assert.That(captured, Is.EqualTo(stderr));
            Assert.That(
                progress.Messages,
                Is.EqualTo(new[]
                {
                    "Counting objects: 10%",
                    "Counting objects: 100%",
                    "Done",
                }));
        });
    }

    [Test]
    public async Task Progress_reader_retains_only_a_bounded_stderr_tail()
    {
        // A push streams sideband progress for the whole operation; the failure it is classified by
        // is what Git prints last, so the tail is what has to survive the cap.
        string noise = string.Join(
            '\n',
            Enumerable.Range(0, 20_000).Select(static index => $"Receiving objects: {index}"));
        const string Failure = "fatal: the remote end hung up unexpectedly";
        var progress = new RecordingProgress();

        string captured = await GitCliRunner.ReadStandardErrorAsync(
            new StringReader($"{noise}\n{Failure}\n"),
            progress);

        Assert.Multiple(() =>
        {
            Assert.That(captured, Has.Length.LessThanOrEqualTo(GitCliRunner.MaxRetainedStandardErrorLength));
            Assert.That(captured, Does.Contain(Failure));
            Assert.That(progress.Messages, Has.Count.EqualTo(20_001));
            Assert.That(progress.Messages[^1], Is.EqualTo(Failure));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Git_process_stderr_retains_only_the_bounded_tail_with_or_without_progress(
        bool reportProgress)
    {
        const string Start = "stderr-start";
        const string Tail = "fatal: stderr-tail";
        var runner = new GitCliRunner(
            GitPath,
            TimeSpan.FromSeconds(10),
            IsolatedGitEnvironment);
        var progress = reportProgress ? new RecordingProgress() : null;
        string command = $"printf '{Start}\\n' >&2; "
                         + "i=0; while [ \"$i\" -lt 70000 ]; do "
                         + "printf x >&2; i=$((i+1)); done; "
                         + $"printf '\\n{Tail}\\n' >&2; exit 7";

        GitOperationException? exception = await Assert.ThrowsAsync<GitOperationException>(
            async () => await runner.RunAsync(
                Repository,
                ["-c", $"alias.noisy=!{command}", "noisy"],
                GitCommandOptions.Local,
                CancellationToken.None,
                progress));

        Assert.Multiple(() =>
        {
            Assert.That(
                exception!.Stderr,
                Has.Length.LessThanOrEqualTo(GitCliRunner.MaxRetainedStandardErrorLength));
            Assert.That(exception.Stderr, Does.Not.Contain(Start));
            Assert.That(exception.Stderr, Does.Contain(Tail));
            if (progress is not null)
            {
                Assert.That(progress.Messages[0], Is.EqualTo(Start));
                Assert.That(progress.Messages[^1], Is.EqualTo(Tail));
            }
        });
    }

    [Test]
    public async Task Progress_reader_omits_a_record_that_never_reaches_a_safe_delimiter()
    {
        // A transport helper can write megabytes without a CR/LF; buffering that whole record would
        // hand the caller one huge string.
        string record = new('x', GitCliRunner.MaxProgressRecordLength * 3);
        var progress = new RecordingProgress();

        string captured = await GitCliRunner.ReadStandardErrorAsync(
            new StringReader(record),
            progress);

        Assert.Multiple(() =>
        {
            Assert.That(
                progress.Messages,
                Is.EqualTo(new[]
                {
                    "[progress record omitted because it exceeded the retention limit]",
                }));
            Assert.That(captured, Is.EqualTo(record));
        });
    }

    [Test]
    public async Task Stderr_reader_replaces_an_oversized_record_and_preserves_its_delimiters()
    {
        const string Prefix = "fatal: earlier diagnostic\n";
        const string Suffix = "fatal: final diagnostic\n";
        const string Omitted =
            "[stderr record omitted because it exceeded the retention limit]";
        string oversized = new('x', GitCliRunner.MaxRetainedStandardErrorLength + 1);

        string captured = await GitCliRunner.ReadStandardErrorAsync(
            new StringReader(Prefix + oversized + "\r\n" + Suffix),
            progress: null);

        Assert.That(captured, Is.EqualTo(Omitted + "\r\n" + Suffix));
        Assert.That(
            captured,
            Has.Length.LessThanOrEqualTo(GitCliRunner.MaxRetainedStandardErrorLength));
    }

    [Test]
    public async Task Stderr_reader_treats_crlf_as_one_delimiter_at_the_retention_boundary()
    {
        const string Omitted =
            "[stderr record omitted because it exceeded the retention limit]";
        string exactLimit = new string(
                                'x',
                                GitCliRunner.MaxRetainedStandardErrorLength - 2)
                            + "\r\n";
        string overLimit = new string(
                               'x',
                               GitCliRunner.MaxRetainedStandardErrorLength - 1)
                           + "\r\n";

        string retained = await GitCliRunner.ReadStandardErrorAsync(
            new StringReader(exactLimit),
            progress: null);
        string omitted = await GitCliRunner.ReadStandardErrorAsync(
            new StringReader(overLimit),
            progress: null);

        Assert.Multiple(() =>
        {
            Assert.That(retained, Is.EqualTo(exactLimit));
            Assert.That(omitted, Is.EqualTo(Omitted + "\r\n"));
        });
    }

    [Test]
    public async Task Stderr_reader_preserves_a_delimiter_when_redaction_expands_past_the_limit()
    {
        const string Omitted =
            "[stderr record omitted because it exceeded the retention limit]";
        const string Url = "https://example.invalid/repository?x";
        string record = new string(
                            'x',
                            GitCliRunner.MaxRetainedStandardErrorLength - Url.Length - 2)
                        + " "
                        + Url
                        + "\n";

        string captured = await GitCliRunner.ReadStandardErrorAsync(
            new StringReader(record),
            progress: null);

        Assert.That(captured, Is.EqualTo(Omitted + "\n"));
    }

    [Test]
    public void Path_probe_finds_an_executable_without_the_which_utility()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"beutl-path-probe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            string executable = Path.Combine(
                directory,
                OperatingSystem.IsWindows() ? "git.exe" : "git");
            File.WriteAllText(executable, string.Empty);

            IReadOnlyList<string> found = ProcessGitInstallationProbe.FindOnPath(
                "git",
                string.Join(Path.PathSeparator, [Path.GetTempPath(), directory]),
                ".COM;.EXE;.BAT");
            IReadOnlyList<string> missing = ProcessGitInstallationProbe.FindOnPath(
                "definitely-not-installed",
                directory,
                ".COM;.EXE;.BAT");

            Assert.Multiple(() =>
            {
                Assert.That(found, Is.EqualTo(new[] { executable }).Using<string>(
                    (IEqualityComparer<string>)(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)));
                Assert.That(missing, Is.Empty);
            });
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [TestCase(
        "https://user:super-secret-token@example.invalid/repo.git/",
        "https://***@example.invalid/repo.git/")]
    [TestCase(
        "https://example.invalid/repo.git?access_token=super-secret-token",
        "https://example.invalid/repo.git?***")]
    [TestCase(
        "https://example.invalid/repo.git#access_token=super-secret-token",
        "https://example.invalid/repo.git#***")]
    public async Task Progress_reader_redacts_url_credentials_before_reporting_or_returning_stderr(
        string remoteUrl,
        string redactedUrl)
    {
        const string secret = "super-secret-token";
        string stderr = $"fatal: Authentication failed for '{remoteUrl}'\n";
        var progress = new RecordingProgress();

        string captured = await GitCliRunner.ReadStandardErrorAsync(
            new StringReader(stderr),
            progress);

        Assert.Multiple(() =>
        {
            Assert.That(captured, Does.Not.Contain(secret));
            Assert.That(progress.Messages, Has.Count.EqualTo(1));
            Assert.That(progress.Messages[0], Does.Not.Contain(secret));
            Assert.That(
                progress.Messages[0],
                Does.Contain(redactedUrl));
        });
    }

    [TestCase("https://user:boundary-secret@example.invalid/repo.git")]
    [TestCase("https://example.invalid/repo.git?access_token=boundary-secret")]
    public async Task Progress_reader_never_retains_a_credential_from_the_middle_of_an_oversized_record(
        string credentialUrl)
    {
        const string Secret = "boundary-secret";
        int paddingLength = GitCliRunner.MaxRetainedStandardErrorLength + 5
                            - credentialUrl.Length;
        string stderr = credentialUrl
                        + new string('x', paddingLength)
                        + "\nfatal: operation failed\n";
        var progress = new RecordingProgress();

        string captured = await GitCliRunner.ReadStandardErrorAsync(
            new StringReader(stderr),
            progress);

        Assert.Multiple(() =>
        {
            Assert.That(captured, Does.Not.Contain(Secret));
            Assert.That(captured, Does.Contain("stderr record omitted"));
            Assert.That(captured, Does.Contain("fatal: operation failed"));
            Assert.That(
                progress.Messages.All(message => !message.Contains(Secret, StringComparison.Ordinal)),
                Is.True);
            Assert.That(progress.Messages, Does.Contain("[progress record omitted because it exceeded the retention limit]"));
        });
    }

    [Test]
    public async Task Nonzero_exit_throws_typed_error_with_verbatim_stderr()
    {
        GitOperationException? exception = await Assert.ThrowsAsync<GitOperationException>(
            async () => await RunGitAsync("rev-parse", "--verify", "definitely-not-a-ref"));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.ExitCode, Is.Not.Zero);
            Assert.That(exception.Stderr, Is.Not.Empty.And.EndsWith("\n"));
        });
    }

    [Test]
    public async Task Cancellation_kills_a_waiting_git_process()
    {
        var runner = CreateRunner(TimeSpan.FromSeconds(10));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAsync<OperationCanceledException>(
            async () => await runner.RunAsync(
                Repository,
                ["-c", "alias.wait=!printf output; sleep 30", "wait"],
                GitCommandOptions.Local with { MaxStdoutBytes = 1 },
                cancellation.Token));
        Assert.That(runner.HasActiveProcess, Is.False);
        GitCommandResult followUp = await runner.RunAsync(
            Repository, ["--version"], GitCommandOptions.Local).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(followUp.ExitCode, Is.Zero);
    }

    // After the command exits, a process it left behind can hold its pipes: a hook's background job,
    // or an SSH connection master that keeps stderr. Only the drain period is waited for, whatever the
    // command's deadline, and what was read is returned.
    [TestCase(false)]
    [TestCase(true)]
    public async Task Exited_command_returns_its_result_while_a_descendant_holds_stderr(bool unbounded)
    {
        RequireUnixShell();

        string pidPath = Path.Combine(CreateTemporaryDirectory(), "descendant.pid");
        var runner = new GitCliRunner("/bin/sh", TimeSpan.FromSeconds(30), IsolatedGitEnvironment);
        var stopwatch = Stopwatch.StartNew();
        Task<GitCommandResult> runTask = runner.RunAsync(
            Repository,
            ["-c", "sleep 30 > /dev/null & " + RecordBackgroundProcess + "printf done; printf diagnostic >&2"],
            WithRecordedProcessPath(pidPath) with { ExecutionKind = LocalKind(unbounded) },
            CancellationToken.None);
        RecordedProcess? descendant = null;

        try
        {
            descendant = await WaitForRecordedProcessAsync(pidPath);
            GitCommandResult result = await runTask.WaitAsync(TimeSpan.FromSeconds(8));
            stopwatch.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(descendant, Is.Not.Null);
                Assert.That(result.ExitCode, Is.Zero);
                Assert.That(result.Stdout, Is.EqualTo("done"));
                Assert.That(result.StdoutTruncated, Is.False);
                Assert.That(result.Stderr, Is.EqualTo("diagnostic"));
                Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(4)));
                Assert.That(runner.HasActiveProcess, Is.False);
            });
        }
        finally
        {
            await KillRecordedProcessAsync(descendant);
            await ObserveAsync(runTask);
        }
    }

    // Stdout still held after the exit cannot be read to its end. A caller without a limit needs all
    // of it, so the command fails instead of handing back part of it as complete.
    [TestCase(false)]
    [TestCase(true)]
    public async Task Exited_command_fails_when_a_descendant_holds_stdout_without_a_limit(bool unbounded)
    {
        RequireUnixShell();

        string pidPath = Path.Combine(CreateTemporaryDirectory(), "descendant.pid");
        var runner = new GitCliRunner("/bin/sh", TimeSpan.FromSeconds(30), IsolatedGitEnvironment);
        string lockPath = await CreateStaleIndexLockAsync();
        var stopwatch = Stopwatch.StartNew();
        Task<GitCommandResult> runTask = runner.RunAsync(
            Repository,
            ["-c", "sleep 30 & " + RecordBackgroundProcess + "printf done"],
            WithRecordedProcessPath(pidPath) with { ExecutionKind = LocalKind(unbounded) },
            CancellationToken.None);
        RecordedProcess? descendant = null;

        try
        {
            descendant = await WaitForRecordedProcessAsync(pidPath);
            GitOperationException? exception = await Assert.ThrowsAsync<GitOperationException>(
                async () => await runTask.WaitAsync(TimeSpan.FromSeconds(8)));
            stopwatch.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(descendant, Is.Not.Null);
                Assert.That(exception!.ExitCode, Is.EqualTo(GitCliRunner.IncompleteStdoutExitCode));
                Assert.That(exception.Stderr, Does.Contain("not read to its end"));
                Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(4)));
                Assert.That(runner.HasActiveProcess, Is.False);
                Assert.That(runner.GetRecoverableRepositoryLock(Repository)?.LockPath, Is.EqualTo(lockPath));
            });
            await AssertFollowUpCommandRunsAsync(runner);
        }
        finally
        {
            await KillRecordedProcessAsync(descendant);
            await ObserveAsync(runTask);
        }
    }

    // A caller that set a limit already treats truncated output as incomplete.
    [Test]
    public async Task Exited_command_marks_limited_stdout_still_held_by_a_descendant_as_truncated()
    {
        RequireUnixShell();

        string pidPath = Path.Combine(CreateTemporaryDirectory(), "descendant.pid");
        var runner = new GitCliRunner("/bin/sh", TimeSpan.FromSeconds(30), IsolatedGitEnvironment);
        var stopwatch = Stopwatch.StartNew();
        Task<GitCommandResult> runTask = runner.RunAsync(
            Repository,
            ["-c", "sleep 30 & " + RecordBackgroundProcess + "printf done"],
            WithRecordedProcessPath(pidPath) with { MaxStdoutBytes = 1024 },
            CancellationToken.None);
        RecordedProcess? descendant = null;

        try
        {
            descendant = await WaitForRecordedProcessAsync(pidPath);
            GitCommandResult result = await runTask.WaitAsync(TimeSpan.FromSeconds(8));
            stopwatch.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(descendant, Is.Not.Null);
                Assert.That(result.ExitCode, Is.Zero);
                Assert.That(result.Stdout, Is.EqualTo("done"));
                Assert.That(result.StdoutTruncated, Is.True);
                Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(4)));
            });
        }
        finally
        {
            await KillRecordedProcessAsync(descendant);
            await ObserveAsync(runTask);
        }
    }

    // The orphan's parent exited before the kill, so on Unix killing the command's tree cannot reach
    // it while it holds the pipes. The runner stops reading after the drain period.
    [Test]
    public async Task Local_timeout_bounds_the_drain_of_pipes_held_by_an_orphan_the_kill_misses()
    {
        RequireUnixShell();

        string pidPath = Path.Combine(CreateTemporaryDirectory(), "orphan.pid");
        var runner = new GitCliRunner("/bin/sh", TimeSpan.FromSeconds(1), IsolatedGitEnvironment);
        var stopwatch = Stopwatch.StartNew();
        Task<GitCommandResult> runTask = runner.RunAsync(
            Repository,
            ["-c", StartPipeHoldingOrphan + "exec sleep 30"],
            WithRecordedProcessPath(pidPath),
            CancellationToken.None);
        RecordedProcess? orphan = null;
        string lockPath = await CreateStaleIndexLockAsync();

        try
        {
            orphan = await WaitForRecordedProcessAsync(pidPath);
            Assert.That(orphan, Is.Not.Null);
            await Assert.ThrowsAsync<TimeoutException>(
                async () => await runTask.WaitAsync(TimeSpan.FromSeconds(8)));
            stopwatch.Stop();

            Assert.Multiple(() =>
            {
                Assert.That(
                    runTask.IsCompleted,
                    Is.True,
                    "The runner must bound the drain instead of relying on the test safety timeout.");
                Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
                Assert.That(runner.HasActiveProcess, Is.False);
                Assert.That(runner.GetRecoverableRepositoryLock(Repository)?.LockPath, Is.EqualTo(lockPath));
            });
            await AssertFollowUpCommandRunsAsync(runner);
        }
        finally
        {
            await KillRecordedProcessAsync(orphan);
            await ObserveAsync(runTask);
        }
    }

    [Test]
    public async Task Caller_cancellation_bounds_the_drain_of_pipes_held_by_an_orphan_the_kill_misses()
