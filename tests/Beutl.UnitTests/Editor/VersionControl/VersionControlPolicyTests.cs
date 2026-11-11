using Beutl.Configuration;
using Beutl.Editor.VersionControl;
using Beutl.Graphics;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
[Parallelizable(ParallelScope.Self)]
public sealed class VersionControlPolicyTests : RealGitTestRepository
{
    [Test]
    public async Task InitializeAsync_awaits_large_media_notice_before_initial_add_and_commit()
    {
        var config = new VersionControlConfig
        {
            LargeMediaWarningThresholdMb = { Value = 1 },
        };
        var notices = new List<VersionControlPolicyNotice>();
        string mediaPath = Path.Combine(Root, "resources", "large.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(mediaPath)!);
        await File.WriteAllBytesAsync(mediaPath, new byte[(1024 * 1024) + 1]);
        using var service = CreateService(
            config,
            lfsInstalled: false,
            async notice =>
            {
                GitCommandResult staged = await RunGitAsync(
                    "diff",
                    "--cached",
                    "--name-only");
                Assert.That(staged.Stdout, Is.Empty);
                notices.Add(notice);
            });

        await service.InitializeAsync(
            new InitOptions(Repository, UseLfsWhenAvailable: false),
            CancellationToken.None);

        GitCommandResult count = await RunGitAsync("rev-list", "--count", "HEAD");
        Assert.Multiple(() =>
        {
            Assert.That(count.Stdout.Trim(), Is.EqualTo("1"));
            Assert.That(notices, Has.Count.EqualTo(1));
            Assert.That(notices[0], Is.TypeOf<VersionControlPolicyNotice.LargeMediaWithoutLfs>());
            Assert.That(
                ((VersionControlPolicyNotice.LargeMediaWithoutLfs)notices[0]).Path,
                Is.EqualTo("resources/large.mp4"));
        });
    }

    [Test]
    public async Task Large_media_without_lfs_warns_once_and_does_not_block_commits()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        var config = new VersionControlConfig
        {
            LargeMediaWarningThresholdMb = { Value = 1 },
        };
        var notices = new List<VersionControlPolicyNotice>();
        var recordingRunner = new RecordingGitCliRunner(Runner);
        using var service = CreateService(
            config,
            lfsInstalled: false,
            notice =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            },
            runner: recordingRunner);
        string mediaPath = Path.Combine(Root, "resources", "large.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(mediaPath)!);
        await File.WriteAllBytesAsync(mediaPath, new byte[(1024 * 1024) + 1]);

        CommitResult first = await service.CommitAllAsync(
            "large media",
            SnapshotKind.Manual,
            CancellationToken.None);
        await File.AppendAllTextAsync(mediaPath, "more");
        CommitResult second = await service.CommitAllAsync(
            "large media update",
            SnapshotKind.Manual,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.TypeOf<CommitResult.Committed>());
            Assert.That(second, Is.TypeOf<CommitResult.Committed>());
            Assert.That(notices, Has.Count.EqualTo(1));
            Assert.That(notices[0], Is.TypeOf<VersionControlPolicyNotice.LargeMediaWithoutLfs>());
            var notice = (VersionControlPolicyNotice.LargeMediaWithoutLfs)notices[0];
            Assert.That(notice.Path, Is.EqualTo("resources/large.mp4"));
            Assert.That(notice.SizeBytes, Is.GreaterThan(1024 * 1024));
            Assert.That(
                recordingRunner.Commands,
                Has.None.Matches<RecordedCommand>(static command =>
                    command?.Arguments.FirstOrDefault() == "check-attr"));
        });
    }

    [Test]
    public async Task Ignored_project_files_are_reported_once_and_left_out_of_snapshots()
    {
        await File.WriteAllTextAsync(
            Path.Combine(Root, ".gitignore"),
            "**/.beutl/\n*.[tT][mM][pP]\nfootage/\n*.wav\n");
        await CommitFileAsync("project.bep", "initial\n", "initial");
        await WriteProjectFileAsync("footage/clip.mp4", "clip\n");
        await WriteProjectFileAsync("audio/voice.wav", "voice\n");
        await WriteProjectFileAsync(".beutl/view-state.json", "{}\n");
        await WriteProjectFileAsync("render-cache.tmp", "scratch\n");
        var notices = new List<VersionControlPolicyNotice>();
        using var service = CreateService(
            new VersionControlConfig(),
            lfsInstalled: false,
            notice =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            });

        await WriteProjectFileAsync("project.bep", "first\n");
        CommitResult first = await service.CommitAllAsync(
            "first",
            SnapshotKind.Save,
            CancellationToken.None);
        await WriteProjectFileAsync("project.bep", "second\n");
        CommitResult second = await service.CommitAllAsync(
            "second",
            SnapshotKind.Save,
            CancellationToken.None);

        GitCommandResult trackedFiles = await RunGitAsync("ls-tree", "-r", "--name-only", "HEAD");
        Assert.Multiple(() =>
        {
            // The user's own ignore rules decide, as with plain Git; the snapshot is not refused.
            Assert.That(first, Is.TypeOf<CommitResult.Committed>());
            Assert.That(second, Is.TypeOf<CommitResult.Committed>());
            Assert.That(trackedFiles.Stdout, Does.Not.Contain("footage/"));
            Assert.That(trackedFiles.Stdout, Does.Not.Contain("voice.wav"));
            Assert.That(notices, Has.Count.EqualTo(1));
            Assert.That(
                notices.OfType<VersionControlPolicyNotice.IgnoredProjectFiles>().Single().Paths,
                Is.EquivalentTo(new[] { "audio/voice.wav", "footage/" }));
        });
    }

    // An empty listing waits for the next open, which still sees an ignore rule added meanwhile.
    [Test]
    public async Task An_empty_ignored_files_listing_runs_once_per_open()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        var runner = new RecordingGitCliRunner(Runner);
        var notices = new List<VersionControlPolicyNotice>();
        Task Present(VersionControlPolicyNotice notice)
        {
            notices.Add(notice);
            return Task.CompletedTask;
        }

        using (GitCliVersionControlService service = CreateService(
                   new VersionControlConfig(),
                   lfsInstalled: false,
                   Present,
                   runner: runner))
        {
            await WriteProjectFileAsync("project.bep", "first\n");
            await service.CommitAllAsync("first", SnapshotKind.Save, CancellationToken.None);
            await File.WriteAllTextAsync(Path.Combine(Root, ".gitignore"), "*.wav\n");
            await WriteProjectFileAsync("audio/voice.wav", "voice\n");
            await WriteProjectFileAsync("project.bep", "second\n");
            await service.CommitAllAsync("second", SnapshotKind.Save, CancellationToken.None);
        }

        int listingsInFirstOpen = runner.Commands.Count(static command =>
            GetGitSubcommand(command.Arguments) == "ls-files" && command.Arguments.Contains("--ignored"));
        using GitCliVersionControlService reopened = CreateService(
            new VersionControlConfig(),
            lfsInstalled: false,
            Present,
            runner: runner);
        await WriteProjectFileAsync("project.bep", "third\n");
        await reopened.CommitAllAsync("third", SnapshotKind.Save, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(listingsInFirstOpen, Is.EqualTo(1));
            Assert.That(
                notices.OfType<VersionControlPolicyNotice.IgnoredProjectFiles>().Single().Paths,
                Is.EqualTo(new[] { "audio/voice.wav" }));
        });
    }

    [Test]
    public async Task Ignored_project_files_notice_names_the_project_folder_an_enclosing_repository_ignores()
    {
        string projectRoot = Path.Combine(Root, "projects", "movie");
        Directory.CreateDirectory(projectRoot);
        await File.WriteAllTextAsync(Path.Combine(Root, ".gitignore"), "projects/\n");
        await RunGitAsync("add", "--", ".gitignore");
        await RunGitAsync("commit", "-m", "ignore projects");
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{}\n");
        var repository = new RepositoryInfo(Root, projectRoot);
        var notices = new List<VersionControlPolicyNotice>();
        using var service = CreateService(
            new VersionControlConfig(),
            lfsInstalled: false,
            notice =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            },
            repository: repository);

        // Nothing in an ignored folder ever shows as changed, so only the notice can tell.
        CommitResult result = await service.CommitAllAsync(
            "snapshot",
            SnapshotKind.Save,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.NoChanges>());
            Assert.That(
                notices.OfType<VersionControlPolicyNotice.IgnoredProjectFiles>().Single().Paths,
                Is.EqualTo(new[] { "projects/" }));
        });
    }

    [Test]
    public async Task Large_media_acknowledgement_failure_does_not_block_commit()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        await WriteLargeMediaAsync(Root, "resources/large.mp4");
        var notices = new List<VersionControlPolicyNotice>();
        var runner = new LargeMediaAcknowledgementFailingRunner(Runner);
        using var service = CreateService(
            CreateLargeMediaConfig(),
            lfsInstalled: false,
            notice =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            },
            runner: runner);

        CommitResult result = await service.CommitAllAsync(
            "large media",
            SnapshotKind.Manual,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.Committed>());
            Assert.That(notices, Has.Count.EqualTo(1));
            Assert.That(runner.AcknowledgementWriteAttempts, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Unrelated_lfs_rule_does_not_suppress_large_media_notice()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        await File.WriteAllTextAsync(
            Path.Combine(Root, ".gitattributes"),
            "assets/*.psd filter=lfs diff=lfs merge=lfs -text\n");
        await WriteLargeMediaAsync(Root, "resources/large.mp4");
        var notices = new List<VersionControlPolicyNotice>();
        using var service = CreateService(
            CreateLargeMediaConfig(),
            lfsInstalled: true,
            notice =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            });

        CommitResult result = await service.CommitAllAsync(
            "large media",
            SnapshotKind.Manual,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.Committed>());
            Assert.That(notices, Has.Count.EqualTo(1));
            Assert.That(
                notices.Single(),
                Is.EqualTo(new VersionControlPolicyNotice.LargeMediaWithoutLfs(
                    "resources/large.mp4",
                    (1024 * 1024) + 1)));
        });
    }

    [Test]
    public async Task Matching_lfs_rule_suppresses_large_media_notice()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        await File.WriteAllTextAsync(
            Path.Combine(Root, ".gitattributes"),
            "resources/*.mp4 filter=lfs diff=lfs merge=lfs -text\n");
        await WriteLargeMediaAsync(Root, "resources/large.mp4");
        var notices = new List<VersionControlPolicyNotice>();
        using var service = CreateService(
            CreateLargeMediaConfig(),
            lfsInstalled: true,
            notice =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            });

        CommitResult result = await service.CommitAllAsync(
            "large media",
            SnapshotKind.Manual,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.Committed>());
            Assert.That(notices, Is.Empty);
        });
    }

    [Test]
    public async Task Mixed_large_media_candidates_warn_for_first_uncovered_path()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        await File.WriteAllTextAsync(
            Path.Combine(Root, ".gitattributes"),
            "resources/*.mp4 filter=lfs diff=lfs merge=lfs -text\n");
        await WriteLargeMediaAsync(Root, "resources/01-covered.mp4");
        await WriteLargeMediaAsync(Root, "resources/02-uncovered.wav");
        var notices = new List<VersionControlPolicyNotice>();
        var recordingRunner = new RecordingGitCliRunner(Runner);
        using var service = CreateService(
            CreateLargeMediaConfig(),
            lfsInstalled: true,
            notice =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            },
            runner: recordingRunner);

        CommitResult result = await service.CommitAllAsync(
            "mixed media",
            SnapshotKind.Manual,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.Committed>());
            Assert.That(notices, Has.Count.EqualTo(1));
            Assert.That(
                notices.Single(),
                Is.EqualTo(new VersionControlPolicyNotice.LargeMediaWithoutLfs(
                    "resources/02-uncovered.wav",
                    (1024 * 1024) + 1)));
            RecordedCommand[] attributeQueries = recordingRunner.Commands
                .Where(static command => command.Arguments.FirstOrDefault() == "check-attr")
                .ToArray();
            Assert.That(attributeQueries, Has.Length.EqualTo(1));
            Assert.That(
                attributeQueries.Single().Options.StandardInput,
                Is.EqualTo("resources/01-covered.mp4\0resources/02-uncovered.wav\0"));
        });
    }

    [Test]
    public async Task Effective_lfs_query_chunks_all_covered_paths_below_the_capture_limit()
    {
        string[] paths = Enumerable.Range(0, 20_000)
            .Select(static index => $"resources/{index:D5}.mp4")
            .ToArray();
        var runner = new LfsAttributeEchoRunner();

        HashSet<string> covered = await GitCliVersionControlService.GetEffectiveLfsPathsAsync(
            Repository,
            runner,
            paths,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(covered.SetEquals(paths), Is.True);
            Assert.That(runner.Commands, Has.Count.EqualTo(3));
            Assert.That(
                runner.Commands,
                Has.All.Matches<RecordedCommand>(command =>
                    command is not null && command.Options.MaxStdoutBytes == 256 * 1024
                    && command.Options.StandardInput!
                        .Split('\0', StringSplitOptions.RemoveEmptyEntries)
                        .Sum(static path => System.Text.Encoding.UTF8.GetByteCount(path) + 12)
                    <= command.Options.MaxStdoutBytes));
        });
    }

    [Test]
    public async Task Truncated_custom_filter_preserves_the_valid_covered_prefix()
    {
        string[] paths = Enumerable.Range(0, 100)
            .Select(static index =>
                $"resources/{index:D3}-{new string('a', 2_480)}.mp4")
            .ToArray();
        var runner = new TruncatingCustomAttributeRunner();

        HashSet<string> covered = await GitCliVersionControlService.GetEffectiveLfsPathsAsync(
            Repository,
            runner,
            paths,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(runner.Commands, Has.Count.EqualTo(1));
            Assert.That(covered.SetEquals(paths.Take(99)), Is.True);
            Assert.That(covered.Contains(paths[^1]), Is.False);
        });
    }

    [Test]
    public async Task Nested_literal_path_uses_outer_repository_and_exact_null_terminated_input()
    {
        string projectDirectory = OperatingSystem.IsWindows()
            ? "nested project [literal]"
            : ":nested project\n[literal]";
        const string mediaRelativePath = "resources/movie [draft] #1.mp4";
        string nestedRoot = Path.Combine(Root, projectDirectory);
        await CommitFileAsync(
            $"{projectDirectory}/project.bep",
            "initial\n",
            "initial");
        await File.WriteAllTextAsync(
            Path.Combine(nestedRoot, ".gitattributes"),
            "resources/*.mp4 filter=lfs diff=lfs merge=lfs -text\n");
        await WriteLargeMediaAsync(nestedRoot, mediaRelativePath);
        var repository = new RepositoryInfo(Root, nestedRoot);
        var notices = new List<VersionControlPolicyNotice>();
        var recordingRunner = new RecordingGitCliRunner(Runner);
        using var service = CreateService(
            CreateLargeMediaConfig(),
            lfsInstalled: true,
            notice =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            },
            repository,
            recordingRunner);

        CommitResult result = await service.CommitAllAsync(
            "literal media",
            SnapshotKind.Manual,
            CancellationToken.None);

        RecordedCommand query = recordingRunner.Commands.Single(static command =>
            command.Arguments.FirstOrDefault() == "check-attr");
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.Committed>());
            Assert.That(notices, Is.Empty);
            Assert.That(query.Repository, Is.EqualTo(repository));
            Assert.That(
                query.Arguments,
                Is.EqualTo(new[] { "check-attr", "--stdin", "-z", "filter" }));
            Assert.That(
                query.Options.StandardInput,
                Is.EqualTo($"{projectDirectory}/{mediaRelativePath}\0"));
            if (!OperatingSystem.IsWindows())
            {
                Assert.That(query.Options.StandardInput, Does.StartWith(":").And.Contain("\n"));
            }

            Assert.That(query.Options.UseLiteralPathspecs, Is.True);
        });
    }

    [TestCase(CheckAttributeFault.Malformed)]
    [TestCase(CheckAttributeFault.Truncated)]
    [TestCase(CheckAttributeFault.StandardError)]
    [TestCase(CheckAttributeFault.Unset)]
    [TestCase(CheckAttributeFault.Unspecified)]
    [TestCase(CheckAttributeFault.PathMismatch)]
    [TestCase(CheckAttributeFault.CommandFailure)]
    [TestCase(CheckAttributeFault.Timeout)]
    [TestCase(CheckAttributeFault.IoFailure)]
    public async Task Non_exact_lfs_attribute_result_does_not_suppress_large_media_notice(
        CheckAttributeFault fault)
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        await File.WriteAllTextAsync(
            Path.Combine(Root, ".gitattributes"),
            "resources/*.mp4 filter=lfs diff=lfs merge=lfs -text\n");
        await WriteLargeMediaAsync(Root, "resources/large.mp4");
        var notices = new List<VersionControlPolicyNotice>();
        var faultRunner = new CheckAttributeFaultRunner(Runner, fault);
        using var service = CreateService(
            CreateLargeMediaConfig(),
            lfsInstalled: true,
            notice =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            },
            runner: faultRunner);

        CommitResult result = await service.CommitAllAsync(
            "large media",
            SnapshotKind.Manual,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.Committed>());
            Assert.That(notices, Has.Count.EqualTo(1));
            Assert.That(
                notices.Single(),
                Is.EqualTo(new VersionControlPolicyNotice.LargeMediaWithoutLfs(
                    "resources/large.mp4",
                    (1024 * 1024) + 1)));
        });
    }

    [Test]
    public async Task Large_media_removed_during_attribute_query_does_not_block_commit()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "changed\n");
        await File.WriteAllTextAsync(
            Path.Combine(Root, ".gitattributes"),
            "assets/*.psd filter=lfs diff=lfs merge=lfs -text\n");
        const string mediaRelativePath = "resources/large.mp4";
        await WriteLargeMediaAsync(Root, mediaRelativePath);
        string mediaPath = Path.Combine(Root, mediaRelativePath);
        var notices = new List<VersionControlPolicyNotice>();
        var deletingRunner = new DeleteDuringAttributeQueryRunner(Runner, mediaPath);
        using var service = CreateService(
            CreateLargeMediaConfig(),
            lfsInstalled: true,
            notice =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            },
            runner: deletingRunner);

        CommitResult result = await service.CommitAllAsync(
            "media removed",
            SnapshotKind.Manual,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.Committed>());
            Assert.That(File.Exists(mediaPath), Is.False);
            Assert.That(notices, Is.Empty);
        });
    }

    [Test]
    public async Task First_remote_with_active_lfs_shows_one_quota_notice()
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        await File.WriteAllTextAsync(
            Path.Combine(Root, ".gitattributes"),
            "resources/**/*.[mM][pP]4 filter=lfs diff=lfs merge=lfs -text\n");
        var config = new VersionControlConfig { UseLfsWhenAvailable = { Value = true } };
        var notices = new List<VersionControlPolicyNotice>();
        using var service = CreateService(
            config,
            lfsInstalled: true,
            notice =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            });

        await service.SetRemoteAsync(
            Path.Combine(Root, "remote-one.git"),
            CancellationToken.None);
        await RunGitAsync("remote", "remove", "origin");
        await service.SetRemoteAsync(
            Path.Combine(Root, "remote-two.git"),
