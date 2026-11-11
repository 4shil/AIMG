using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.VersionControl;
using Beutl.Language;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
[Parallelizable(ParallelScope.Self)]
public class GitCliVersionControlServiceTests : RealGitTestRepository
{
    // Stable union of the existing policy, Engine built-in decoders, optional decoders,
    // and the still-image formats advertised by SharedFilePickerOptions.OpenImage.
    private static readonly string[] s_expectedSupportedMediaExtensions =
    [
        ".mp4",
        ".mov",
        ".mkv",
        ".avi",
        ".wmv",
        ".flv",
        ".webm",
        ".wav",
        ".mp3",
        ".flac",
        ".aac",
        ".m4a",
        ".ogg",
        ".opus",
        ".wma",
        ".png",
        ".jpg",
        ".jpeg",
        ".gif",
        ".bmp",
        ".webp",
        ".tiff",
        ".tif",
        ".wave",
        ".apng",
        ".264",
        ".mpeg",
        ".ts",
        ".mts",
        ".m2ts",
        ".sami",
        ".smi",
        ".m4v",
        ".adts",
        ".asf",
        ".3gp",
        ".3gp2",
        ".3gpp",
        ".ico",
        ".wbmp",
        ".pkm",
        ".ktx",
        ".astc",
        ".dng",
        ".heif",
        ".avif",
        ".svg",
    ];

    private static string CreateTestCaseInsensitiveGlob(string extension)
    {
        return string.Concat(extension.Select(static character =>
            character is >= 'a' and <= 'z'
                ? $"[{character}{char.ToUpperInvariant(character)}]"
                : character.ToString()));
    }

    // Such as another user's home with mode 711 above the project.
    [Test]
    [Platform(Exclude = "Win")]
    public async Task A_project_under_a_folder_that_cannot_be_listed_is_versioned()
    {
        // Git answers with the links followed, such as the one in macOS's temporary folder, which the fallback does not.
        string parent = Path.Combine(Beutl.FilePathComparison.ResolveCanonicalPath(CreateTemporaryDirectory()), "parent");
        string projectRoot = Path.Combine(parent, "project");
        Directory.CreateDirectory(projectRoot);
        string projectFile = Path.Combine(projectRoot, "project.bep");
        await File.WriteAllTextAsync(projectFile, "{}\n");
        if (!OperatingSystem.IsWindows())
        {
            UnixFileMode mode = File.GetUnixFileMode(parent);
            File.SetUnixFileMode(parent, UnixFileMode.UserExecute);
            try
            {
                Assume.That(() => Directory.GetFileSystemEntries(parent), Throws.TypeOf<UnauthorizedAccessException>(),
                    "This user can list every folder.");
                using var service = new GitCliVersionControlService(
                    CreateInstalledLocator(),
                    repository: null,
                    watcher: null,
                    _ => CreateRunner());

                await service.InitializeAsync(
                    new InitOptions(new RepositoryInfo(projectRoot, projectRoot), UseLfsWhenAvailable: false)
                    {
                        Identity = new GitIdentity("Beutl Test", "beutl-test@example.invalid"),
                    },
                    CancellationToken.None);
                await File.WriteAllTextAsync(projectFile, "{ \"changed\": true }\n");
                CommitResult commit = await service.CommitAllAsync("change", SnapshotKind.Manual, CancellationToken.None);
                WorkspaceStatus status = await service.GetStatusAsync(CancellationToken.None);
                RepositoryInfo? found = await service.DiscoverRepositoryAsync(projectRoot, CancellationToken.None);
                GitCommandResult count = await Runner.RunAsync(
                    service.Repository!, ["rev-list", "--count", "HEAD"], GitCommandOptions.Local, CancellationToken.None);

                Assert.Multiple(() =>
                {
                    Assert.That(found, Is.Not.Null);
                    Assert.That(commit, Is.TypeOf<CommitResult.Committed>());
                    Assert.That(status.IsClean, Is.True);
                    Assert.That(count.Stdout.Trim(), Is.EqualTo("2"));
                });
            }
            finally
            {
                File.SetUnixFileMode(parent, mode);
            }
        }
    }

    [Test]
    public async Task InitializeAsync_creates_repository_files_and_initial_snapshot()
    {
        string projectRoot = CreateTemporaryDirectory();
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{}\n");
        var runner = new RecordingGitCliRunner(CreateRunner());
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository: null,
            watcher: null,
            _ => runner);

        await Assert.ThrowsAsync<GitIdentityRequiredException>(
            async () => await service.InitializeAsync(
                new InitOptions(
                    new RepositoryInfo(projectRoot, projectRoot),
                    UseLfsWhenAvailable: false),
                CancellationToken.None));

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(service.Repository, Is.Null);
            Assert.That(Directory.Exists(Path.Combine(projectRoot, ".git")), Is.False);
            Assert.That(File.Exists(Path.Combine(projectRoot, ".gitignore")), Is.False);
            Assert.That(File.Exists(Path.Combine(projectRoot, ".gitattributes")), Is.False);
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await service.SetLocalIdentityAsync(
                    new GitIdentity("Beutl Test", "beutl-test@example.invalid"),
                    CancellationToken.None));
        });
        await service.InitializeAsync(
            new InitOptions(
                new RepositoryInfo(projectRoot, projectRoot),
                UseLfsWhenAvailable: false)
            {
                Identity = new GitIdentity(
                    "Beutl Test",
                    "beutl-test@example.invalid"),
            },
            CancellationToken.None);

        var projectRepository = new RepositoryInfo(projectRoot, projectRoot);
        GitCommandResult branch = await Runner.RunAsync(
            projectRepository,
            ["branch", "--show-current"],
            GitCommandOptions.Local,
            CancellationToken.None);
        GitCommandResult log = await Runner.RunAsync(
            projectRepository,
            ["log", "-1", "--format=%s%n%b"],
            GitCommandOptions.Local,
            CancellationToken.None);
        GitCommandResult count = await Runner.RunAsync(
            projectRepository,
            ["rev-list", "--count", "HEAD"],
            GitCommandOptions.Local,
            CancellationToken.None);
        GitCommandResult topLevel = await Runner.RunAsync(
            projectRepository,
            ["rev-parse", "--show-toplevel"],
            GitCommandOptions.Local,
            CancellationToken.None);
        string expectedRoot = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(topLevel.Stdout.Trim()));

        Assert.Multiple(() =>
        {
            Assert.That(service.Repository!.RepoRoot, Is.EqualTo(expectedRoot));
            Assert.That(service.Repository.ProjectRoot, Is.EqualTo(expectedRoot));
            Assert.That(service.Repository.Pathspec, Is.EqualTo("."));
            Assert.That(branch.Stdout.Trim(), Is.EqualTo("main"));
            Assert.That(count.Stdout.Trim(), Is.EqualTo("1"));
            Assert.That(log.Stdout, Does.StartWith("beutl: initialize version control\n"));
            Assert.That(log.Stdout, Does.Contain("Beutl-Snapshot: init"));
            Assert.That(
                runner.Commands
                    .Select(static command => command.Arguments)
                    .Single(IsCommitCommand),
                Does.Contain("--no-gpg-sign"));
            Assert.That(
                File.ReadAllText(Path.Combine(projectRoot, ".gitignore")),
                Is.EqualTo("**/.beutl/\n*.[tT][mM][pP]\n"));
            Assert.That(
                File.ReadAllText(Path.Combine(projectRoot, ".gitattributes")),
                Does.Contain("*.[bB][eE][pP] text eol=lf\n"));
            Assert.That(
                File.ReadAllText(Path.Combine(projectRoot, ".gitattributes")),
                Does.Contain(".gitattributes text eol=lf\n"));
        });
    }

    [Test]
    public async Task InitializeAsync_keeps_repository_and_exposes_lock_when_initial_commit_fails()
    {
        string projectRoot = CreateTemporaryDirectory();
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{}\n");
        var expectedLock = new RepositoryLockInfo(
            Path.Combine(projectRoot, ".git", "index.lock"),
            DateTimeOffset.UtcNow - GitCliRunner.StaleLockAge - TimeSpan.FromMinutes(1));
        var runner = new FailingInitialCommitRunner(CreateRunner(), expectedLock);
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository: null,
            watcher: null,
            _ => runner);
        var options = new InitOptions(
            new RepositoryInfo(projectRoot, projectRoot),
            UseLfsWhenAvailable: false)
        {
            Identity = new GitIdentity("Beutl Test", "beutl-test@example.invalid"),
        };

        GitOperationException? exception = await Assert.ThrowsAsync<GitOperationException>(
            async () => await service.InitializeAsync(options, CancellationToken.None));
        Assert.Multiple(() =>
        {
            Assert.That(exception!.IsRepositoryLockFailure, Is.True);
            Assert.That(service.Repository, Is.Not.Null);
            Assert.That(service.RecoverableLock, Is.SameAs(expectedLock));
            Assert.That(runner.InitialCommitAttempts, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task InitializeAsync_refuses_an_unignored_nested_repository_at_the_first_snapshot_and_can_continue()
    {
        string projectRoot = CreateTemporaryDirectory();
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{}\n");
        Directory.CreateDirectory(Path.Combine(projectRoot, "tools", "lut-library", ".git"));
        var projectRepository = new RepositoryInfo(projectRoot, projectRoot);
        var options = new InitOptions(projectRepository, UseLfsWhenAvailable: false)
        {
            Identity = new GitIdentity("Beutl Test", "beutl-test@example.invalid"),
        };
        using (var refused = new GitCliVersionControlService(
                   CreateInstalledLocator(),
                   repository: null,
                   watcher: null,
                   _ => CreateRunner()))
        {
            InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await refused.InitializeAsync(options, CancellationToken.None));
            Assert.Multiple(() =>
            {
                Assert.That(exception!.Message, Does.Contain("nested Git repository 'tools/lut-library'"));
                Assert.That(Directory.Exists(Path.Combine(projectRoot, ".git")), Is.True);
            });
        }

        // The repository has no commit yet, so initializing again continues it once the folder is ignored.
        await File.AppendAllTextAsync(Path.Combine(projectRoot, ".gitignore"), "/tools/\n");
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository: null,
            watcher: null,
            _ => CreateRunner());
        await service.InitializeAsync(options, CancellationToken.None);

        GitCommandResult tree = await Runner.RunAsync(
            projectRepository,
            ["ls-tree", "-r", "--name-only", "HEAD"],
            GitCommandOptions.Local,
            CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(tree.Stdout, Does.Contain("project.bep"));
            Assert.That(tree.Stdout, Does.Not.Contain("lut-library"));
        });
    }

    [Test]
    public async Task InitializeAsync_requires_identity_before_existing_repository_mutation_or_association()
    {
        await CommitFileAsync("baseline.txt", "baseline\n", "baseline");
        await RunGitAsync("config", "--unset", "user.name");
        await RunGitAsync("config", "--unset", "user.email");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "{}\n");
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository: null,
            watcher: null,
            _ => CreateRunner());

        await Assert.ThrowsAsync<GitIdentityRequiredException>(
            async () => await service.InitializeAsync(
                new InitOptions(Repository, UseLfsWhenAvailable: false),
                CancellationToken.None));

        GitCommandResult staged = await RunGitAsync("diff", "--cached", "--name-only");
        Assert.Multiple(() =>
        {
            Assert.That(service.Repository, Is.Null);
            Assert.That(staged.Stdout, Is.Empty);
            Assert.That(File.Exists(Path.Combine(Root, ".gitignore")), Is.False);
            Assert.That(File.Exists(Path.Combine(Root, ".gitattributes")), Is.False);
        });
    }

    [Test]
    public async Task InitializeAsync_rejects_detached_existing_repository_before_mutation()
    {
        await CommitFileAsync("baseline.txt", "baseline\n", "baseline");
        string detachedTip = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        await RunGitAsync("checkout", "--detach", detachedTip);
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "{}\n");
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository: null,
            watcher: null,
            _ => CreateRunner());

        await Assert.ThrowsAsync<DetachedHeadNotSupportedException>(
            async () => await service.InitializeAsync(
                new InitOptions(Repository, UseLfsWhenAvailable: false),
                CancellationToken.None));

        GitCommandResult staged = await RunGitAsync("diff", "--cached", "--name-only");
        Assert.Multiple(() =>
        {
            Assert.That(service.Repository, Is.Null);
            Assert.That(staged.Stdout, Is.Empty);
            Assert.That(File.Exists(Path.Combine(Root, ".gitignore")), Is.False);
            Assert.That(File.Exists(Path.Combine(Root, ".gitattributes")), Is.False);
            Assert.That(File.Exists(Path.Combine(Root, "project.bep")), Is.True);
        });
    }

    [Test]
    public async Task InitializeAsync_does_not_reassociate_a_service_with_another_repository()
    {
        string otherRoot = CreateTemporaryDirectory();
        var otherRepository = new RepositoryInfo(otherRoot, otherRoot);
        await Runner.RunAsync(
            otherRepository,
            ["init"],
            GitCommandOptions.Local,
            CancellationToken.None);
        using GitCliVersionControlService service = CreateService();

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await service.InitializeAsync(
                new InitOptions(otherRepository, UseLfsWhenAvailable: false),
                CancellationToken.None));

        Assert.That(service.Repository, Is.SameAs(Repository));
    }

    [Test]
    public async Task InitializeAsync_rejects_discovery_from_a_different_repository()
    {
        string projectRoot = CreateTemporaryDirectory();
        string discoveredRoot = CreateTemporaryDirectory();
        var runner = new MismatchedDiscoveryRunner(discoveredRoot);
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository: null,
            watcher: null,
            _ => runner);

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await service.InitializeAsync(
                new InitOptions(
                    new RepositoryInfo(projectRoot, projectRoot),
                    UseLfsWhenAvailable: false),
                CancellationToken.None));

        Assert.That(runner.Commands, Does.Not.Contain("init"));
    }

    [Test]
    public async Task DiscoverRepositoryAsync_rejects_control_characters_before_running_Git()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows paths cannot contain the control characters used by this regression.");
        }

        string projectRoot = Path.Combine(Root, "project\nwith\tcontrols");
        var runner = new MismatchedDiscoveryRunner(Root);
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository: null,
            watcher: null,
            _ => runner);

        await Assert.ThrowsAsync<ArgumentException>(
            async () => await service.DiscoverRepositoryAsync(
                projectRoot,
                CancellationToken.None));
        Assert.That(runner.Commands, Is.Empty);
    }

    [Test]
    public async Task DiscoverRepositoryAsync_rejects_a_prefix_for_another_project_root()
    {
        string projectRoot = CreateTemporaryDirectory();
        var runner = new MismatchedDiscoveryRunner(projectRoot, "another-project/");
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository: null,
            watcher: null,
            _ => runner);

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await service.DiscoverRepositoryAsync(
                projectRoot,
                CancellationToken.None));
    }

    [Test]
    public async Task DiscoverRepositoryAsync_preserves_literal_backslashes_in_a_Unix_prefix()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Backslashes are directory separators on Windows.");
        }

        string projectRoot = Path.Combine(Root, @"project\with-backslash");
        var runner = new MismatchedDiscoveryRunner(Root, @"project\with-backslash/");
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository: null,
            watcher: null,
            _ => runner);

        RepositoryInfo? discovered = await service.DiscoverRepositoryAsync(
            projectRoot,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(discovered, Is.Not.Null);
            Assert.That(discovered!.ProjectRoot, Is.EqualTo(projectRoot));
            Assert.That(discovered.Pathspec, Is.EqualTo(@"project\with-backslash"));
        });
    }

    [Test]
    public async Task GetDiffAsync_preserves_a_literal_backslash_in_a_Unix_project_pathspec()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Backslashes are directory separators on Windows.");
        }

        string projectRoot = Path.Combine(Root, @"project\with-backslash");
        Directory.CreateDirectory(projectRoot);
        string projectFile = Path.Combine(projectRoot, "project.bep");
        await File.WriteAllTextAsync(projectFile, "project contents\n");
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "add nested project");
        string sha = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        var repository = new RepositoryInfo(Root, projectRoot);
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository,
            watcher: null,
            _ => CreateRunner());

        string diff = await service.GetDiffAsync(
            sha,
            $"{repository.Pathspec}/project.bep",
            CancellationToken.None);

        Assert.That(diff, Does.Contain("+project contents"));
    }

    [Test]
    public async Task InitializeAsync_installs_local_lfs_and_writes_media_patterns_when_active()
    {
        string projectRoot = CreateTemporaryDirectory();
        var runner = new RecordingInitializationRunner(CreateRunner());
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(lfsInstalled: true),
            repository: null,
            watcher: null,
            _ => runner);

        await service.InitializeAsync(
            new InitOptions(
                new RepositoryInfo(projectRoot, projectRoot),
                UseLfsWhenAvailable: true)
            {
                Identity = new GitIdentity(
                    "Beutl Test",
                    "beutl-test@example.invalid"),
            },
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(
                runner.Commands,
                Does.Contain("lfs install --local"));
            Assert.That(
                File.ReadAllText(Path.Combine(projectRoot, ".gitattributes")),
                Does.Contain(
                    "**/*.[mM][pP]4 filter=lfs diff=lfs merge=lfs -text\n"));
            Assert.That(
                File.ReadAllText(Path.Combine(projectRoot, ".gitattributes")),
                Does.Contain(
                    "**/*.[pP][nN][gG] filter=lfs diff=lfs merge=lfs -text\n"));
            Assert.That(
                File.ReadAllText(Path.Combine(projectRoot, ".gitattributes")),
                Does.Contain("# BEGIN BEUTL MANAGED LFS\n"));
        });
    }

    [Test]
    public async Task InitializeAsync_writes_each_supported_media_Lfs_pattern_once()
    {
        string projectRoot = CreateTemporaryDirectory();
        var runner = new RecordingInitializationRunner(CreateRunner());
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(lfsInstalled: true),
            repository: null,
            watcher: null,
            _ => runner);

        await service.InitializeAsync(
            new InitOptions(
                new RepositoryInfo(projectRoot, projectRoot),
                UseLfsWhenAvailable: true)
            {
                Identity = new GitIdentity(
                    "Beutl Test",
                    "beutl-test@example.invalid"),
            },
            CancellationToken.None);

        const string lfsAttributes = " filter=lfs diff=lfs merge=lfs -text";
        string[] actualPatterns = File.ReadAllLines(Path.Combine(projectRoot, ".gitattributes"))
            .Where(static line => line.StartsWith("**/*", StringComparison.Ordinal)
                && line.EndsWith(lfsAttributes, StringComparison.Ordinal))
            .Select(static line => line[..^lfsAttributes.Length])
            .ToArray();
        string[] expectedPatterns = s_expectedSupportedMediaExtensions
            .Select(static extension => $"**/*{CreateTestCaseInsensitiveGlob(extension)}")
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(actualPatterns, Is.Unique);
            Assert.That(actualPatterns, Is.EquivalentTo(expectedPatterns));
        });
    }

    [Test]
    public async Task HasVersionTrackingOptInAsync_only_reports_true_after_hygiene_runs()
    {
        await CommitFileAsync("project.bep", "{}\n", "baseline");
        var config = new VersionControlConfig { UseLfsWhenAvailable = { Value = false } };
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(lfsInstalled: false, config),
            Repository,
            watcher: null,
            _ => CreateRunner());

        bool beforeHygiene = await service.HasVersionTrackingOptInAsync(
            Repository,
            CancellationToken.None);
        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);
        bool afterHygiene = await service.HasVersionTrackingOptInAsync(
            Repository,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(beforeHygiene, Is.False);
            Assert.That(afterHygiene, Is.True);
        });
    }

    [Test]
    public async Task HasVersionTrackingOptInAsync_survives_deleting_the_generated_hygiene_files()
    {
        await CommitFileAsync("project.bep", "{}\n", "baseline");
        var config = new VersionControlConfig { UseLfsWhenAvailable = { Value = false } };
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(lfsInstalled: false, config),
            Repository,
            watcher: null,
            _ => CreateRunner());

        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);
        await service.CommitAllAsync(
            "beutl: enable version control",
            SnapshotKind.Init,
            CancellationToken.None);
        File.Delete(Path.Combine(Root, ".gitignore"));
        File.Delete(Path.Combine(Root, ".gitattributes"));

        Assert.That(
            await service.HasVersionTrackingOptInAsync(Repository, CancellationToken.None),
            Is.True);
    }

    [Test]
    public async Task HasVersionTrackingOptInAsync_reports_false_for_a_repository_beutl_never_managed()
    {
        await CommitFileAsync("project.bep", "{}\n", "baseline");
        var config = new VersionControlConfig { UseLfsWhenAvailable = { Value = false } };
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(lfsInstalled: false, config),
            Repository,
            watcher: null,
            _ => CreateRunner());

        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);
        File.Delete(Path.Combine(Root, ".gitattributes"));

        Assert.That(
            await service.HasVersionTrackingOptInAsync(Repository, CancellationToken.None),
            Is.False);
    }

    [Test]
    public async Task EnsureRepositoryHygieneAsync_applies_Lfs_to_mixed_case_media_extensions()
    {
        await CommitFileAsync("project.bep", "{}\n", "baseline");
        var config = new VersionControlConfig { UseLfsWhenAvailable = { Value = true } };
        var runner = new RecordingLfsRunner(CreateRunner());
        using var service = CreateService(runner: runner, locator: CreateInstalledLocator(lfsInstalled: true, config));

        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);

        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(Root, ".gitattributes")),
            Does.Contain(
                "**/*.[mM][pP]4 filter=lfs diff=lfs merge=lfs -text\n"));
        string[] paths =
        [
            "resources/CLIP.MP4",
            "resources/Clip.Mp4",
            "resources/audio.WaVe",
            "resources/animation.ApNg",
            "resources/raw.DnG",
            "resources/photo.HeIf",
            "resources/photo.AvIf",
            "assets/CLIP.MP4",
            "root-clip.PnG",
        ];
        GitCommandResult attributes = await RunGitAsync(
            ["check-attr", "filter", "--", .. paths]);
        Assert.That(
            attributes.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries),
            Is.EqualTo(paths.Select(static path => $"{path}: filter: lfs").ToArray()));
    }

    [Test]
    public async Task EnsureRepositoryHygieneAsync_falls_back_to_non_Lfs_when_a_custom_hook_blocks_install()
    {
        await CommitFileAsync("project.bep", "{}\n", "baseline");
        string hookRecord = (await RunGitAsync("rev-parse", "--git-path", "hooks/pre-push"))
            .Stdout.TrimEnd('\r', '\n');
        string hookPath = Path.GetFullPath(
            Path.IsPathFullyQualified(hookRecord)
                ? hookRecord
                : Path.Combine(Root, hookRecord));
        Directory.CreateDirectory(Path.GetDirectoryName(hookPath)!);
        const string hookContents = "#!/bin/sh\nprintf 'custom pre-push hook\\n'\n";
        await File.WriteAllTextAsync(hookPath, hookContents);
        string attributesPath = Path.Combine(Root, ".gitattributes");
        await File.WriteAllTextAsync(
            attributesPath,
            "custom text\n# BEGIN BEUTL MANAGED LFS\n"
            + "resources/**/*.mp4 filter=lfs diff=lfs merge=lfs -text\n"
            + "# END BEUTL MANAGED LFS\n");
        var notices = new List<VersionControlPolicyNotice>();
        var config = new VersionControlConfig
        {
            UseLfsWhenAvailable = { Value = true },
            LargeMediaWarningThresholdMb = { Value = 0 },
        };
        var runner = new CustomHookRejectingLfsInstallRunner(
            CreateRunner(),
            hookPath,
            hookContents);
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(lfsInstalled: true, config),
            Repository,
            watcher: null,
            _ => runner,
            policyNoticeSink: (notice, _) =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            });

        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);
        WorkspaceStatus status = await service.GetStatusAsync(CancellationToken.None);
        string mediaPath = Path.Combine(Root, "resources", "large.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(mediaPath)!);
        await File.WriteAllBytesAsync(mediaPath, [0]);
        CommitResult commit = await service.CommitAllAsync(
            "non-lfs fallback",
            SnapshotKind.Manual,
            CancellationToken.None);

        string attributes = await File.ReadAllTextAsync(attributesPath);
        Assert.Multiple(() =>
        {
            Assert.That(runner.LfsInstallCalls, Is.EqualTo(1));
            Assert.That(File.Exists(hookPath), Is.True);
            Assert.That(File.ReadAllText(hookPath), Is.EqualTo(hookContents));
            Assert.That(status.HasConflicts, Is.False);
            Assert.That(attributes, Does.Contain("*.[bB][eE][pP] text eol=lf"));
            Assert.That(attributes, Does.Not.Contain("# BEGIN BEUTL MANAGED LFS"));
            Assert.That(attributes, Does.Not.Contain("filter=lfs"));
            Assert.That(commit, Is.TypeOf<CommitResult.Committed>());
            Assert.That(
                notices,
                Is.EqualTo(new VersionControlPolicyNotice[]
                {
                    new VersionControlPolicyNotice.LfsInstallFailed(),
                    new VersionControlPolicyNotice.LargeMediaWithoutLfs(
                        "resources/large.mp4",
                        1),
                }));
        });
    }

    [Test]
    public async Task EnsureRepositoryHygieneAsync_skips_the_Lfs_install_when_the_repository_already_has_it()
    {
        await CommitFileAsync("project.bep", "{}\n", "baseline");
        // What git lfs install --local writes: the filter configuration and its four hooks.
        await RunGitAsync("config", "filter.lfs.clean", "git-lfs clean -- %f");
        await RunGitAsync("config", "filter.lfs.smudge", "git-lfs smudge -- %f");
        await RunGitAsync("config", "filter.lfs.process", "git-lfs filter-process");
        await RunGitAsync("config", "filter.lfs.required", "true");
        foreach (string hook in new[] { "pre-push", "post-checkout", "post-commit", "post-merge" })
        {
            await WriteHookAsync(hook, $"git lfs {hook} \"$@\"\n");
        }

        var config = new VersionControlConfig { UseLfsWhenAvailable = { Value = true } };
        var runner = new RecordingLfsRunner(CreateRunner());
        using var service = CreateService(runner: runner, locator: CreateInstalledLocator(lfsInstalled: true, config));

        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(runner.LfsInstallCalls, Is.Zero);
            Assert.That(
                File.ReadAllText(Path.Combine(Root, ".gitattributes")),
                Does.Contain("# BEGIN BEUTL MANAGED LFS\n"));
        });
    }

    [TestCase("empty clean filter")]
    [TestCase("hook command only in a comment")]
    [TestCase("hook that is not executable")]
    public async Task EnsureRepositoryHygieneAsync_installs_Lfs_when_the_existing_setup_would_not_run(
        string defect)
    {
        if (defect == "hook that is not executable" && OperatingSystem.IsWindows())
        {
            Assert.Ignore("Git for Windows runs hooks without an executable bit.");
        }

        await CommitFileAsync("project.bep", "{}\n", "baseline");
        await RunGitAsync(
            "config",
            "filter.lfs.clean",
            defect == "empty clean filter" ? "" : "git-lfs clean -- %f");
        await RunGitAsync("config", "filter.lfs.smudge", "git-lfs smudge -- %f");
        await RunGitAsync("config", "filter.lfs.process", "git-lfs filter-process");
        await RunGitAsync("config", "filter.lfs.required", "true");
        foreach (string hook in new[] { "pre-push", "post-checkout", "post-commit", "post-merge" })
        {
            string command = $"git lfs {hook} \"$@\"\n";
            await WriteHookAsync(
                hook,
                defect == "hook command only in a comment" && hook == "pre-push"
                    ? "# " + command
                    : command);
        }

        if (defect == "hook that is not executable" && !OperatingSystem.IsWindows())
        {
            string prePush = (await RunGitAsync("rev-parse", "--git-path", "hooks/pre-push"))
                .Stdout.TrimEnd('\r', '\n');
            File.SetUnixFileMode(
                Path.GetFullPath(
                    Path.IsPathFullyQualified(prePush) ? prePush : Path.Combine(Root, prePush)),
                UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        var config = new VersionControlConfig { UseLfsWhenAvailable = { Value = true } };
        var runner = new RecordingLfsRunner(CreateRunner());
        using var service = CreateService(runner: runner, locator: CreateInstalledLocator(lfsInstalled: true, config));

        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);

        // Git would not run this setup, so skipping the install would leave LFS content without a
        // working filter or pre-push hook.
        Assert.That(runner.LfsInstallCalls, Is.EqualTo(1));
    }

    [TestCase("resources/large.WAVE")]
    [TestCase("resources/large.APNG")]
    [TestCase("resources/large.DNG")]
    [TestCase("resources/large.HEIF")]
    [TestCase("resources/large.AVIF")]
    [TestCase("assets/large.mp4")]
    [TestCase("root-large.mov")]
    public async Task CommitAllAsync_warns_for_supported_large_media_without_Lfs(string relativePath)
    {
        await CommitFileAsync("project.bep", "initial\n", "initial");
        string mediaPath = Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(mediaPath)!);
        await File.WriteAllBytesAsync(mediaPath, [0]);
        var notices = new List<VersionControlPolicyNotice>();
        var config = new VersionControlConfig { LargeMediaWarningThresholdMb = { Value = 0 } };
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(lfsInstalled: false, config),
            Repository,
            watcher: null,
            _ => CreateRunner(),
            policyNoticeSink: (notice, _) =>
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
            Assert.That(
                notices,
                Is.EqualTo(new[]
                {
                    new VersionControlPolicyNotice.LargeMediaWithoutLfs(relativePath, 1),
                }));
        });
    }

    [Test]
    public async Task CommitAllAsync_detects_large_media_under_a_Unix_backslash_pathspec()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Backslashes are directory separators on Windows.");
        }

        string projectRoot = Path.Combine(Root, @"project\with-backslash");
        Directory.CreateDirectory(projectRoot);
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "initial\n");
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "add nested project");
        string relativePath = "resources/large.MP4";
        string mediaPath = Path.Combine(
            projectRoot,
            relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(mediaPath)!);
        await File.WriteAllBytesAsync(mediaPath, [0]);
        var notices = new List<VersionControlPolicyNotice>();
        var config = new VersionControlConfig { LargeMediaWarningThresholdMb = { Value = 0 } };
        var repository = new RepositoryInfo(Root, projectRoot);
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(lfsInstalled: false, config),
            repository,
            watcher: null,
            _ => CreateRunner(),
            policyNoticeSink: (notice, _) =>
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
            Assert.That(
                notices,
                Is.EqualTo(new[]
                {
                    new VersionControlPolicyNotice.LargeMediaWithoutLfs(relativePath, 1),
                }));
        });
    }

    [Test]
    public async Task EnsureRepositoryHygieneAsync_is_idempotent_and_does_not_stage_or_commit()
    {
        await CommitFileAsync("project.bep", "{}\n", "existing repository");
        string initialTip = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        using var service = CreateService();

        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);
        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);

        GitCommandResult currentTip = await RunGitAsync("rev-parse", "HEAD");
        GitCommandResult staged = await RunGitAsync("diff", "--cached", "--name-only");
        Assert.Multiple(() =>
        {
            Assert.That(currentTip.Stdout.Trim(), Is.EqualTo(initialTip));
            Assert.That(staged.Stdout, Is.Empty);
            Assert.That(
                File.ReadAllLines(Path.Combine(Root, ".gitignore")),
                Is.EqualTo(new[] { "**/.beutl/", "*.[tT][mM][pP]" }));
            Assert.That(
                File.ReadAllLines(Path.Combine(Root, ".gitattributes"))
                    .Count(static line => line == "*.[bB][eE][pP] text eol=lf"),
                Is.EqualTo(1));
        });
    }

    // Repositories hold what earlier versions wrote, so the lines and pathspecs must not change by a byte.
    [Test]
    public async Task Hygiene_and_snapshot_write_the_reserved_paths_and_documents_as_before()
    {
        await CommitFileAsync("project.bep", "{}\n", "existing repository");
        var runner = new RecordingGitCliRunner(CreateRunner());
        using var service = CreateService(runner: runner);

        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);
        await service.CommitAllAsync("beutl: snapshot on save", SnapshotKind.Save, CancellationToken.None);

        IReadOnlyList<string> add = runner.Commands
            .Select(static command => command.Arguments)
            .Single(static arguments => GetGitSubcommand(arguments) == "add");
        Assert.Multiple(() =>
        {
            Assert.That(
                File.ReadAllText(Path.Combine(Root, ".gitignore")),
                Is.EqualTo("**/.beutl/\n*.[tT][mM][pP]\n"));
            Assert.That(
                File.ReadAllText(Path.Combine(Root, ".gitattributes")),
                Is.EqualTo(
                    "*.[bB][eE][pP] text eol=lf\n"
                    + "*.[sS][cC][eE][nN][eE] text eol=lf\n"
                    + "*.[bB][eE][lL][mM] text eol=lf\n"
                    + $"{MediaFingerprintFile.FileName} text eol=lf\n"
                    + $"*{ProjectColorPaletteFile.Suffix} text eol=lf\n"
                    + ".gitignore text eol=lf\n"
                    + ".gitattributes text eol=lf\n"));
            Assert.That(
                add.TakeLast(2),
                Is.EqualTo(new[]
                {
                    ":(top,exclude,glob)**/.[bB][eE][uU][tT][lL]/**",
                    ":(top,exclude,glob)**/*.[tT][mM][pP]",
                }));
        });
    }

    [Test]
    public async Task EnsureRepositoryHygieneAsync_marks_mixed_case_project_extensions_as_text()
    {
        await CommitFileAsync("project.bep", "{}\n", "existing repository");
        using var service = CreateService();

        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);

        string[] paths = ["Project.BEP", "Scene.ScEnE", "Element.BeLm"];
        GitCommandResult attributes = await RunGitAsync(
            ["check-attr", "text", "eol", "--", .. paths]);
        string[] lines = attributes.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.That(
            lines,
            Is.EqualTo(paths.SelectMany(static path => new[]
            {
                $"{path}: text: set",
                $"{path}: eol: lf",
            }).ToArray()));
    }

    [Test]
    public async Task EnsureRepositoryHygieneAsync_marks_scene_media_fingerprint_files_as_text_like_the_scene()
    {
        await CommitFileAsync("project.bep", "{}\n", "existing repository");
        using var service = CreateService();

        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);

        // The scene folder's file at any depth, and no other JSON file.
        string[] paths = [$"Intro/{MediaFingerprintFile.FileName}", $"Intro/Takes/{MediaFingerprintFile.FileName}", "Intro/notes.json"];
        GitCommandResult attributes = await RunGitAsync(
            ["check-attr", "text", "eol", "--", .. paths]);
        string[] lines = attributes.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.That(
            lines,
            Is.EqualTo(new[]
            {
                $"{paths[0]}: text: set",
                $"{paths[0]}: eol: lf",
                $"{paths[1]}: text: set",
                $"{paths[1]}: eol: lf",
                $"{paths[2]}: text: unspecified",
                $"{paths[2]}: eol: unspecified",
            }));
    }

    [Test]
    public async Task EnsureRepositoryHygieneAsync_preserves_unmanaged_lfs_rules_when_lfs_is_disabled()
    {
        await CommitFileAsync("project.bep", "{}\n", "baseline");
        const string unmanagedMatchingRule =
            "resources/**/*.mp4 filter=lfs diff=lfs merge=lfs -text";
        const string customRule =
            "assets/**/*.psd filter=lfs diff=lfs merge=lfs -text";
        const string customizedResourceRule =
            "resources/**/*.mov filter=custom diff=custom merge=custom -text";
        await File.WriteAllTextAsync(
            Path.Combine(Root, ".gitattributes"),
            $"{unmanagedMatchingRule}\n{customRule}\n{customizedResourceRule}\n");
        using var service = CreateService();

        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);

        string[] lines = await File.ReadAllLinesAsync(Path.Combine(Root, ".gitattributes"));
        Assert.Multiple(() =>
        {
            Assert.That(lines, Does.Contain(unmanagedMatchingRule));
            Assert.That(lines, Does.Contain(customRule));
            Assert.That(lines, Does.Contain(customizedResourceRule));
            Assert.That(lines, Does.Contain("*.[bB][eE][pP] text eol=lf"));
        });
    }

    [TestCase(false, true)]
    [TestCase(true, false)]
    public async Task EnsureRepositoryHygieneAsync_keeps_a_shared_managed_lfs_block_when_this_machine_does_not_use_lfs(
        bool lfsInstalled,
        bool useLfsWhenAvailable)
    {
        await CommitFileAsync("project.bep", "{}\n", "baseline");
        const string managedRule =
            "resources/**/*.mp4 filter=lfs diff=lfs merge=lfs -text";
        const string customRule =
            "assets/**/*.psd filter=lfs diff=lfs merge=lfs -text";
        string original = $"custom text\n# BEGIN BEUTL MANAGED LFS\n{managedRule}\n"
                          + $"# END BEUTL MANAGED LFS\n{customRule}\n";
        await File.WriteAllTextAsync(Path.Combine(Root, ".gitattributes"), original);
        var config = new VersionControlConfig { UseLfsWhenAvailable = { Value = useLfsWhenAvailable } };
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(lfsInstalled, config),
            Repository,
            watcher: null,
            _ => CreateRunner());

        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);

        string contents = await File.ReadAllTextAsync(Path.Combine(Root, ".gitattributes"));
        Assert.Multiple(() =>
        {
            // A machine that uses LFS wrote the block for everyone. Dropping it here would make each
            // machine's next save undo the other's commit.
            Assert.That(contents, Does.StartWith(original));
            Assert.That(contents, Does.Contain("*.[bB][eE][pP] text eol=lf"));
        });
    }

    // Builds with other extension lists must stop rewriting each other's block on every open.
    [Test]
    public async Task EnsureRepositoryHygieneAsync_adds_only_the_missing_lines_to_an_existing_lfs_block()
    {
        await CommitFileAsync("project.bep", "{}\n", "baseline");
        const string otherBuildRule = "**/*.[xX][yY][zZ] filter=lfs diff=lfs merge=lfs -text";
        const string pngRule = "**/*.[pP][nN][gG] filter=lfs diff=lfs merge=lfs -text";
        const string mp4Rule = "**/*.[mM][pP]4 filter=lfs diff=lfs merge=lfs -text";
        await File.WriteAllTextAsync(
            Path.Combine(Root, ".gitattributes"),
            $"custom before\n# BEGIN BEUTL MANAGED LFS\n{otherBuildRule}\n{pngRule}\n"
            + "# END BEUTL MANAGED LFS\ncustom after\n");
        var config = new VersionControlConfig { UseLfsWhenAvailable = { Value = true } };
        using var service = CreateService(
            runner: new RecordingLfsRunner(CreateRunner()),
            locator: CreateInstalledLocator(lfsInstalled: true, config));

        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);

        string[] lines = await File.ReadAllLinesAsync(Path.Combine(Root, ".gitattributes"));
        int begin = Array.IndexOf(lines, "# BEGIN BEUTL MANAGED LFS");
        int end = Array.IndexOf(lines, "# END BEUTL MANAGED LFS");
        string[] block = lines[(begin + 1)..end];
        Assert.Multiple(() =>
        {
            Assert.That(lines[..begin], Is.EqualTo(new[] { "custom before" }));
            Assert.That(block.Take(2), Is.EqualTo(new[] { otherBuildRule, pngRule }));
            Assert.That(block.Count(static line => line == pngRule), Is.EqualTo(1));
            Assert.That(block, Does.Contain(mp4Rule));
            Assert.That(lines[end + 1], Is.EqualTo("custom after"));
        });
    }

    [Test]
    public async Task EnsureRepositoryHygieneAsync_disabling_Lfs_removes_rules_managed_while_enabled()
    {
        await CommitFileAsync("project.bep", "{}\n", "baseline");
        await File.WriteAllTextAsync(Path.Combine(Root, ".gitattributes"), "custom text\n");
        var config = new VersionControlConfig { UseLfsWhenAvailable = { Value = true } };
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(lfsInstalled: true, config),
            Repository,
            watcher: null,
            _ => CreateRunner());

        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);
        Assert.That(
            await File.ReadAllTextAsync(Path.Combine(Root, ".gitattributes")),
            Does.Contain("# BEGIN BEUTL MANAGED LFS"));

        config.UseLfsWhenAvailable.Value = false;
        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);

        string contents = await File.ReadAllTextAsync(Path.Combine(Root, ".gitattributes"));
        Assert.Multiple(() =>
        {
            Assert.That(contents, Does.Not.Contain("# BEGIN BEUTL MANAGED LFS"));
            Assert.That(contents, Does.Not.Contain("filter=lfs"));
            Assert.That(contents, Does.Contain("*.[bB][eE][pP] text eol=lf"));
            Assert.That(contents, Does.Contain("custom text"));
        });
    }

    [TestCase(".gitignore", "**/.beutl/")]
    [TestCase(".gitattributes", "*.[bB][eE][pP] text eol=lf")]
    public async Task EnsureRepositoryHygieneAsync_keeps_a_hygiene_file_that_is_not_UTF8(
        string fileName,
        string beutlLine)
    {
        await CommitFileAsync("project.bep", "{}\n", "baseline");
        // "# 素材" in Shift_JIS. Git reads these files as bytes, so a legacy-encoded comment is harmless.
        byte[] legacyComment = [(byte)'#', (byte)' ', 0x91, 0x66, 0x8D, 0xDE, (byte)'\n'];
        string path = Path.Combine(Root, fileName);
        await File.WriteAllBytesAsync(path, legacyComment);
        using var service = CreateService();

        await service.EnsureRepositoryHygieneAsync(CancellationToken.None);

        byte[] written = await File.ReadAllBytesAsync(path);
        Assert.Multiple(() =>
        {
            Assert.That(written.AsSpan().StartsWith(legacyComment), Is.True);
            Assert.That(System.Text.Encoding.Latin1.GetString(written), Does.Contain(beutlLine));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task EnsureRepositoryHygieneAsync_keeps_user_Lfs_overrides_after_the_managed_block(
        bool existingManagedBlock)
    {
        await CommitFileAsync("project.bep", "{}\n", "baseline");
        const string overrideRule =
            "resources/**/*.mp4 -filter -diff -merge -text";
        string managedBlock = existingManagedBlock
            ? "# BEGIN BEUTL MANAGED LFS\nlegacy managed contents\n"
              + "# END BEUTL MANAGED LFS\n"
            : string.Empty;
        await File.WriteAllTextAsync(
            Path.Combine(Root, ".gitattributes"),
            $"custom before\n{managedBlock}{overrideRule}\ncustom after\n");
        var runner = new RecordingLfsRunner(CreateRunner());
        using var service = CreateService(runner: runner, locator: CreateInstalledLocator(lfsInstalled: true));

        await service.InitializeAsync(
            new InitOptions(Repository, UseLfsWhenAvailable: true),
            CancellationToken.None);

        string[] lines = await File.ReadAllLinesAsync(Path.Combine(Root, ".gitattributes"));
        GitCommandResult attribute = await RunGitAsync(
            "check-attr",
            "filter",
            "--",
            "resources/nested/clip.mp4");
        Assert.Multiple(() =>
        {
            Assert.That(
                Array.IndexOf(lines, "# BEGIN BEUTL MANAGED LFS"),
                Is.LessThan(Array.IndexOf(lines, overrideRule)));
            Assert.That(attribute.Stdout, Does.EndWith("filter: unset\n"));
        });
    }

    [TestCase(".gitignore")]
    [TestCase(".gitattributes")]
    public async Task EnsureRepositoryHygieneAsync_refuses_to_follow_hygiene_file_links(
        string fileName)
    {
        string externalRoot = CreateTemporaryDirectory();
        string externalPath = Path.Combine(externalRoot, fileName);
        const string originalContents = "external contents\n";
        await File.WriteAllTextAsync(externalPath, originalContents);
        string hygienePath = Path.Combine(Root, fileName);
        SymbolicLinks.CreateOrIgnore(hygienePath, externalPath);
        using var service = CreateService();

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await service.EnsureRepositoryHygieneAsync(CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Message, Does.Contain("regular file"));
            Assert.That(File.ReadAllText(externalPath), Is.EqualTo(originalContents));
            Assert.That(new FileInfo(hygienePath).LinkTarget, Is.Not.Null);
        });
    }

    [TestCase(".gitignore")]
    [TestCase(".gitattributes")]
    public async Task EnsureRepositoryHygieneAsync_rejects_a_hygiene_file_with_NUL_bytes_without_rewriting(
        string fileName)
    {
        await CommitFileAsync("project.bep", "{}\n", "baseline");
        string hygienePath = Path.Combine(Root, fileName);
        // "#" and a line break in UTF-16LE. Appending ASCII lines would corrupt a file Git cannot match.
        byte[] originalBytes = [0x23, 0x00, 0x0a, 0x00];
        await File.WriteAllBytesAsync(hygienePath, originalBytes);
        using var service = CreateService();

        InvalidDataException? exception = await Assert.ThrowsAsync<InvalidDataException>(
            async () => await service.EnsureRepositoryHygieneAsync(CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Message, Does.Contain("NUL"));
            Assert.That(File.ReadAllBytes(hygienePath), Is.EqualTo(originalBytes));
        });
    }

    [Test]
    public async Task Hygiene_skipped_for_a_detached_head_is_finished_by_the_next_commit()
    {
        // Opening keeps such a repository tracked, so the first snapshot after it is back on a branch
        // must not be recorded without the hygiene files.
        await CommitFileAsync("project.bep", "initial\n", "initial");
        await RunGitAsync("switch", "--detach", "HEAD");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "changed\n");
        using var service = CreateService();

        await Assert.ThrowsAsync<DetachedHeadNotSupportedException>(
            async () => await service.EnsureRepositoryHygieneAsync(CancellationToken.None));
        bool ignoreWrittenWhileDetached = File.Exists(Path.Combine(Root, ".gitignore"));
        await RunGitAsync("switch", "main");
        CommitResult result = await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(ignoreWrittenWhileDetached, Is.False);
            Assert.That(result, Is.TypeOf<CommitResult.Committed>());
            Assert.That(File.Exists(Path.Combine(Root, ".gitignore")), Is.True);
        });
    }

    [Test]
    public async Task EnsureRepositoryHygieneAsync_rejects_detached_HEAD_before_file_or_Lfs_mutation()
    {
        await CommitFileAsync("baseline.txt", "baseline\n", "baseline");
        string detachedTip = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        await RunGitAsync("checkout", "--detach", detachedTip);
        string ignorePath = Path.Combine(Root, ".gitignore");
        string attributesPath = Path.Combine(Root, ".gitattributes");
        await File.WriteAllTextAsync(ignorePath, "custom ignore\n");
        await File.WriteAllTextAsync(attributesPath, "custom attributes\n");
        var runner = new RecordingLfsRunner(CreateRunner());
        var config = new VersionControlConfig { UseLfsWhenAvailable = { Value = true } };
        using var service = CreateService(runner: runner, locator: CreateInstalledLocator(lfsInstalled: true, config));

        await Assert.ThrowsAsync<DetachedHeadNotSupportedException>(
            async () => await service.EnsureRepositoryHygieneAsync(CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(ignorePath), Is.EqualTo("custom ignore\n"));
            Assert.That(File.ReadAllText(attributesPath), Is.EqualTo("custom attributes\n"));
            Assert.That(runner.LfsInstallCalls, Is.Zero);
        });
    }

    [Test]
    public async Task EnsureRepositoryHygieneAsync_rejects_unborn_HEAD_before_mutation()
    {
        string ignorePath = Path.Combine(Root, ".gitignore");
        string attributesPath = Path.Combine(Root, ".gitattributes");
        await File.WriteAllTextAsync(ignorePath, "custom ignore\n");
        await File.WriteAllTextAsync(attributesPath, "custom attributes\n");
        using var service = CreateService();

        await Assert.ThrowsAsync<GitOperationException>(
            async () => await service.EnsureRepositoryHygieneAsync(CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(File.ReadAllText(ignorePath), Is.EqualTo("custom ignore\n"));
            Assert.That(File.ReadAllText(attributesPath), Is.EqualTo("custom attributes\n"));
        });
    }

    [Test]
    public async Task HasCheckedOutCommitAsync_is_false_until_the_branch_has_a_commit()
    {
        using var service = CreateService();

        bool beforeCommit = await service.HasCheckedOutCommitAsync(Repository, CancellationToken.None);
        await CommitFileAsync("project.bep", "{}\n", "first commit");
        bool afterCommit = await service.HasCheckedOutCommitAsync(Repository, CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(beforeCommit, Is.False);
            Assert.That(afterCommit, Is.True);
        });
    }

    [Test]
    public async Task HasCheckedOutCommitAsync_surfaces_failures_other_than_a_missing_commit()
    {
        string directory = CreateTemporaryDirectory();
        using var service = CreateService();

        await Assert.CatchAsync<GitOperationException>(
            async () => await service.HasCheckedOutCommitAsync(
                new RepositoryInfo(directory, directory),
                CancellationToken.None));
    }

    [Test]
    public async Task InitializeAsync_sets_main_without_relying_on_the_init_default_branch()
    {
        string projectRoot = CreateTemporaryDirectory();
        var runner = new RecordingInitializationRunner(CreateRunner());
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository: null,
            watcher: null,
            _ => runner);

        await service.InitializeAsync(
            new InitOptions(
                new RepositoryInfo(projectRoot, projectRoot),
                UseLfsWhenAvailable: false)
            {
                Identity = new GitIdentity(
                    "Beutl Test",
                    "beutl-test@example.invalid"),
            },
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(runner.Commands, Does.Contain("init"));
            Assert.That(
                runner.Commands,
                Does.Contain("symbolic-ref HEAD refs/heads/main"));
            Assert.That(runner.Commands, Does.Not.Contain("init -b main"));
        });
    }

    [Test]
    public async Task InitializeAsync_uses_the_configured_default_branch()
    {
        string projectRoot = CreateTemporaryDirectory();
        string globalConfig = Path.Combine(CreateTemporaryDirectory(), "gitconfig");
        await File.WriteAllTextAsync(globalConfig, "[init]\n\tdefaultBranch = trunk\n");
        var runner = new RecordingInitializationRunner(CreateRunnerWithGlobalConfig(globalConfig));
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository: null,
            watcher: null,
            _ => runner);

        await service.InitializeAsync(
            new InitOptions(
                new RepositoryInfo(projectRoot, projectRoot),
                UseLfsWhenAvailable: false)
            {
                Identity = new GitIdentity(
                    "Beutl Test",
                    "beutl-test@example.invalid"),
            },
            CancellationToken.None);

        GitCommandResult head = await CreateRunner().RunAsync(
            new RepositoryInfo(projectRoot, projectRoot),
            ["symbolic-ref", "HEAD"],
            GitCommandOptions.Local,
            CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(head.Stdout.Trim(), Is.EqualTo("refs/heads/trunk"));
            Assert.That(runner.Commands, Does.Contain("symbolic-ref HEAD refs/heads/trunk"));
        });
    }

    [Test]
    public async Task InitializeAsync_uses_main_when_the_configured_default_branch_is_invalid()
    {
        // Git itself refuses to init with an invalid init.defaultBranch, so this must not block enabling.
        string projectRoot = CreateTemporaryDirectory();
        string globalConfig = Path.Combine(CreateTemporaryDirectory(), "gitconfig");
        await File.WriteAllTextAsync(globalConfig, "[init]\n\tdefaultBranch = bad..name\n");
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository: null,
            watcher: null,
            _ => CreateRunnerWithGlobalConfig(globalConfig));

        await service.InitializeAsync(
            new InitOptions(
                new RepositoryInfo(projectRoot, projectRoot),
                UseLfsWhenAvailable: false)
            {
                Identity = new GitIdentity(
                    "Beutl Test",
                    "beutl-test@example.invalid"),
            },
            CancellationToken.None);

        GitCommandResult head = await CreateRunner().RunAsync(
            new RepositoryInfo(projectRoot, projectRoot),
            ["symbolic-ref", "HEAD"],
            GitCommandOptions.Local,
            CancellationToken.None);
        Assert.That(head.Stdout.Trim(), Is.EqualTo("refs/heads/main"));
    }

    [Test]
    public async Task CommitAllAsync_creates_one_snapshot_and_skips_a_clean_tree()
    {
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "{}\n");
        using var service = CreateService();

        CommitResult first = await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);
        CommitResult second = await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);
        GitCommandResult log = await RunGitAsync("log", "-1", "--format=%s%n%b");
        GitCommandResult count = await RunGitAsync("rev-list", "--count", "HEAD");

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.TypeOf<CommitResult.Committed>());
            Assert.That(second, Is.TypeOf<CommitResult.NoChanges>());
            Assert.That(count.Stdout.Trim(), Is.EqualTo("1"));
            Assert.That(log.Stdout, Does.StartWith("beutl: snapshot on save\n"));
            Assert.That(log.Stdout, Does.Contain("Beutl-Snapshot: save"));
        });
    }

    [Test]
    public async Task CommitAllAsync_rejects_detached_HEAD_before_staging_or_committing()
    {
        await CommitFileAsync("project.bep", "baseline\n", "baseline");
        string detachedTip = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        await RunGitAsync("checkout", "--detach", detachedTip);
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "changed\n");
        using var service = CreateService();

        await Assert.ThrowsAsync<DetachedHeadNotSupportedException>(
            async () => await service.CommitAllAsync(
                "beutl: snapshot on save",
                SnapshotKind.Save,
                CancellationToken.None));

        GitCommandResult currentTip = await RunGitAsync("rev-parse", "HEAD");
        GitCommandResult staged = await RunGitAsync("diff", "--cached", "--name-only");
        Assert.Multiple(() =>
        {
            Assert.That(currentTip.Stdout.Trim(), Is.EqualTo(detachedTip));
            Assert.That(staged.Stdout, Is.Empty);
            Assert.That(
                File.ReadAllText(Path.Combine(Root, "project.bep")),
                Is.EqualTo("changed\n"));
        });
    }

    [Test]
    public async Task CommitAllAsync_skips_unattended_snapshot_without_staging_when_identity_is_missing()
    {
        await RunGitAsync("config", "--unset", "user.name");
        await RunGitAsync("config", "--unset", "user.email");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "{}\n");
        using var service = CreateService();

        CommitResult result = await service.CommitAllAsync(
            "beutl: snapshot on close",
            SnapshotKind.Close,
            CancellationToken.None);
        GitCommandResult staged = await RunGitAsync("diff", "--cached", "--name-only");

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.SkippedNoIdentity>());
            Assert.That(staged.Stdout, Is.Empty);
        });
    }

    [Test]
    public async Task Retirement_reports_missing_identity_without_publishing_the_backend_notice()
    {
        await RunGitAsync("config", "--unset", "user.name");
        await RunGitAsync("config", "--unset", "user.email");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "{}\n");
        var notices = new List<VersionControlPolicyNotice>();
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            Repository,
            watcher: null,
            _ => CreateRunner(),
            policyNoticeSink: (notice, _) =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            });

        CommitResult? result = await ((IProjectVersionControlBackend)service).RetireAsync(
            new ProjectVersionControlFinalSnapshot(
                "beutl: snapshot on close",
                SnapshotKind.Close));

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.SkippedNoIdentity>());
            Assert.That(notices, Is.Empty);
        });
    }

    [Test]
    public async Task CommitAllAsync_ignores_Beutl_temporary_resource_artifacts()
    {
        await CommitFileAsync("project.bep", "{}\n", "baseline");
        string resourceDirectory = Path.Combine(Root, "resources");
        Directory.CreateDirectory(resourceDirectory);
        await File.WriteAllTextAsync(Path.Combine(resourceDirectory, "preview.tmp"), "temporary\n");
        using var service = CreateService();

        CommitResult result = await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);

        Assert.That(result, Is.TypeOf<CommitResult.NoChanges>());
    }

    [Test]
    public async Task CommitAllAsync_ignores_Beutl_state_scene_artifacts()
    {
        await CommitFileAsync("project.bep", "{}\n", "baseline");
        string stateDirectory = Path.Combine(Root, ".beutl");
        Directory.CreateDirectory(stateDirectory);
        await File.WriteAllTextAsync(Path.Combine(stateDirectory, "recovery.scene"), "temporary\n");
        using var service = CreateService();

        CommitResult result = await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);

        Assert.That(result, Is.TypeOf<CommitResult.NoChanges>());
    }

    [TestCase(".beutl", ".beutl")]
    [TestCase(".BeUtL", ".BeUtL")]
    [TestCase(".beutl", ".beutl/child")]
    public async Task CommitAllAsync_allows_an_inaccessible_ignored_Beutl_state_subtree(
        string stateDirectoryName,
        string inaccessibleRelativePath)
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Unix directory permissions are not available on Windows.");
            return;
        }

        await CommitFileAsync("project.bep", "{}\n", "baseline");
        await File.WriteAllTextAsync(
            Path.Combine(Root, ".gitignore"),
            $"**/{stateDirectoryName}/\n");
        await RunGitAsync("add", "--", ".gitignore");
        await RunGitAsync("commit", "-m", "ignore Beutl state");
        string stateDirectory = Path.Combine(Root, stateDirectoryName);
        Directory.CreateDirectory(stateDirectory);
        string inaccessibleDirectory = Path.Combine(
            Root,
            inaccessibleRelativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(inaccessibleDirectory);
        string stateFile = Path.Combine(inaccessibleDirectory, "recovery.scene");
        await File.WriteAllTextAsync(stateFile, "temporary\n");
        File.SetUnixFileMode(inaccessibleDirectory, UnixFileMode.None);
        CommitResult? result = null;
        try
        {
            try
            {
                _ = Directory.EnumerateFileSystemEntries(inaccessibleDirectory).FirstOrDefault();
                Assert.Ignore("The current user can still enumerate a mode-000 directory.");
                return;
            }
            catch (UnauthorizedAccessException)
            {
            }

            using var service = CreateService();
            result = await service.CommitAllAsync(
                "beutl: snapshot on save",
                SnapshotKind.Save,
                CancellationToken.None);
        }
        finally
        {
            File.SetUnixFileMode(
                inaccessibleDirectory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.NoChanges>());
            Assert.That(File.Exists(stateFile), Is.True);
        });
    }

    [Test]
    public async Task Identity_is_read_and_written_in_repository_local_config()
    {
        await RunGitAsync("config", "--unset", "user.name");
        await RunGitAsync("config", "--unset", "user.email");
        using var service = CreateService();

        var expected = new GitIdentity("Local User", "local@example.invalid");
        await service.SetLocalIdentityAsync(expected, CancellationToken.None);
        GitCommandResult localName = await RunGitAsync("config", "--local", "--get", "user.name");
        GitCommandResult localEmail = await RunGitAsync("config", "--local", "--get", "user.email");

        Assert.Multiple(() =>
        {
            Assert.That(localName.Stdout.Trim(), Is.EqualTo(expected.Name));
            Assert.That(localEmail.Stdout.Trim(), Is.EqualTo(expected.Email));
        });
    }

    [Test]
    public async Task SetLocalIdentityAsync_keeps_the_new_name_when_the_email_write_fails()
    {
        // Git writes each value on its own, so a failure in between leaves the name written.
        await RunGitAsync("config", "--local", "user.name", "Original Name");
        await RunGitAsync("config", "--local", "user.email", "original@example.invalid");
        var runner = new FailingLocalConfigWriteRunner(
            CreateRunner(),
            "user.email",
            new GitOperationException(4, "simulated config write failure"));
        using var service = CreateService(runner: runner);

        await Assert.ThrowsAsync<GitOperationException>(
            async () => await service.SetLocalIdentityAsync(
                new GitIdentity("Replacement Name", "replacement@example.invalid"),
                CancellationToken.None));

        IReadOnlyList<string> names = await GetLocalConfigValuesAsync("user.name");
        IReadOnlyList<string> emails = await GetLocalConfigValuesAsync("user.email");
        Assert.Multiple(() =>
        {
            Assert.That(names, Is.EqualTo(new[] { "Replacement Name" }));
            Assert.That(emails, Is.EqualTo(new[] { "original@example.invalid" }));
        });
    }

    [Test]
    public async Task SetLocalIdentityAsync_preserves_a_foreign_configuration_lock()
    {
        await RunGitAsync("config", "--local", "user.name", "Original Name");
        await RunGitAsync("config", "--local", "user.email", "original@example.invalid");
        string lockPath = Path.Combine(Root, ".git", "config.lock");
        await File.WriteAllTextAsync(lockPath, "foreign lock sentinel\n");
        using var service = CreateService();

        await Assert.ThrowsAsync<GitOperationException>(
            async () => await service.SetLocalIdentityAsync(
                new GitIdentity("Replacement Name", "replacement@example.invalid"),
                CancellationToken.None));

        IReadOnlyList<string> names = await GetLocalConfigValuesAsync("user.name");
        IReadOnlyList<string> emails = await GetLocalConfigValuesAsync("user.email");
        Assert.Multiple(() =>
        {
            Assert.That(names, Is.EqualTo(new[] { "Original Name" }));
            Assert.That(emails, Is.EqualTo(new[] { "original@example.invalid" }));
            Assert.That(File.ReadAllText(lockPath), Is.EqualTo("foreign lock sentinel\n"));
        });
    }

    [Test]
    public async Task CommitAllAsync_scopes_commit_and_preserves_foreign_staged_changes()
    {
        await CommitFileAsync("baseline.txt", "baseline\n", "baseline");
        string projectRoot = Path.Combine(Root, "nested-project");
        Directory.CreateDirectory(projectRoot);
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{}\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "foreign.txt"), "foreign\n");
        await RunGitAsync("add", "--", "foreign.txt");
        var repository = new RepositoryInfo(Root, projectRoot);
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository,
            watcher: null,
            _ => CreateRunner());

        CommitResult result = await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);
        GitCommandResult committed = await RunGitAsync("show", "--format=", "--name-only", "HEAD");
        GitCommandResult staged = await RunGitAsync("diff", "--cached", "--name-only");

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.Committed>());
            Assert.That(committed.Stdout, Does.Contain("nested-project/project.bep"));
            Assert.That(committed.Stdout, Does.Not.Contain("foreign.txt"));
            Assert.That(staged.Stdout.Trim(), Is.EqualTo("foreign.txt"));
        });
    }

    [Test]
    public async Task Stale_lock_failure_is_exposed_and_the_lock_left_in_place()
    {
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "{}\n");
        string lockPath = Path.Combine(Root, ".git", "index.lock");
        await File.WriteAllTextAsync(lockPath, "");
        File.SetLastWriteTimeUtc(
            lockPath,
            DateTime.UtcNow - GitCliRunner.StaleLockAge - TimeSpan.FromMinutes(1));
        using GitCliVersionControlService service = CreateService();
        var completion = new TaskCompletionSource<RepositoryLockInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.RecoverableLockAvailable += (_, lockInfo) =>
            completion.TrySetResult(lockInfo);

        await Assert.ThrowsAsync<GitOperationException>(
            async () => await service.CommitAllAsync(
                "beutl: snapshot on save",
                SnapshotKind.Save,
                CancellationToken.None));
        RepositoryLockInfo lockInfo = await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(service.RecoverableLock, Is.EqualTo(lockInfo));
            Assert.That(File.Exists(lockPath), Is.True);
        });
    }

    [Test]
    public async Task Stale_lock_is_kept_while_it_exists_and_forgotten_after_it_is_removed()
    {
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "{}\n");
        string lockPath = Path.Combine(Root, ".git", "index.lock");
        await File.WriteAllTextAsync(lockPath, "");
        File.SetLastWriteTimeUtc(
            lockPath,
            DateTime.UtcNow - GitCliRunner.StaleLockAge - TimeSpan.FromMinutes(1));
        using GitCliVersionControlService service = CreateService();
        await Assert.ThrowsAsync<GitOperationException>(
            async () => await service.CommitAllAsync(
                "beutl: snapshot on save",
                SnapshotKind.Save,
                CancellationToken.None));
        RepositoryLockInfo? captured = service.RecoverableLock;

        await service.GetStatusAsync(CancellationToken.None);
        Assert.That(service.RecoverableLock, Is.Not.Null.And.SameAs(captured));

        File.Delete(lockPath);
        await service.GetStatusAsync(CancellationToken.None);
        Assert.That(service.RecoverableLock, Is.Null);
    }

    [Test]
    public async Task Stale_current_branch_lock_failure_is_exposed()
    {
        await CommitFileAsync("baseline.txt", "baseline\n", "baseline");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "{}\n");
        string lockPath = Path.Combine(Root, ".git", "refs", "heads", "main.lock");
        await File.WriteAllTextAsync(lockPath, "stale");
        File.SetLastWriteTimeUtc(
            lockPath,
            DateTime.UtcNow - GitCliRunner.StaleLockAge - TimeSpan.FromMinutes(1));
        using GitCliVersionControlService service = CreateService();
        var completion = new TaskCompletionSource<RepositoryLockInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.RecoverableLockAvailable += (_, lockInfo) =>
            completion.TrySetResult(lockInfo);

        GitOperationException? exception = await Assert.ThrowsAsync<GitOperationException>(
            async () => await service.CommitAllAsync(
                "beutl: snapshot on save",
                SnapshotKind.Save,
                CancellationToken.None));
        RepositoryLockInfo lockInfo = await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.IsRepositoryLockFailure, Is.True);
            Assert.That(
                FilePathComparison.AreSameCanonicalPath(lockInfo.LockPath, lockPath),
                Is.True);
            Assert.That(service.RecoverableLock, Is.EqualTo(lockInfo));
            Assert.That(File.Exists(lockPath), Is.True);
        });
    }

    [Test]
    public async Task Mapped_remote_failure_still_exposes_recoverable_lock()
    {
        await CommitFileAsync("project.bep", "baseline\n", "baseline");
        var expectedLock = new RepositoryLockInfo(
            Path.Combine(Root, ".git", "index.lock"),
            DateTimeOffset.UtcNow - GitCliRunner.StaleLockAge - TimeSpan.FromMinutes(1));
        var runner = new RemoteLockFailureRunner(CreateRunner(), expectedLock);
        using var service = CreateService(runner: runner);
        var completion = new TaskCompletionSource<RepositoryLockInfo>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        service.RecoverableLockAvailable += (_, lockInfo) =>
            completion.TrySetResult(lockInfo);

        RemoteOpResult result = await service.PushAsync(
            progress: null,
            CancellationToken.None);
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<RemoteOpResult.Failed>());
            Assert.That(runner.PushCalls, Is.EqualTo(1));
            Assert.That(runner.LockProbeCalls, Is.EqualTo(1));
            Assert.That(service.RecoverableLock, Is.SameAs(expectedLock));
        });
        RepositoryLockInfo actual = await completion.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.That(actual, Is.EqualTo(expectedLock));
    }

    [Test]
    public async Task Exclusive_operation_exposes_lock_in_a_wrapped_aggregate_branch()
    {
        var expectedLock = new RepositoryLockInfo(
            Path.Combine(Root, ".git", "index.lock"),
            DateTimeOffset.UtcNow - GitCliRunner.StaleLockAge - TimeSpan.FromMinutes(1));
        var runner = new FailingInitialCommitRunner(CreateRunner(), expectedLock);
        using var service = CreateService(runner: runner);
        await service.GetStatusAsync(CancellationToken.None);
        var expectedFailure = new InvalidOperationException(
            "recovery wrapper",
            new AggregateException(
                new InvalidOperationException("first recovery failure"),
                new GitOperationException(
                    1,
                    $"fatal: Unable to create '{expectedLock.LockPath}': index.lock exists.")));

        InvalidOperationException? actual = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await service.ExecuteExclusiveAsync(
                _ => Task.FromException<bool>(expectedFailure),
                CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(actual, Is.SameAs(expectedFailure));
            Assert.That(service.RecoverableLock, Is.SameAs(expectedLock));
        });
    }

    [Test]
    public async Task GetHistoryAsync_pages_commits_and_parses_snapshot_trailers()
    {
        await CommitFileAsync("project.bep", "one\n", "manual baseline");
        using var service = CreateService();

        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "two\n");
        await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "three\n");
        await service.CommitAllAsync(
            "beutl: snapshot on close",
            SnapshotKind.Close,
            CancellationToken.None);

        IReadOnlyList<CommitInfo> firstPage = await service.GetHistoryAsync(
            0,
            2,
            CancellationToken.None);
        IReadOnlyList<CommitInfo> secondPage = await service.GetHistoryAsync(
            2,
            2,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(firstPage, Has.Count.EqualTo(2));
            Assert.That(firstPage[0].Kind, Is.EqualTo(SnapshotKind.Close));
            Assert.That(firstPage[0].Subject, Is.EqualTo("beutl: snapshot on close"));
            Assert.That(firstPage[0].AuthorName, Is.EqualTo("Beutl Test"));
            Assert.That(firstPage[0].Sha, Has.Length.EqualTo(40));
            Assert.That(firstPage[1].Kind, Is.EqualTo(SnapshotKind.Save));
            Assert.That(secondPage, Has.Count.EqualTo(1));
            Assert.That(secondPage[0].Kind, Is.EqualTo(SnapshotKind.Manual));
            Assert.That(secondPage[0].Subject, Is.EqualTo("manual baseline"));
        });
    }

    [TestCase("save")]
    [TestCase("close")]
    [TestCase("safety")]
    [TestCase("restore")]
    [TestCase("recovery")]
    [TestCase("init")]
    public async Task Manual_commit_with_reserved_snapshot_trailer_remains_manual(
        string injectedKind)
    {
        await CommitFileAsync("project.bep", "before\n", "baseline");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "milestone\n");
        using var service = CreateService();
        string message = $"named milestone\n\nBeutl-Snapshot: {injectedKind}";

        CommitResult result = await service.CommitAllAsync(
            message,
            SnapshotKind.Manual,
            CancellationToken.None);
        CommitInfo history = (await service.GetHistoryAsync(
            skip: 0,
            take: 1,
            CancellationToken.None)).Single();
        string body = (await RunGitAsync("log", "-1", "--format=%B")).Stdout;
        string trailer = (await RunGitAsync(
                "log",
                "-1",
                "--format=%(trailers:key=Beutl-Snapshot,valueonly)"))
            .Stdout;

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.Committed>());
            Assert.That(history.Subject, Is.EqualTo("named milestone"));
            Assert.That(history.Kind, Is.EqualTo(SnapshotKind.Manual));
            Assert.That(body, Does.Contain($"Beutl-Snapshot: {injectedKind}"));
            Assert.That(body, Does.Contain("Beutl-Snapshot: manual"));
            Assert.That(trailer.Trim(), Is.EqualTo("manual"));
        });
    }

    [Test]
    public async Task GetHistoryAsync_parses_recovery_snapshot_trailer()
    {
        await CommitFileAsync("project.bep", "before\n", "baseline");
        using var service = CreateService();
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "recovered\n");

        await service.CommitAllAsync(
            "beutl: recover project state after failed restore",
            SnapshotKind.Recovery,
            CancellationToken.None);
        CommitInfo recovery = (await service.GetHistoryAsync(
            0,
            1,
            CancellationToken.None)).Single();

        Assert.That(recovery.Kind, Is.EqualTo(SnapshotKind.Recovery));
    }

    [Test]
    public async Task History_and_commit_views_disable_signature_output()
    {
        await CommitFileAsync("project.bep", "one\n", "baseline");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "two\n");
        var runner = new RecordingGitCliRunner(CreateRunner());
        using var service = CreateService(runner: runner);
        CommitResult result = await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);
        string sha = ((CommitResult.Committed)result).Sha;
        runner.Commands.Clear();

        await service.GetHistoryAsync(0, 10, CancellationToken.None);
        await service.GetCommitFilesAsync(sha, CancellationToken.None);
        await service.GetDiffAsync(sha, "project.bep", CancellationToken.None);

        IReadOnlyList<IReadOnlyList<string>> parsedCommands = runner.Commands
            .Select(static command => command.Arguments)
            .Where(static command => command.Contains("log")
                                     || command.FirstOrDefault() == "show")
            .ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(parsedCommands, Has.Count.EqualTo(3));
            Assert.That(parsedCommands, Has.All.Contains("--no-show-signature"));
        });
    }

    [Test]
    public async Task Automatic_snapshots_disable_signing_while_manual_commits_preserve_user_configuration()
    {
        await CommitFileAsync("project.bep", "baseline\n", "baseline");
        var runner = new RecordingGitCliRunner(CreateRunner());
        using var service = CreateService(runner: runner);

        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "automatic\n");
        await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "manual\n");
        await service.CommitAllAsync(
            "manual snapshot",
            SnapshotKind.Manual,
            CancellationToken.None);

        IReadOnlyList<string>[] commits = runner.Commands
            .Select(static command => command.Arguments)
            .Where(IsCommitCommand)
            .ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(commits, Has.Length.EqualTo(2));
            Assert.That(commits[0], Does.Contain("--no-gpg-sign"));
            Assert.That(commits[1], Does.Not.Contain("--no-gpg-sign"));
        });
    }

    [Test]
    public async Task Manual_commit_honors_enabled_signing_configuration()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("This test uses the Unix false executable as a deterministic failing signer.");
        }

        string falseExecutable = File.Exists("/usr/bin/false") ? "/usr/bin/false" : "/bin/false";
        await CommitFileAsync("project.bep", "baseline\n", "baseline");
        await RunGitAsync("config", "commit.gpgSign", "true");
        await RunGitAsync("config", "gpg.program", falseExecutable);
        var runner = new RecordingGitCliRunner(CreateRunner());
        using var service = CreateService(runner: runner);

        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "automatic\n");
        Assert.That(
            await service.CommitAllAsync(
                "beutl: snapshot on save",
                SnapshotKind.Save,
                CancellationToken.None),
            Is.TypeOf<CommitResult.Committed>());
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "manual\n");

        await Assert.ThrowsAsync<GitOperationException>(async () => await service.CommitAllAsync(
            "manual snapshot",
            SnapshotKind.Manual,
            CancellationToken.None));

        IReadOnlyList<string>[] commits = runner.Commands
            .Select(static command => command.Arguments)
            .Where(IsCommitCommand)
            .ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(commits, Has.Length.EqualTo(2));
            Assert.That(commits[0], Does.Contain("--no-gpg-sign"));
            // Git itself applies commit.gpgSign to a manual commit, which the failing signer rejected.
            Assert.That(commits[1], Does.Not.Contain("--no-gpg-sign"));
        });
    }

    [Test]
    public async Task CommitAllAsync_waits_for_a_commit_hook_that_outlasts_the_local_timeout()
    {
        await CommitFileAsync("project.bep", "baseline\n", "baseline");
        // Hooks belong to the user and can take long, such as a hook framework that sets up its tools
        // on the first run.
        await WriteHookAsync("pre-commit", "sleep 6\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "snapshot\n");
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            Repository,
            watcher: null,
            _ => CreateRunner(TimeSpan.FromSeconds(3)));

        CommitResult result = await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);

        Assert.That(result, Is.TypeOf<CommitResult.Committed>());
    }

    [Test]
    public async Task Manual_commit_waits_for_a_signer_that_outlasts_the_local_timeout()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("This test uses a POSIX shell script as a slow failing signer.");
            return;
        }

        await CommitFileAsync("project.bep", "baseline\n", "baseline");
        // A signer waiting for a passphrase must not be cut off. This one then fails, so no key is needed:
        // Git's own signing failure proves the command was allowed to finish.
        string signer = Path.Combine(CreateTemporaryDirectory(), "slow-signer");
        await File.WriteAllTextAsync(signer, "#!/bin/sh\nsleep 6\nexit 1\n");
        File.SetUnixFileMode(
            signer,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await RunGitAsync("config", "commit.gpgSign", "true");
        await RunGitAsync("config", "gpg.program", signer);
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "manual\n");
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            Repository,
            watcher: null,
            _ => CreateRunner(TimeSpan.FromSeconds(3)));

        await Assert.ThrowsAsync<GitOperationException>(async () => await service.CommitAllAsync(
            "manual snapshot",
            SnapshotKind.Manual,
            CancellationToken.None));
    }

    [Test]
    public async Task CommitAllAsync_names_the_snapshot_commit_it_made()
    {
        await CommitFileAsync("project.bep", "baseline\n", "baseline");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "snapshot\n");
        using var service = CreateService();

        var result = (CommitResult.Committed)await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);

        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        Assert.That(result.Sha, Is.EqualTo(head));
    }

    [Test]
    public async Task CommitAllAsync_honors_pre_commit_rejection_without_running_post_commit()
    {
        await CommitFileAsync("project.bep", "baseline\n", "baseline");
        string baseTip = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        await WriteHookAsync("pre-commit", "exit 17\n");
        await WriteHookAsync("post-commit", "printf 'post\\n' > hook-post.txt\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "snapshot\n");
        using var service = CreateService();

        await Assert.ThrowsAsync<GitOperationException>(async () => await service.CommitAllAsync(
            "manual snapshot",
            SnapshotKind.Manual,
            CancellationToken.None));

        string tipAfter = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        Assert.Multiple(() =>
        {
            Assert.That(tipAfter, Is.EqualTo(baseTip));
            Assert.That(File.Exists(Path.Combine(Root, "hook-post.txt")), Is.False);
        });
    }

    [TestCase("strip", false)]
    [TestCase("verbatim", true)]
    public async Task CommitAllAsync_honors_commit_cleanup_for_hook_edited_messages(
        string cleanup,
        bool preservesWhitespace)
    {
        await CommitFileAsync("project.bep", "baseline\n", "baseline");
        await RunGitAsync("config", "commit.cleanup", cleanup);
        await WriteHookAsync(
            "prepare-commit-msg",
            "cp \"$1\" prepare-seen.txt\n"
            + "printf '\\n#hook-comment\\nPrepared  \\n\\n\\n' >> \"$1\"\n");
        await WriteHookAsync(
            "commit-msg",
            "cp \"$1\" commit-msg-seen.txt\n"
            + "printf '\\nReviewed  \\n\\n\\n' >> \"$1\"\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "snapshot\n");
        using var service = CreateService();

        var result = (CommitResult.Committed)await service.CommitAllAsync(
            "manual snapshot  \n#input-comment",
            SnapshotKind.Manual,
            CancellationToken.None);
        string sha = result.Sha;
        string message = (await RunGitAsync("show", "-s", "--format=%B", sha)).Stdout;
        string prepareSeen = await File.ReadAllTextAsync(Path.Combine(Root, "prepare-seen.txt"));
        string commitMsgSeen = await File.ReadAllTextAsync(
            Path.Combine(Root, "commit-msg-seen.txt"));

        Assert.Multiple(() =>
        {
            Assert.That(prepareSeen, Does.Contain("#input-comment"));
            Assert.That(prepareSeen.Contains("manual snapshot  ", StringComparison.Ordinal),
                Is.EqualTo(preservesWhitespace));
            Assert.That(commitMsgSeen, Does.Contain("#hook-comment"));
            Assert.That(commitMsgSeen, Does.Contain("Prepared  "));
            Assert.That(message.Contains("#hook-comment", StringComparison.Ordinal),
                Is.EqualTo(preservesWhitespace));
            Assert.That(message.Contains("Prepared  ", StringComparison.Ordinal),
                Is.EqualTo(preservesWhitespace));
            Assert.That(message.Contains("Reviewed  ", StringComparison.Ordinal),
                Is.EqualTo(preservesWhitespace));
        });
    }

    [Test]
    public async Task CommitAllAsync_honors_automatic_comment_character_selection()
    {
        await CommitFileAsync("project.bep", "baseline\n", "baseline");
        await RunGitAsync("config", "commit.cleanup", "strip");
        await RunGitAsync("config", "core.commentChar", "auto");
        await WriteHookAsync(
            "prepare-commit-msg",
            "printf '\\n;remove-me\\n#keep-me\\nbody  \\n' >> \"$1\"\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "snapshot\n");
        using var service = CreateService();

        var result = (CommitResult.Committed)await service.CommitAllAsync(
            "manual snapshot\n#keep-initial",
            SnapshotKind.Manual,
            CancellationToken.None);

        string sha = result.Sha;
        string message = (await RunGitAsync("show", "-s", "--format=%B", sha)).Stdout;
        Assert.Multiple(() =>
        {
            Assert.That(message, Does.Contain("#keep-initial"));
            Assert.That(message, Does.Contain("#keep-me"));
            Assert.That(message, Does.Contain("body\n"));
            Assert.That(message, Does.Not.Contain(";remove-me"));
            Assert.That(message, Does.Not.Contain("body  "));
        });
    }

    [Test]
    public async Task Manual_commit_freezes_disabled_signing_before_pre_commit_hook()
    {
        await CommitFileAsync("project.bep", "baseline\n", "baseline");
        await RunGitAsync("config", "commit.gpgSign", "false");
        await WriteHookAsync(
            "pre-commit",
            "git config commit.gpgSign true\n"
            + "git config gpg.program definitely-not-a-signer\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "snapshot\n");
        var runner = new RecordingGitCliRunner(CreateRunner());
        using var service = CreateService(runner: runner);

        CommitResult result = await service.CommitAllAsync(
            "manual snapshot",
            SnapshotKind.Manual,
            CancellationToken.None);

        IReadOnlyList<string> commit = runner.Commands
            .Select(static command => command.Arguments)
            .Single(IsCommitCommand);
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.Committed>());
            Assert.That(commit, Does.Not.Contain("-S"));
        });
    }

    [Test]
    public async Task CommitAllAsync_returns_committed_when_post_commit_fails()
    {
        await CommitFileAsync("project.bep", "baseline\n", "baseline");
        await WriteHookAsync("post-commit", "exit 23\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "snapshot\n");
        using var service = CreateService();

        CommitResult result = await service.CommitAllAsync(
            "manual snapshot",
            SnapshotKind.Manual,
            CancellationToken.None);

        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.Committed>());
            Assert.That(
                ((CommitResult.Committed)result).Sha,
                Is.EqualTo(head));
        });
    }

    [Test]
    public async Task InitializeAsync_runs_commit_hooks_for_an_unborn_branch()
    {
        await WriteHookAsync(
            "prepare-commit-msg",
            "test \"$2\" = message || exit 31\n"
            + "test \"$#\" -eq 2 || exit 32\n"
            + "printf '\\nPrepared-By: init-hook\\n' >> \"$1\"\n");
        await WriteHookAsync(
            "post-commit",
            "printf '%s|%s\\n' \"$(git branch --show-current)\" "
            + "\"$(git rev-parse HEAD)\" > hook-post.txt\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "initial\n");
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository: null,
            watcher: null,
            _ => CreateRunner());

        await service.InitializeAsync(
            new InitOptions(Repository, UseLfsWhenAvailable: false),
            CancellationToken.None);

        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        string[] commitAndParents = (await RunGitAsync("rev-list", "--parents", "-n", "1", "HEAD"))
            .Stdout.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string message = (await RunGitAsync("show", "-s", "--format=%B", "HEAD")).Stdout;
        string post = (await File.ReadAllTextAsync(Path.Combine(Root, "hook-post.txt")))
            .TrimEnd('\r', '\n');
        Assert.Multiple(() =>
        {
            Assert.That(commitAndParents, Has.Length.EqualTo(1));
            Assert.That(message, Does.Contain("Prepared-By: init-hook"));
            Assert.That(message, Does.Contain("Beutl-Snapshot: init"));
            Assert.That(post, Is.EqualTo($"main|{head}"));
        });
    }

    [Test]
    public async Task RevisionContainsProjectFileAsync_rejects_revisions_without_the_project_file()
    {
        await CommitFileAsync("baseline.txt", "baseline\n", "baseline");
        string baseline = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        await CommitFileAsync("project.bep", "{}\n", "add project");
        string projectRevision = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        using var service = CreateService();

        Assert.Multiple(() =>
        {
            Assert.That(
                service.ExecuteExclusiveAsync(
                    transaction => transaction.RevisionContainsProjectFileAsync(
                        projectRevision,
                        Path.Combine(Root, "project.bep"),
                        CancellationToken.None),
                    CancellationToken.None).GetAwaiter().GetResult(),
                Is.True);
            Assert.That(
                service.ExecuteExclusiveAsync(
                    transaction => transaction.RevisionContainsProjectFileAsync(
                        baseline,
                        Path.Combine(Root, "project.bep"),
                        CancellationToken.None),
                    CancellationToken.None).GetAwaiter().GetResult(),
                Is.False);
        });
    }

    [Test]
    public async Task GetCommitFilesAsync_reports_added_modified_deleted_and_renamed_paths()
    {
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "one\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "delete.belm"), "delete\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "old.scene"), "rename\n");
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "baseline");

        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "two\n");
        File.Delete(Path.Combine(Root, "delete.belm"));
        File.Move(Path.Combine(Root, "old.scene"), Path.Combine(Root, "new.scene"));
        await File.WriteAllTextAsync(Path.Combine(Root, "added.belm"), "added\n");
        using var service = CreateService();
        var commit = (CommitResult.Committed)await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);

        IReadOnlyList<FileChange> files = await service.GetCommitFilesAsync(
            commit.Sha,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(files, Does.Contain(new FileChange("project.bep", FileChangeStatus.Modified)));
            Assert.That(files, Does.Contain(new FileChange("delete.belm", FileChangeStatus.Deleted)));
            Assert.That(files, Does.Contain(new FileChange("added.belm", FileChangeStatus.Added)));
            Assert.That(
                files,
                Does.Contain(new FileChange("new.scene", FileChangeStatus.Renamed, "old.scene")));
        });
    }

    [Test]
    public async Task Commit_views_show_merge_changes_against_the_first_parent()
    {
        await CommitFileAsync("project.bep", "baseline\n", "baseline");
        await RunGitAsync("checkout", "-b", "feature");
        await CommitFileAsync("feature.scene", "feature\n", "feature");
        await RunGitAsync("checkout", "main");
        await CommitFileAsync("main.belm", "main\n", "main");
        await RunGitAsync("merge", "--no-ff", "feature", "-m", "merge feature");
        string merge = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        using var service = CreateService();

        IReadOnlyList<FileChange> files = await service.GetCommitFilesAsync(
            merge,
            CancellationToken.None);
        string diff = await service.GetDiffAsync(
            merge,
            "feature.scene",
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(
                files,
                Does.Contain(new FileChange("feature.scene", FileChangeStatus.Added)));
            Assert.That(diff, Does.Contain("+feature"));
        });
    }

    [Test]
    public async Task Commit_read_apis_do_not_parse_caller_sha_as_an_option()
    {
        await CommitFileAsync("project.bep", "value\n", "baseline");
        using var service = CreateService();

        await Assert.MultipleAsync(async () =>
        {
            await Assert.ThrowsAsync<ArgumentException>(
                async () => await service.GetCommitFilesAsync(
                    "--format=%H",
                    CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(
                async () => await service.GetDiffAsync(
                    "--format=%H",
                    path: null,
                    CancellationToken.None));
        });
    }

    [Test]
    public async Task Commit_read_apis_accept_safe_hexadecimal_abbreviations()
    {
        await CommitFileAsync("project.bep", "value\n", "baseline");
        using var service = CreateService();
        CommitInfo commit = (await service.GetHistoryAsync(
            0,
            1,
            CancellationToken.None)).Single();

        IReadOnlyList<FileChange> files = await service.GetCommitFilesAsync(
            commit.ShortSha,
            CancellationToken.None);
        string diff = await service.GetDiffAsync(
            commit.ShortSha,
            path: null,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(files, Does.Contain(new FileChange("project.bep", FileChangeStatus.Added)));
            Assert.That(diff, Does.Contain("+value"));
        });
    }

    [TestCase("abc")]
    [TestCase("abcdz")]
    [TestCase("--abcd")]
    [TestCase("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0")]
    public async Task Commit_read_apis_reject_unsafe_or_out_of_range_object_names(string sha)
    {
        using var service = CreateService();

        await Assert.MultipleAsync(async () =>
        {
            await Assert.ThrowsAsync<ArgumentException>(
                async () => await service.GetCommitFilesAsync(sha, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(
                async () => await service.GetDiffAsync(sha, null, CancellationToken.None));
        });
    }

    [Test]
    public async Task GetDiffAsync_returns_unified_text_for_one_file()
    {
        await CommitFileAsync("project.bep", "old value\n", "baseline");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "new value\n");
        using var service = CreateService();
        var commit = (CommitResult.Committed)await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);

        string diff = await service.GetDiffAsync(
            commit.Sha,
            "project.bep",
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(diff, Does.Contain("--- a/project.bep"));
            Assert.That(diff, Does.Contain("+++ b/project.bep"));
            Assert.That(diff, Does.Contain("-old value"));
            Assert.That(diff, Does.Contain("+new value"));
            Assert.That(diff, Does.Not.Contain(GitCliVersionControlService.DiffTruncationMarker));
        });
    }

    [Test]
    public async Task GetDiffAsync_disables_configured_color_output()
    {
        await RunGitAsync("config", "color.ui", "always");
        await CommitFileAsync("project.bep", "old value\n", "baseline");
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "new value\n");
        using var service = CreateService();
        var commit = (CommitResult.Committed)await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);

        string diff = await service.GetDiffAsync(
            commit.Sha,
            "project.bep",
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(diff, Does.Contain("--- a/project.bep"));
            Assert.That(diff, Does.Contain("+new value"));
            Assert.That(diff, Does.Not.Contain("\u001b["));
        });
    }

    [Test]
    public async Task CommitAllAsync_does_not_traverse_an_unreferenced_directory_symbolic_link()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("This regression requires Unix symbolic-link semantics.");
        }

        await CommitFileAsync("project.bep", "{}\n", "initial");
        string externalRoot = CreateTemporaryDirectory();
        // Following the link would find the .git beyond it as a nested repository.
        Directory.CreateDirectory(Path.Combine(externalRoot, ".git"));

        string linkedDirectory = Path.Combine(Root, "unreferenced");
        SymbolicLinks.CreateOrIgnore(linkedDirectory, externalRoot, directory: true);
        await RunGitAsync("add", "--", "unreferenced");
        await RunGitAsync("commit", "-m", "track unreferenced link");
        using var service = CreateService();

        CommitResult result = await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);

        Assert.That(result, Is.TypeOf<CommitResult.NoChanges>());
    }

    [Test]
    public async Task GetDiffAsync_treats_pathspec_magic_like_top_as_a_literal_file_name()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("Windows file names cannot contain a colon.");
        }

        await CommitFileAsync(":(top)", "old literal\n", "literal baseline");
        await CommitFileAsync("other.bep", "old other\n", "other baseline");
        await File.WriteAllTextAsync(Path.Combine(Root, ":(top)"), "new literal\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "other.bep"), "new other\n");
        using var service = CreateService();
        var commit = (CommitResult.Committed)await service.CommitAllAsync(
            "literal path update",
            SnapshotKind.Save,
            CancellationToken.None);

        string diff = await service.GetDiffAsync(
            commit.Sha,
            ":(top)",
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(diff, Does.Contain("+new literal"));
            Assert.That(diff, Does.Not.Contain("+new other"));
        });
    }

    [Test]
    public async Task GetDiffAsync_caps_output_at_one_megabyte_and_appends_marker()
    {
        await CommitFileAsync("large.belm", "old\n", "baseline");
        string largeContents = string.Concat(
            Enumerable.Repeat("a changed line that remains text\n", 40000));
        await File.WriteAllTextAsync(Path.Combine(Root, "large.belm"), largeContents);
        using var service = CreateService();
        var commit = (CommitResult.Committed)await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);

        string diff = await service.GetDiffAsync(
            commit.Sha,
            "large.belm",
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(diff, Does.EndWith(GitCliVersionControlService.DiffTruncationMarker));
            Assert.That(
                System.Text.Encoding.UTF8.GetByteCount(
                    diff[..^GitCliVersionControlService.DiffTruncationMarker.Length]),
                Is.LessThanOrEqualTo(GitCliVersionControlService.MaxDiffBytes));
        });
    }

    [Test]
    public async Task RestoreProjectTreeAsync_records_the_target_tree_after_the_safety_snapshot()
    {
        byte[] targetProject = [0x7b, 0x0a, 0x7d, 0x0a];
        byte[] targetElement = [0x31, 0x32, 0x33, 0x0a];
        await File.WriteAllTextAsync(
            Path.Combine(Root, ".gitignore"),
            "**/.beutl/\n*.tmp\n");
        await File.WriteAllBytesAsync(Path.Combine(Root, "project.bep"), targetProject);
        Directory.CreateDirectory(Path.Combine(Root, "elements"));
        await File.WriteAllBytesAsync(Path.Combine(Root, "elements", "base.belm"), targetElement);
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "target");
        string targetSha = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();

        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "later\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "elements", "base.belm"), "changed\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "elements", "later.belm"), "later\n");
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "later");
        string laterSha = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        string stateDirectory = Path.Combine(Root, ".beutl");
        Directory.CreateDirectory(stateDirectory);
        await File.WriteAllTextAsync(Path.Combine(stateDirectory, "view.json"), "keep\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "atomic.tmp"), "keep\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "elements", "later.belm"), "unsaved\n");

        using var service = CreateService();
        CommitResult safety = await service.CommitAllAsync(
            "beutl: safety snapshot before restore",
            SnapshotKind.Safety,
            CancellationToken.None);
        string safetySha = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        CommitResult targetRestore = await service.ExecuteExclusiveAsync(
            transaction => transaction.RestoreProjectTreeAsync(
                targetSha,
                "beutl: restore target",
                SnapshotKind.Restore,
                CancellationToken.None),
            CancellationToken.None);

        string restoreSha = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        string restoreTree = (await RunGitAsync("rev-parse", "HEAD^{tree}")).Stdout.Trim();
        string targetTree = (await RunGitAsync("rev-parse", $"{targetSha}^{{tree}}")).Stdout.Trim();
        string restoreParent = (await RunGitAsync("rev-parse", "HEAD^")).Stdout.Trim();
        string savedEdit = (await RunGitAsync("show", $"{safetySha}:elements/later.belm")).Stdout;
        string message = (await RunGitAsync("show", "-s", "--format=%s%n%b", "HEAD")).Stdout;
        string status = (await RunGitAsync("status", "--porcelain")).Stdout;
        Assert.Multiple(() =>
        {
            Assert.That(safety, Is.TypeOf<CommitResult.Committed>());
            Assert.That(
                targetRestore,
                Is.EqualTo(new CommitResult.Committed(restoreSha)));
            // The restore commit records exactly the target's tree, including the removal of the
            // file the target does not have, on top of the safety snapshot of the unsaved edit.
            Assert.That(restoreTree, Is.EqualTo(targetTree));
            Assert.That(restoreParent, Is.EqualTo(safetySha));
            Assert.That(savedEdit, Is.EqualTo("unsaved\n"));
            Assert.That(message, Does.StartWith("beutl: restore target\n"));
            Assert.That(message, Does.Contain("Beutl-Snapshot: restore"));
            Assert.That(status, Is.Empty);
            Assert.That(File.ReadAllBytes(Path.Combine(Root, "project.bep")), Is.EqualTo(targetProject));
            Assert.That(
                File.ReadAllBytes(Path.Combine(Root, "elements", "base.belm")),
                Is.EqualTo(targetElement));
            Assert.That(File.Exists(Path.Combine(Root, "elements", "later.belm")), Is.False);
            Assert.That(File.ReadAllText(Path.Combine(stateDirectory, "view.json")), Is.EqualTo("keep\n"));
            Assert.That(File.ReadAllText(Path.Combine(Root, "atomic.tmp")), Is.EqualTo("keep\n"));
        });

        await service.ExecuteExclusiveAsync(
            transaction => transaction.RestoreProjectTreeAsync(
                laterSha,
                "beutl: restore later",
                SnapshotKind.Restore,
                CancellationToken.None),
            CancellationToken.None);

        string laterTree = (await RunGitAsync("rev-parse", $"{laterSha}^{{tree}}")).Stdout.Trim();
        string secondRestoreTree = (await RunGitAsync("rev-parse", "HEAD^{tree}")).Stdout.Trim();
        Assert.Multiple(() =>
        {
            Assert.That(secondRestoreTree, Is.EqualTo(laterTree));
            Assert.That(File.ReadAllText(Path.Combine(Root, "project.bep")), Is.EqualTo("later\n"));
            Assert.That(
                File.ReadAllText(Path.Combine(Root, "elements", "later.belm")),
                Is.EqualTo("later\n"));
            Assert.That(File.ReadAllText(Path.Combine(stateDirectory, "view.json")), Is.EqualTo("keep\n"));
            Assert.That(File.ReadAllText(Path.Combine(Root, "atomic.tmp")), Is.EqualTo("keep\n"));
        });
    }

    [Test]
    public async Task RestoreProjectTreeAsync_puts_the_project_back_to_HEAD_when_the_commit_fails()
    {
        await CommitFileAsync("project.bep", "target\n", "target");
        string targetSha = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "later\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "later.belm"), "later\n");
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "later");
        string laterSha = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        // commit-msg runs once Git has read the message, after the restored files are staged.
        await WriteHookAsync("commit-msg", "exit 17\n");
        using var service = CreateService();

        await Assert.ThrowsAsync<GitOperationException>(() => service.ExecuteExclusiveAsync(
            transaction => transaction.RestoreProjectTreeAsync(
                targetSha,
                "beutl: restore target",
                SnapshotKind.Restore,
                CancellationToken.None),
            CancellationToken.None));

        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        string status = (await RunGitAsync("status", "--porcelain", "--untracked-files=all")).Stdout;
        Assert.Multiple(() =>
        {
            Assert.That(head, Is.EqualTo(laterSha));
            Assert.That(status, Is.Empty);
            Assert.That(File.ReadAllText(Path.Combine(Root, "project.bep")), Is.EqualTo("later\n"));
            Assert.That(File.ReadAllText(Path.Combine(Root, "later.belm")), Is.EqualTo("later\n"));
        });
    }

    [Test]
    public async Task CreateBranchAsync_switches_to_a_new_branch_at_the_selected_commit()
    {
        await CommitFileAsync("project.bep", "target\n", "target");
        string targetSha = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        await CommitFileAsync("project.bep", "current\n", "current");
        string mainSha = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        var runner = new RecordingGitCliRunner(CreateRunner());
        using var service = CreateService(runner: runner);

        await service.ExecuteExclusiveAsync(
            transaction => transaction.CreateBranchAsync("restored-state", targetSha, CancellationToken.None),
            CancellationToken.None);

        GitCommandResult branch = await RunGitAsync("branch", "--show-current");
        GitCommandResult newBranchSha = await RunGitAsync("rev-parse", "HEAD");
        GitCommandResult originalBranchSha = await RunGitAsync("rev-parse", "main");
        Assert.Multiple(() =>
        {
            Assert.That(branch.Stdout.Trim(), Is.EqualTo("restored-state"));
            Assert.That(newBranchSha.Stdout.Trim(), Is.EqualTo(targetSha));
            Assert.That(originalBranchSha.Stdout.Trim(), Is.EqualTo(mainSha));
            Assert.That(File.ReadAllText(Path.Combine(Root, "project.bep")), Is.EqualTo("target\n"));
        });

        await service.ExecuteExclusiveAsync(
            transaction => transaction.SwitchBranchAsync("main", CancellationToken.None),
            CancellationToken.None);
        GitCommandResult switchedBack = await RunGitAsync("branch", "--show-current");

        Assert.Multiple(() =>
        {
            Assert.That(switchedBack.Stdout.Trim(), Is.EqualTo("main"));
            Assert.That(
                File.ReadAllText(Path.Combine(Root, "project.bep")),
                Is.EqualTo("current\n"));
            Assert.That(
                runner.Commands
                    .Where(static invocation => GetGitSubcommand(invocation.Arguments) == "switch")
                    .Select(static invocation => invocation.Options.ExecutionKind),
                Is.EqualTo(
                [
                    GitCommandExecutionKind.LocalWithLfs,
                    GitCommandExecutionKind.LocalWithLfs,
                ]));
        });
    }

    [Test]
    public async Task CanCreateBranchAsync_accepts_a_valid_unused_local_name()
    {
        await CommitFileAsync("project.bep", "current\n", "current");
        using var service = CreateService();

        bool canCreate = await service.ExecuteExclusiveAsync(
            transaction => transaction.CanCreateBranchAsync(
                "new-feature",
                CancellationToken.None),
            CancellationToken.None);

        Assert.That(canCreate, Is.True);
    }

    [Test]
    public async Task CanCreateBranchAsync_rejects_an_invalid_name_without_mutation()
    {
        await CommitFileAsync("project.bep", "current\n", "current");
        string originalSha = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        using var service = CreateService();

        bool canCreate = await service.ExecuteExclusiveAsync(
            transaction => transaction.CanCreateBranchAsync(
                "invalid..branch",
                CancellationToken.None),
            CancellationToken.None);

        GitCommandResult currentBranch = await RunGitAsync("branch", "--show-current");
        GitCommandResult currentSha = await RunGitAsync("rev-parse", "HEAD");
        Assert.Multiple(() =>
        {
            Assert.That(canCreate, Is.False);
            Assert.That(currentBranch.Stdout.Trim(), Is.EqualTo("main"));
            Assert.That(currentSha.Stdout.Trim(), Is.EqualTo(originalSha));
        });
    }

    [TestCase("existing", "existing")]
    [TestCase("parent", "parent/child")]
    [TestCase("parent/child", "parent")]
    public async Task CanCreateBranchAsync_rejects_local_ref_namespace_collisions(
        string existingName,
        string candidateName)
    {
        await CommitFileAsync("project.bep", "current\n", "current");
        await RunGitAsync("branch", existingName);
        using var service = CreateService();

        bool canCreate = await service.ExecuteExclusiveAsync(
            transaction => transaction.CanCreateBranchAsync(
                candidateName,
                CancellationToken.None),
            CancellationToken.None);

        GitCommandResult currentBranch = await RunGitAsync("branch", "--show-current");
        Assert.Multiple(() =>
        {
            Assert.That(canCreate, Is.False);
            Assert.That(currentBranch.Stdout.Trim(), Is.EqualTo("main"));
        });
    }

    [Test]
    public async Task CanCreateBranchAsync_detects_an_existing_branch_when_a_tag_has_the_same_name()
    {
        await CommitFileAsync("project.bep", "current\n", "current");
        await RunGitAsync("branch", "ambiguous");
        await RunGitAsync("tag", "ambiguous");
        using var service = CreateService();

        bool canCreate = await service.ExecuteExclusiveAsync(
            transaction => transaction.CanCreateBranchAsync(
                "ambiguous",
                CancellationToken.None),
            CancellationToken.None);

        GitCommandResult currentBranch = await RunGitAsync("branch", "--show-current");
        Assert.Multiple(() =>
        {
            Assert.That(canCreate, Is.False);
            Assert.That(currentBranch.Stdout.Trim(), Is.EqualTo("main"));
        });
    }

    [TestCase("CaseAlias", "casealias", false)]
    [TestCase("CaseParent", "caseparent/child", false)]
    [TestCase("CaseParent/child", "caseparent", false)]
    [TestCase("PackedAlias", "packedalias", true)]
    [TestCase("PackedParent", "packedparent/child", true)]
    [TestCase("PackedParent/child", "packedparent", true)]
    public async Task CanCreateBranchAsync_rejects_case_aliases_on_any_ref_storage(
        string existingName,
        string candidateName,
        bool packRefs)
    {
        await CommitFileAsync("project.bep", "current\n", "current");
        await RunGitAsync("branch", existingName);
        if (packRefs)
        {
            await RunGitAsync("pack-refs", "--all", "--prune");
        }

        using var service = CreateService();
        bool canCreate = await service.ExecuteExclusiveAsync(
            transaction => transaction.CanCreateBranchAsync(
                candidateName,
                CancellationToken.None),
            CancellationToken.None);

        GitCommandResult currentBranch = await RunGitAsync("branch", "--show-current");
        Assert.Multiple(() =>
        {
            Assert.That(canCreate, Is.False);
            Assert.That(currentBranch.Stdout.Trim(), Is.EqualTo("main"));
        });
    }

    [Test]
    public async Task CanCreateBranchAsync_rejects_previous_branch_shorthand_normalization()
    {
        await CommitFileAsync("project.bep", "current\n", "current");
        await RunGitAsync("branch", "alternate");
        await RunGitAsync("switch", "alternate");
        await RunGitAsync("switch", "main");
        using var service = CreateService();

        bool canCreate = await service.ExecuteExclusiveAsync(
            transaction => transaction.CanCreateBranchAsync(
                "@{-1}",
                CancellationToken.None),
            CancellationToken.None);

        GitCommandResult currentBranch = await RunGitAsync("branch", "--show-current");
        Assert.Multiple(() =>
        {
            Assert.That(canCreate, Is.False);
            Assert.That(currentBranch.Stdout.Trim(), Is.EqualTo("main"));
        });
    }

    [Test]
    public async Task SwitchBranchAsync_rejects_Git_previous_branch_shorthand_even_when_the_ref_exists()
    {
        await CommitFileAsync("project.bep", "current\n", "current");
        await RunGitAsync("branch", "alternate");
        await RunGitAsync("switch", "alternate");
        await RunGitAsync("switch", "main");
        await RunGitAsync("update-ref", "refs/heads/-", "HEAD");
        using var service = CreateService();

        IReadOnlyList<BranchInfo> branches = await service.GetBranchesAsync(
            CancellationToken.None);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.ExecuteExclusiveAsync(
                transaction => transaction.SwitchBranchAsync("-", CancellationToken.None),
                CancellationToken.None));

        GitCommandResult currentBranch = await RunGitAsync("branch", "--show-current");
        Assert.Multiple(() =>
        {
            Assert.That(branches.Select(branch => branch.Name), Does.Contain("-"));
            Assert.That(currentBranch.Stdout.Trim(), Is.EqualTo("main"));
        });
    }

    [Test]
    public async Task CreateBranchAsync_rejects_option_like_revision_before_mutation()
    {
        await CommitFileAsync("project.bep", "current\n", "current");
        string originalSha = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        using var service = CreateService();

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await service.ExecuteExclusiveAsync(
                transaction => transaction.CreateBranchAsync(
                    "injected-option",
                    "--discard-changes",
                    CancellationToken.None),
                CancellationToken.None));

        GitCommandResult currentBranch = await RunGitAsync("branch", "--show-current");
        GitCommandResult injectedBranch = await RunGitAsync("branch", "--list", "injected-option");
        GitCommandResult currentSha = await RunGitAsync("rev-parse", "HEAD");
        Assert.Multiple(() =>
        {
            Assert.That(currentBranch.Stdout.Trim(), Is.EqualTo("main"));
            Assert.That(injectedBranch.Stdout, Is.Empty);
            Assert.That(currentSha.Stdout.Trim(), Is.EqualTo(originalSha));
        });
    }

    [Test]
    public async Task Branches_can_be_listed_created_and_switched_after_diverging()
    {
        await CommitFileAsync("project.bep", "base\n", "base");
        string baseSha = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        using var service = CreateService();

        await service.ExecuteExclusiveAsync(
            transaction => transaction.CreateBranchAsync("alternate", baseSha, CancellationToken.None),
            CancellationToken.None);
        IReadOnlyList<BranchInfo> afterCreate = await service.GetBranchesAsync(
            CancellationToken.None);
        await CommitFileAsync("project.bep", "alternate\n", "alternate");
        string alternateSha = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();

        await service.ExecuteExclusiveAsync(
            transaction => transaction.SwitchBranchAsync("main", CancellationToken.None),
            CancellationToken.None);
        await CommitFileAsync("project.bep", "main\n", "main");
        string mainSha = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        IReadOnlyList<BranchInfo> onMain = await service.GetBranchesAsync(
            CancellationToken.None);

        await service.ExecuteExclusiveAsync(
            transaction => transaction.SwitchBranchAsync("alternate", CancellationToken.None),
            CancellationToken.None);
        string mergeBase = (await RunGitAsync(
            "merge-base",
            "main",
            "alternate")).Stdout.Trim();

        Assert.Multiple(() =>
        {
            Assert.That(afterCreate.Single(branch => branch.Name == "alternate").IsCurrent, Is.True);
            Assert.That(mergeBase, Is.EqualTo(baseSha));
            Assert.That(mainSha, Is.Not.EqualTo(alternateSha));
            Assert.That(onMain.Single(branch => branch.Name == "main").IsCurrent, Is.True);
            Assert.That(onMain.Single(branch => branch.Name == "alternate").IsCurrent, Is.False);
            Assert.That(File.ReadAllText(Path.Combine(Root, "project.bep")), Is.EqualTo("alternate\n"));
        });
    }

    [Test]
    public async Task Worktree_mutations_are_rejected_until_the_project_is_closed()
    {
        await CommitFileAsync("project.bep", "previous\n", "previous");
        string previous = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        await CommitFileAsync("project.bep", "current\n", "current");
        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        using var service = CreateService(isWorktreeMutationAllowed: static () => false);

        await Assert.MultipleAsync(async () =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await service.ExecuteExclusiveAsync(
                    transaction => transaction.RestoreProjectTreeAsync(
                        previous,
                        "blocked restore",
                        SnapshotKind.Restore,
                        CancellationToken.None),
                    CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await service.ExecuteExclusiveAsync(
                    transaction => transaction.PullFastForwardAsync(head, CancellationToken.None),
                    CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await service.ExecuteExclusiveAsync(
                    transaction => transaction.CreateBranchAsync("blocked-branch", previous, CancellationToken.None),
                    CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await service.ExecuteExclusiveAsync(
                    transaction => transaction.SwitchBranchAsync("main", CancellationToken.None),
                    CancellationToken.None));
        });

        GitCommandResult branch = await RunGitAsync("branch", "--show-current");
        Assert.Multiple(() =>
        {
            Assert.That(branch.Stdout.Trim(), Is.EqualTo("main"));
            Assert.That(
                File.ReadAllText(Path.Combine(Root, "project.bep")),
                Is.EqualTo("current\n"));
        });
    }

    [Test]
    public async Task CreateBranchAsync_at_the_checked_out_commit_is_allowed_while_the_project_is_open()
    {
        // Like git switch -c, a branch that starts where HEAD already is leaves every file as it is.
        await CommitFileAsync("project.bep", "current\n", "current");
        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "unsaved edit\n");
        using var service = CreateService(isWorktreeMutationAllowed: static () => false);

        await service.ExecuteExclusiveAsync(
            transaction => transaction.CreateBranchAsync("open-branch", head, CancellationToken.None),
            CancellationToken.None);

        GitCommandResult branch = await RunGitAsync("branch", "--show-current");
        GitCommandResult branchTip = await RunGitAsync("rev-parse", "refs/heads/open-branch");
        Assert.Multiple(() =>
        {
            Assert.That(branch.Stdout.Trim(), Is.EqualTo("open-branch"));
            Assert.That(branchTip.Stdout.Trim(), Is.EqualTo(head));
            Assert.That(
                File.ReadAllText(Path.Combine(Root, "project.bep")),
                Is.EqualTo("unsaved edit\n"));
        });
    }

    [Test]
    public async Task CreateBranchAsync_accepts_an_abbreviated_checked_out_commit_while_the_project_is_open()
    {
        await CommitFileAsync("project.bep", "current\n", "current");
        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        using var service = CreateService(isWorktreeMutationAllowed: static () => false);

        await service.ExecuteExclusiveAsync(
            transaction => transaction.CreateBranchAsync("open-branch", head[..7], CancellationToken.None),
            CancellationToken.None);

        GitCommandResult branch = await RunGitAsync("branch", "--show-current");
        GitCommandResult branchTip = await RunGitAsync("rev-parse", "refs/heads/open-branch");
        Assert.Multiple(() =>
        {
            Assert.That(branch.Stdout.Trim(), Is.EqualTo("open-branch"));
            Assert.That(branchTip.Stdout.Trim(), Is.EqualTo(head));
        });
    }

    [Test]
    public async Task CreateBranchAsync_rejects_a_start_point_that_names_no_commit()
    {
        await CommitFileAsync("project.bep", "current\n", "current");
        using var service = CreateService();

        ArgumentException? exception = await Assert.ThrowsAsync<ArgumentException>(
            async () => await service.ExecuteExclusiveAsync(
                transaction => transaction.CreateBranchAsync(
                    "missing-start",
                    "0123456789abcdef0123456789abcdef01234567",
                    CancellationToken.None),
                CancellationToken.None));

        GitCommandResult branches = await RunGitAsync("branch", "--list", "missing-start");
        Assert.Multiple(() =>
        {
            Assert.That(exception?.ParamName, Is.EqualTo("startPoint"));
            Assert.That(branches.Stdout, Is.Empty);
        });
    }

    [Test]
    public async Task CreateBranchAsync_while_the_project_is_open_runs_no_checkout_hook()
    {
        // A post-checkout hook may rewrite project files. With the project open that would happen
        // behind the editors, and their next save would overwrite what the hook wrote.
        await CommitFileAsync("project.bep", "current\n", "current");
        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        await WriteHookAsync("post-checkout", "echo hook > hook-ran.txt\n");
        using var service = CreateService(isWorktreeMutationAllowed: static () => false);

        await service.ExecuteExclusiveAsync(
            transaction => transaction.CreateBranchAsync("open-branch", head, CancellationToken.None),
            CancellationToken.None);

        GitCommandResult branch = await RunGitAsync("branch", "--show-current");
        GitCommandResult previous = await RunGitAsync("rev-parse", "--abbrev-ref", "@{-1}");
        Assert.Multiple(() =>
        {
            Assert.That(branch.Stdout.Trim(), Is.EqualTo("open-branch"));
            Assert.That(previous.Stdout.Trim(), Is.EqualTo("main"));
            Assert.That(File.Exists(Path.Combine(Root, "hook-ran.txt")), Is.False);
        });
    }

    [Test]
    public async Task CreateBranchAsync_with_the_project_closed_reports_a_failed_checkout_hook()
    {
        // Hooks run while the project is closed, so a failing post-checkout hook still fails the creation
        // even though HEAD has already moved to the new branch.
        await CommitFileAsync("project.bep", "current\n", "current");
        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        await WriteHookAsync("post-checkout", "exit 1\n");
        using var service = CreateService(isWorktreeMutationAllowed: static () => true);

        await Assert.CatchAsync<GitOperationException>(
            async () => await service.ExecuteExclusiveAsync(
                transaction => transaction.CreateBranchAsync("closed-branch", head, CancellationToken.None),
                CancellationToken.None));

        GitCommandResult branch = await RunGitAsync("branch", "--show-current");
        Assert.That(branch.Stdout.Trim(), Is.EqualTo("closed-branch"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task CreateBranchAsync_removes_the_new_branch_when_HEAD_cannot_move(bool projectOpen)
    {
        await CommitFileAsync("project.bep", "current\n", "current");
        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        string lockRecord = (await RunGitAsync("rev-parse", "--git-path", "HEAD.lock"))
            .Stdout.TrimEnd('\r', '\n');
        string headLock = Path.GetFullPath(
            Path.IsPathFullyQualified(lockRecord) ? lockRecord : Path.Combine(Root, lockRecord));
        using var service = CreateService(isWorktreeMutationAllowed: () => !projectOpen);

        // Another Git process holding HEAD makes the move fail after the branch already exists.
        await File.WriteAllTextAsync(headLock, string.Empty);
        try
        {
            await Assert.CatchAsync<GitOperationException>(
                async () => await service.ExecuteExclusiveAsync(
                    transaction => transaction.CreateBranchAsync("open-branch", head, CancellationToken.None),
                    CancellationToken.None));
        }
        finally
        {
            File.Delete(headLock);
        }

        GitCommandResult leftover = await RunGitAsync("branch", "--list", "open-branch");
        GitCommandResult current = await RunGitAsync("branch", "--show-current");
        // The failed attempt must not take the name, so the retry succeeds.
        await service.ExecuteExclusiveAsync(
            transaction => transaction.CreateBranchAsync("open-branch", head, CancellationToken.None),
            CancellationToken.None);
        GitCommandResult retried = await RunGitAsync("branch", "--show-current");
        Assert.Multiple(() =>
        {
            Assert.That(leftover.Stdout, Is.Empty);
            Assert.That(current.Stdout.Trim(), Is.EqualTo("main"));
            Assert.That(retried.Stdout.Trim(), Is.EqualTo("open-branch"));
        });
    }

    [Test]
    public async Task CreateBranchAsync_reports_the_lock_failure_when_the_switch_creates_no_branch()
    {
        await CommitFileAsync("project.bep", "current\n", "current");
        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        string lockRecord = (await RunGitAsync("rev-parse", "--git-path", "index.lock"))
            .Stdout.TrimEnd('\r', '\n');
        string indexLock = Path.GetFullPath(
            Path.IsPathFullyQualified(lockRecord) ? lockRecord : Path.Combine(Root, lockRecord));
        using var service = CreateService(isWorktreeMutationAllowed: static () => false);

        // Another Git process holding the index makes the switch fail before it creates the branch.
        await File.WriteAllTextAsync(indexLock, string.Empty);
        GitOperationException? failure;
        try
        {
            failure = await Assert.ThrowsAsync<GitOperationException>(
                async () => await service.ExecuteExclusiveAsync(
                    transaction => transaction.CreateBranchAsync("open-branch", head, CancellationToken.None),
                    CancellationToken.None));
        }
        finally
        {
            File.Delete(indexLock);
        }

        GitCommandResult branches = await RunGitAsync("branch", "--list", "open-branch");
        Assert.Multiple(() =>
        {
            // The lock failure itself reaches the caller, so the lock can still be recovered.
            Assert.That(failure?.IsRepositoryLockFailure, Is.True);
            Assert.That(branches.Stdout, Is.Empty);
        });
    }

    [Test]
    public async Task CreateBranchAsync_keeps_a_branch_another_process_created_first()
    {
        await CommitFileAsync("project.bep", "current\n", "current");
        string head = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        // Another Git process creates the same branch after the name check and before the switch.
        var runner = new BeforeHeadMoveRunner(
            CreateRunner(),
            async () => await RunGitAsync("branch", "open-branch", head));
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            Repository,
            watcher: null,
            _ => runner,
            isWorktreeMutationAllowed: static () => false);

        await Assert.CatchAsync<GitOperationException>(
            async () => await service.ExecuteExclusiveAsync(
                transaction => transaction.CreateBranchAsync("open-branch", head, CancellationToken.None),
                CancellationToken.None));

        GitCommandResult branches = await RunGitAsync("branch", "--list", "open-branch");
        GitCommandResult current = await RunGitAsync("branch", "--show-current");
        Assert.Multiple(() =>
        {
            Assert.That(branches.Stdout, Does.Contain("open-branch"));
            Assert.That(current.Stdout.Trim(), Is.EqualTo("main"));
        });
    }

    [Test]
    public async Task CreateBranchAsync_while_the_project_is_open_keeps_Git_consistent_when_HEAD_moves_first()
    {
        await CommitFileAsync("project.bep", "main\n", "main");
        string mainTip = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        await RunGitAsync("switch", "-c", "other");
        await CommitFileAsync("project.bep", "other\n", "other");
        await RunGitAsync("switch", "main");
        // Another Git process checks out a branch after Beutl checked HEAD and before HEAD moves.
        var runner = new BeforeHeadMoveRunner(
            CreateRunner(),
            async () => await RunGitAsync("switch", "other"));
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            Repository,
            watcher: null,
            _ => runner,
            isWorktreeMutationAllowed: static () => false);

        await service.ExecuteExclusiveAsync(
            transaction => transaction.CreateBranchAsync("open-branch", mainTip, CancellationToken.None),
            CancellationToken.None);

        GitCommandResult branch = await RunGitAsync("branch", "--show-current");
        GitCommandResult status = await RunGitAsync("status", "--porcelain");
        Assert.Multiple(() =>
        {
            Assert.That(runner.HeadMoves, Is.EqualTo(1));
            Assert.That(branch.Stdout.Trim(), Is.EqualTo("open-branch"));
            // HEAD, the index and the files describe one commit, not HEAD on main's commit over the
            // index and files of the branch the other process checked out.
            Assert.That(status.Stdout, Is.Empty);
        });
    }

    [Test]
    public void Porcelain_v2_parser_reads_branch_counts_renames_copies_and_conflicts()
    {
        string output = string.Join('\0',
        [
            "# branch.oid abcdef",
            "# branch.head feature/test",
            "# branch.ab +2 -3",
            "1 .M N... 100644 100644 100644 aaaaaaa bbbbbbb project file.bep",
            "2 R. N... 100644 100644 100644 aaaaaaa bbbbbbb R100 renamed.scene",
            "old.scene",
            "2 C. N... 100644 100644 100644 aaaaaaa bbbbbbb C100 copied.scene",
            "source.scene",
            "u UU N... 100644 100644 100644 100644 aaaaaaa bbbbbbb ccccccc conflict.belm",
            "? added.belm",
            "",
        ]);

        WorkspaceStatus status = GitCliVersionControlService.ParseStatus(output);

        Assert.Multiple(() =>
        {
            Assert.That(status.Branch, Is.EqualTo("feature/test"));
            Assert.That(status.Ahead, Is.EqualTo(2));
            Assert.That(status.Behind, Is.EqualTo(3));
            Assert.That(status.HasConflicts, Is.True);
            Assert.That(status.Changes, Has.Count.EqualTo(5));
            Assert.That(status.Changes[0],
                Is.EqualTo(new FileChange("project file.bep", FileChangeStatus.Modified)));
            Assert.That(status.Changes[1],
                Is.EqualTo(new FileChange("renamed.scene", FileChangeStatus.Renamed, "old.scene")));
            Assert.That(status.Changes[2],
                Is.EqualTo(new FileChange("copied.scene", FileChangeStatus.Added)));
            Assert.That(status.Changes[4],
                Is.EqualTo(new FileChange("added.belm", FileChangeStatus.Added)));
        });
    }

    [Test]
    public void Name_status_parser_reports_a_copy_as_an_addition()
    {
        string output = string.Join('\0', ["C100", "source.scene", "copied.scene", ""]);

        IReadOnlyList<FileChange> files = GitCliVersionControlService.ParseCommitFiles(output);

        Assert.That(
            files,
            Is.EqualTo(new[] { new FileChange("copied.scene", FileChangeStatus.Added) }));
    }

    [Test]
    public async Task GetStatusAsync_reports_real_untracked_file()
    {
        await File.WriteAllTextAsync(Path.Combine(Root, "project.bep"), "{}");
        using var service = CreateService();

        WorkspaceStatus status = await service.GetStatusAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(status.Branch, Is.EqualTo("main"));
            Assert.That(status.IsClean, Is.False);
            Assert.That(status.HasConflicts, Is.False);
            Assert.That(status.Changes,
                Does.Contain(new FileChange("project.bep", FileChangeStatus.Added)));
        });
    }

    [Test]
    public async Task GetStatusAsync_reports_files_inside_untracked_directories()
    {
        string mediaPath = Path.Combine(Root, "resources", "nested", "large.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(mediaPath)!);
        await File.WriteAllTextAsync(mediaPath, "media");
        using var service = CreateService();

        WorkspaceStatus status = await service.GetStatusAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(
                status.Changes,
                Does.Contain(new FileChange(
                    "resources/nested/large.mp4",
                    FileChangeStatus.Added)));
            Assert.That(
                status.Changes.Select(change => change.Path),
                Does.Not.Contain("resources/"));
        });
    }

    [Test]
    public async Task GetStatusAsync_detects_real_unmerged_paths()
    {
        await CommitFileAsync("project.bep", "base\n", "base");
        await RunGitAsync("switch", "-c", "alternate");
        await CommitFileAsync("project.bep", "alternate\n", "alternate");
        await RunGitAsync("switch", "main");
        await CommitFileAsync("project.bep", "main\n", "main");

        await Assert.ThrowsAsync<GitOperationException>(
            async () => await RunGitAsync("merge", "alternate"));
        using var service = CreateService();

        WorkspaceStatus status = await service.GetStatusAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(status.HasConflicts, Is.True);
            Assert.That(status.Changes,
                Does.Contain(new FileChange("project.bep", FileChangeStatus.Modified)));
        });
    }

    [Test]
    public async Task CommitAllAsync_rejects_a_conflict_started_after_the_first_status_check()
    {
        await CommitFileAsync("project.bep", "base\n", "base");
        await RunGitAsync("switch", "-c", "alternate");
        await CommitFileAsync("project.bep", "alternate\n", "alternate");
        await RunGitAsync("switch", "main");
        await CommitFileAsync("project.bep", "main\n", "main");

        var runner = new MergeAfterFirstStatusRunner(
            CreateRunner(),
            async () =>
            {
                try
                {
                    await RunGitAsync("merge", "--no-commit", "--no-ff", "alternate");
                }
                catch (GitOperationException)
                {
                }
            });
        using var service = CreateService(runner: runner);

        VersionControlConflictedException exception =
            (await Assert.ThrowsAsync<VersionControlConflictedException>(
                async () => await service.CommitAllAsync(
                    "blocked snapshot",
                    SnapshotKind.Manual,
                    CancellationToken.None)))!;

        Assert.Multiple(() =>
        {
            Assert.That(runner.InterceptionCount, Is.EqualTo(1));
            Assert.That(exception.Guidance, Is.EqualTo(Strings.VersionControl_ConflictGuidance));
