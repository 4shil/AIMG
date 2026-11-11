using Beutl.Editor.VersionControl;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.VersionControl;

[TestFixture]
[Parallelizable(ParallelScope.Self)]
public sealed class NestedRepositoryTests : RealGitTestRepository
{
    [Test]
    public async Task Discovery_finds_the_enclosing_repository_and_builds_a_scoped_pathspec()
    {
        string projectRoot = CreateProjectDirectory();
        string expectedRepoRoot = await GetRepositoryTopLevelAsync();
        string expectedProjectRoot = Path.Combine(expectedRepoRoot, "nested", "project");
        using GitCliVersionControlService service = CreateUnassociatedService();

        RepositoryInfo? discovered = await service.DiscoverRepositoryAsync(
            projectRoot,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(discovered, Is.Not.Null);
            Assert.That(discovered!.RepoRoot, Is.EqualTo(expectedRepoRoot));
            Assert.That(discovered.ProjectRoot, Is.EqualTo(expectedProjectRoot));
            Assert.That(discovered.IsNestedInForeignRepo, Is.True);
            Assert.That(discovered.Pathspec, Is.EqualTo("nested/project"));
        });
    }

    [Test]
    public async Task Discovery_uses_git_paths_for_a_symbolic_linked_project_directory()
    {
        string projectRoot = CreateProjectDirectory();
        string expectedRepoRoot = await GetRepositoryTopLevelAsync();
        string expectedProjectRoot = Path.Combine(expectedRepoRoot, "nested", "project");
        string linkRoot = CreateTemporaryDirectory();
        string linkedProjectRoot = Path.Combine(linkRoot, "linked-project");
        SymbolicLinks.CreateOrIgnore(linkedProjectRoot, projectRoot, directory: true);
        using GitCliVersionControlService service = CreateUnassociatedService();

        RepositoryInfo? discovered = await service.DiscoverRepositoryAsync(
            linkedProjectRoot,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(discovered, Is.Not.Null);
            Assert.That(discovered!.RepoRoot, Is.EqualTo(expectedRepoRoot));
            Assert.That(discovered.ProjectRoot, Is.EqualTo(expectedProjectRoot));
            Assert.That(discovered.IsNestedInForeignRepo, Is.True);
            Assert.That(discovered.Pathspec, Is.EqualTo("nested/project"));
        });
    }

    [Test]
    public async Task Initialize_accepts_a_selection_that_aliases_the_same_repository()
    {
        string projectRoot = CreateProjectDirectory();
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{}\n");
        string linkRoot = CreateTemporaryDirectory();
        string linkedRepositoryRoot = Path.Combine(linkRoot, "linked-repository");
        SymbolicLinks.CreateOrIgnore(linkedRepositoryRoot, Root, directory: true);
        string linkedProjectRoot = Path.Combine(linkedRepositoryRoot, "nested", "project");
        using GitCliVersionControlService service = CreateUnassociatedService();

        await service.InitializeAsync(
            new InitOptions(
                new RepositoryInfo(linkedRepositoryRoot, linkedProjectRoot),
                UseLfsWhenAvailable: false),
            CancellationToken.None);

        string expectedRepoRoot = await GetRepositoryTopLevelAsync();
        Assert.Multiple(() =>
        {
            Assert.That(service.Repository!.RepoRoot, Is.EqualTo(expectedRepoRoot));
            Assert.That(
                service.Repository.ProjectRoot,
                Is.EqualTo(Path.Combine(expectedRepoRoot, "nested", "project")));
            Assert.That(service.Repository.Pathspec, Is.EqualTo("nested/project"));
        });
    }

    [Test]
    public async Task Initialize_accepts_a_selection_with_an_intermediate_symbolic_link_alias()
    {
        string projectRoot = CreateProjectDirectory();
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{}\n");
        string linkedNestedRoot = Path.Combine(Root, "linked-nested");
        SymbolicLinks.CreateOrIgnore(linkedNestedRoot, Path.Combine(Root, "nested"), directory: true);
        string linkedProjectRoot = Path.Combine(linkedNestedRoot, "project");
        var selectedRepository = new RepositoryInfo(Root, linkedProjectRoot);
        using GitCliVersionControlService service = CreateUnassociatedService();

        await service.InitializeAsync(
            new InitOptions(selectedRepository, UseLfsWhenAvailable: false),
            CancellationToken.None);

        string expectedRepoRoot = await GetRepositoryTopLevelAsync();
        Assert.Multiple(() =>
        {
            Assert.That(service.Repository!.RepoRoot, Is.EqualTo(expectedRepoRoot));
            Assert.That(
                service.Repository.ProjectRoot,
                Is.EqualTo(Path.Combine(expectedRepoRoot, "nested", "project")));
            Assert.That(service.Repository.Pathspec, Is.EqualTo("nested/project"));
        });
    }

    [Test]
    public async Task Initialize_requires_consent_and_commits_only_the_nested_project()
    {
        string projectRoot = CreateProjectDirectory();
        string projectFile = Path.Combine(projectRoot, "project.bep");
        string foreignFile = Path.Combine(Root, "foreign.txt");
        await File.WriteAllTextAsync(projectFile, "{}\n");
        await File.WriteAllTextAsync(foreignFile, "foreign\n");
        await RunGitAsync("add", "--", "foreign.txt");
        using GitCliVersionControlService service = CreateUnassociatedService();

        await Assert.ThrowsAsync<EnclosingRepositoryConsentRequiredException>(
            async () => await service.InitializeAsync(
                new InitOptions(
                    new RepositoryInfo(projectRoot, projectRoot),
                    UseLfsWhenAvailable: false),
                CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(Directory.Exists(Path.Combine(projectRoot, ".git")), Is.False);
            Assert.That(File.Exists(Path.Combine(projectRoot, ".gitignore")), Is.False);
        });

        RepositoryInfo selectedRepository = (await service.DiscoverRepositoryAsync(
            projectRoot,
            CancellationToken.None))!;
        await service.InitializeAsync(
            new InitOptions(
                selectedRepository,
                UseLfsWhenAvailable: false),
            CancellationToken.None);

        GitCommandResult committed = await RunGitAsync(
            "show",
            "--format=",
            "--name-only",
            "HEAD");
        GitCommandResult staged = await RunGitAsync("diff", "--cached", "--name-only");
        Assert.Multiple(() =>
        {
            Assert.That(service.Repository, Is.EqualTo(selectedRepository));
            Assert.That(File.ReadAllText(Path.Combine(projectRoot, ".gitignore")),
                Is.EqualTo("**/.beutl/\n*.[tT][mM][pP]\n"));
            Assert.That(committed.Stdout, Does.Contain("nested/project/project.bep"));
            Assert.That(committed.Stdout, Does.Contain("nested/project/.gitignore"));
            Assert.That(committed.Stdout, Does.Not.Contain("foreign.txt"));
            Assert.That(staged.Stdout.Trim(), Is.EqualTo("foreign.txt"));
        });
    }

    [Test]
    public async Task Initialize_stages_with_the_lfs_aware_execution_kind()
    {
        string projectRoot = CreateProjectDirectory();
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{}\n");
        var selectedRepository = new RepositoryInfo(Root, projectRoot);
        var runner = new RecordingGitCliRunner(CreateRunner());
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository: null,
            watcher: null,
            _ => runner);

        await service.InitializeAsync(
            new InitOptions(selectedRepository, UseLfsWhenAvailable: false),
            CancellationToken.None);

        RecordedCommand add = runner.Commands.Single(static command =>
            command.Arguments
                .Select((argument, index) => (argument, index))
                .Any(item => item.argument == "add"
                             && item.index + 1 < command.Arguments.Count
                             && command.Arguments[item.index + 1] == "-A"));
        Assert.That(
            add.Options.ExecutionKind,
            Is.EqualTo(GitCommandExecutionKind.LocalWithLfs));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Initialize_rejects_a_nested_repository_with_only_optional_content(bool useGitFile)
    {
        string projectRoot = CreateProjectDirectory();
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{}\n");
        string nestedRoot = Path.Combine(projectRoot, "embedded");
        if (useGitFile)
        {
            Directory.CreateDirectory(nestedRoot);
            await File.WriteAllTextAsync(
                Path.Combine(nestedRoot, ".git"),
                "gitdir: ../git-metadata\n");
        }
        else
        {
            Directory.CreateDirectory(Path.Combine(nestedRoot, ".git"));
        }

        await File.WriteAllTextAsync(Path.Combine(nestedRoot, "notes.txt"), "optional\n");
        var selectedRepository = new RepositoryInfo(Root, projectRoot);
        using GitCliVersionControlService service = CreateUnassociatedService();

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await service.InitializeAsync(
                new InitOptions(selectedRepository, UseLfsWhenAvailable: false),
                CancellationToken.None));

        Assert.Multiple(() =>
        {
            Assert.That(exception!.Message, Does.Contain("nested Git repository 'embedded'"));
            Assert.That(service.Repository, Is.Null);
            Assert.That(File.Exists(Path.Combine(projectRoot, ".gitignore")), Is.False);
        });
    }

    [Test]
    public async Task Initialize_allows_an_ignored_nested_repository()
    {
        string projectRoot = CreateProjectDirectory();
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{}\n");
        await File.WriteAllTextAsync(Path.Combine(Root, ".gitignore"), "nested/project/tools/\n");
        await RunGitAsync("add", "--", ".gitignore");
        await RunGitAsync("commit", "-m", "ignore project tools");
        Directory.CreateDirectory(Path.Combine(projectRoot, "tools", "lut-library", ".git"));
        var selectedRepository = new RepositoryInfo(Root, projectRoot);
        using GitCliVersionControlService service = CreateUnassociatedService();

        await service.InitializeAsync(
            new InitOptions(selectedRepository, UseLfsWhenAvailable: false),
            CancellationToken.None);

        // Git never stages an ignored repository, so it cannot end up as a gitlink.
        Assert.That(service.Repository, Is.Not.Null);
    }

    [Test]
    public async Task Snapshot_rejects_an_unignored_nested_repository_as_a_gitlink()
    {
        string projectRoot = CreateProjectDirectory();
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "baseline\n");
        await RunGitAsync("add", "--", "nested/project/project.bep");
        await RunGitAsync("commit", "-m", "baseline project");
        string nestedRoot = Path.Combine(projectRoot, "embedded");
        Directory.CreateDirectory(nestedRoot);
        var nestedRepository = new RepositoryInfo(nestedRoot, nestedRoot);
        GitCliRunner runner = CreateRunner();
        await runner.RunAsync(nestedRepository, ["init"], GitCommandOptions.Local, CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(nestedRoot, "notes.txt"), "optional\n");
        await runner.RunAsync(
            nestedRepository,
            ["add", "--", "notes.txt"],
            GitCommandOptions.Local,
            CancellationToken.None);
        await runner.RunAsync(
            nestedRepository,
            ["-c", "user.name=Nested", "-c", "user.email=nested@example.invalid", "commit", "-m", "nested"],
            GitCommandOptions.Local,
            CancellationToken.None);
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            new RepositoryInfo(Root, projectRoot),
            watcher: null,
            _ => CreateRunner());

        InvalidOperationException? exception = await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await service.CommitAllAsync(
                "beutl: snapshot on save",
                SnapshotKind.Save,
                CancellationToken.None));

        Assert.Multiple(() =>
        {
            // Git stages it as a gitlink, and a restore could not bring its content back.
            Assert.That(exception!.Message, Does.Contain("nested Git repository"));
            Assert.That(exception.Message, Does.Contain("embedded"));
        });
    }

    [Test]
    public async Task Initialize_allows_ignored_Beutl_state_files()
    {
        string projectRoot = CreateProjectDirectory();
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{}\n");
        string stateDirectory = Path.Combine(projectRoot, ".beutl");
        Directory.CreateDirectory(stateDirectory);
        string stateFile = Path.Combine(stateDirectory, "recovery.scene");
        await File.WriteAllTextAsync(stateFile, "recovery\n");
        await File.WriteAllTextAsync(Path.Combine(Root, ".gitignore"), "**/.beutl/\n");
        await RunGitAsync("add", "--", ".gitignore");
        await RunGitAsync("commit", "-m", "ignore Beutl state");
        var selectedRepository = new RepositoryInfo(Root, projectRoot);
        using GitCliVersionControlService service = CreateUnassociatedService();

        await service.InitializeAsync(
            new InitOptions(selectedRepository, UseLfsWhenAvailable: false),
            CancellationToken.None);

        GitCommandResult committed = await RunGitAsync(
            "show",
            "--format=",
            "--name-only",
            "HEAD");
        Assert.Multiple(() =>
        {
            Assert.That(service.Repository, Is.Not.Null);
            Assert.That(
                FilePathComparison.AreSameCanonicalPath(
                    service.Repository!.ProjectRoot,
                    selectedRepository.ProjectRoot),
                Is.True);
            Assert.That(service.Repository.Pathspec, Is.EqualTo(selectedRepository.Pathspec));
            Assert.That(File.Exists(stateFile), Is.True);
            Assert.That(committed.Stdout, Does.Not.Contain(".beutl"));
        });
    }

    [Test]
    public async Task Snapshot_keeps_the_associated_outer_repository_after_an_inner_repository_is_created()
    {
        string projectRoot = Path.Combine(Root, "project");
        Directory.CreateDirectory(projectRoot);
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{}\n");
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "baseline project");
        await File.WriteAllTextAsync(Path.Combine(Root, ".gitignore"), "/project/\n");
        await RunGitAsync("add", "--", ".gitignore");
        await RunGitAsync("commit", "-m", "ignore outer project directory");
        var repository = new RepositoryInfo(Root, projectRoot);
        var notices = new List<VersionControlPolicyNotice>();
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository,
            watcher: null,
            _ => CreateRunner(),
            policyNoticeSink: (notice, _) =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            });

        var innerRepository = new RepositoryInfo(projectRoot, projectRoot);
        await CreateRunner().RunAsync(
            innerRepository,
            ["init", "-b", "main"],
            GitCommandOptions.Local,
            CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".gitattributes"), "data\n");

        CommitResult result = await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);

        GitCommandResult staged = await RunGitAsync(
            "diff",
            "--cached",
            "--name-only",
            "--",
            repository.Pathspec);
        // The outer repository ignores the whole project, which only it can report: the inner
        // repository has no ignore rules, and a snapshot there would have recorded the file.
        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.NoChanges>());
            Assert.That(staged.Stdout, Is.Empty);
            Assert.That(
                notices.OfType<VersionControlPolicyNotice.IgnoredProjectFiles>().Single().Paths,
                Is.Not.Empty);
        });
    }

    [Test]
    public async Task Snapshot_does_not_treat_glob_characters_in_the_project_prefix_as_pathspec_magic()
    {
        string projectRoot = Path.Combine(Root, "nested", "project[1]");
        string lookalikeRoot = Path.Combine(Root, "nested", "project1");
        Directory.CreateDirectory(projectRoot);
        Directory.CreateDirectory(lookalikeRoot);
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{}\n");
        await RunGitAsync("add", "--", "nested/project[1]/project.bep");
        await RunGitAsync("commit", "-m", "baseline project");
        await File.WriteAllTextAsync(Path.Combine(Root, ".gitignore"), ".gitattributes\n");
        await RunGitAsync("add", "--", ".gitignore");
        await RunGitAsync("commit", "-m", "ignore attribute files");
        await File.WriteAllTextAsync(
            Path.Combine(lookalikeRoot, ".gitattributes"),
            "ignored outside project\n");
        var repository = new RepositoryInfo(Root, projectRoot);
        var notices = new List<VersionControlPolicyNotice>();
        GitCliVersionControlService Open() => new(
            CreateInstalledLocator(),
            repository,
            watcher: null,
            _ => CreateRunner(),
            policyNoticeSink: (notice, _) =>
            {
                notices.Add(notice);
                return Task.CompletedTask;
            });
        using GitCliVersionControlService service = Open();

        // The ignored file in project1 must not be read as one inside project[1].
        CommitResult result = await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);
        int noticesBeforeProjectFile = notices.Count;

        await File.WriteAllTextAsync(
            Path.Combine(projectRoot, ".gitattributes"),
            "ignored project data\n");
        // An empty listing is repeated only at the next open.
        using GitCliVersionControlService reopened = Open();
        await reopened.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.TypeOf<CommitResult.NoChanges>());
            Assert.That(noticesBeforeProjectFile, Is.Zero);
            Assert.That(
                notices.OfType<VersionControlPolicyNotice.IgnoredProjectFiles>().Single().Paths,
                Is.EqualTo(new[] { ".gitattributes" }));
        });
    }

    [Test]
    public async Task Snapshot_allows_a_repository_cloned_into_an_ignored_folder_of_a_bracketed_project()
    {
        // Git prunes its ignored-file walk only up to a pathspec's first glob character, so the
        // escaped brackets in this project name let it reach the cloned repository.
        string projectRoot = Path.Combine(Root, "nested", "project[1]");
        Directory.CreateDirectory(projectRoot);
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{}\n");
        await File.WriteAllTextAsync(Path.Combine(projectRoot, ".gitignore"), "/tools/\n");
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "baseline project");
        string toolRepository = Path.Combine(projectRoot, "tools", "lut-library");
        Directory.CreateDirectory(toolRepository);
        await CreateRunner().RunAsync(
            new RepositoryInfo(toolRepository, toolRepository),
            ["init"],
            GitCommandOptions.Local,
            CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(toolRepository, "grade.cube"), "LUT\n");
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{\"edited\":true}\n");
        var runner = CreateRunner();
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            new RepositoryInfo(Root, projectRoot),
            watcher: null,
            _ => runner);

        CommitResult result = await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);

        Assert.That(result, Is.TypeOf<CommitResult.Committed>());
    }

    [Test]
    public async Task Status_scopes_changes_but_reports_conflicts_from_the_enclosing_repository()
    {
        string projectRoot = CreateProjectDirectory();
        string projectFile = Path.Combine(projectRoot, "project.bep");
        string siblingFile = Path.Combine(Root, "sibling.scene");
        await File.WriteAllTextAsync(projectFile, "baseline project\n");
        await File.WriteAllTextAsync(siblingFile, "baseline sibling\n");
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "baseline");
        await RunGitAsync("switch", "-c", "alternate");
        await File.WriteAllTextAsync(siblingFile, "alternate sibling\n");
        await RunGitAsync("add", "--", "sibling.scene");
        await RunGitAsync("commit", "-m", "alternate sibling");
        await RunGitAsync("switch", "main");
        await File.WriteAllTextAsync(siblingFile, "main sibling\n");
        await RunGitAsync("add", "--", "sibling.scene");
        await RunGitAsync("commit", "-m", "main sibling");
        await Assert.ThrowsAsync<GitOperationException>(
            async () => await RunGitAsync("merge", "alternate"));
        await File.WriteAllTextAsync(projectFile, "changed project\n");
        string ignorePath = Path.Combine(projectRoot, ".gitignore");
        await File.WriteAllTextAsync(ignorePath, "nested custom ignore\n");
        var repository = new RepositoryInfo(Root, projectRoot);
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository,
            watcher: null,
            _ => CreateRunner());

        WorkspaceStatus status = await service.GetStatusAsync(CancellationToken.None);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(status.HasConflicts, Is.True);
            Assert.That(
                status.Changes,
                Does.Contain(new FileChange(
                    "nested/project/project.bep",
                    FileChangeStatus.Modified)));
            Assert.That(
                status.Changes.Select(static change => change.Path),
                Does.Not.Contain("sibling.scene"));
            await Assert.ThrowsAsync<VersionControlConflictedException>(
                async () => await service.CommitAllAsync(
                    "beutl: snapshot on save",
                    SnapshotKind.Save,
                    CancellationToken.None));
            await Assert.ThrowsAsync<VersionControlConflictedException>(
                async () => await service.EnsureRepositoryHygieneAsync(
                    CancellationToken.None));
        });

        GitCommandResult stagedProject = await RunGitAsync(
            "diff",
            "--cached",
            "--name-only",
            "--",
            "nested/project");
        Assert.Multiple(() =>
        {
            Assert.That(stagedProject.Stdout, Is.Empty);
            Assert.That(File.ReadAllText(ignorePath), Is.EqualTo("nested custom ignore\n"));
            Assert.That(File.Exists(Path.Combine(projectRoot, ".gitattributes")), Is.False);
        });
    }

    [Test]
    public async Task Commit_and_restore_never_stage_restore_or_clean_sibling_files()
    {
        string projectRoot = CreateProjectDirectory();
        string projectFile = Path.Combine(projectRoot, "project.bep");
        string laterElement = Path.Combine(projectRoot, "later.belm");
        string trackedSibling = Path.Combine(Root, "sibling.scene");
        string untrackedSibling = Path.Combine(Root, "sibling-clean-candidate.txt");

        await File.WriteAllTextAsync(
            Path.Combine(projectRoot, ".gitignore"),
            "**/.beutl/\n*.tmp\n");
        await File.WriteAllTextAsync(projectFile, "target\n");
        await File.WriteAllTextAsync(trackedSibling, "sibling target\n");
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "target");
        string targetSha = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();

        await File.WriteAllTextAsync(projectFile, "later\n");
        await File.WriteAllTextAsync(laterElement, "later element\n");
        await File.WriteAllTextAsync(trackedSibling, "sibling later\n");
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "later");
        await File.WriteAllTextAsync(untrackedSibling, "must survive git clean\n");

        var repository = new RepositoryInfo(Root, projectRoot);
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository,
            watcher: null,
            _ => CreateRunner());

        await File.WriteAllTextAsync(projectFile, "snapshot change\n");
        await File.WriteAllTextAsync(trackedSibling, "foreign worktree change\n");
        CommitResult snapshot = await service.CommitAllAsync(
            "beutl: snapshot on save",
            SnapshotKind.Save,
            CancellationToken.None);
        GitCommandResult snapshotFiles = await RunGitAsync(
            "show",
            "--format=",
            "--name-only",
            "HEAD");

        string stagedSibling = Path.Combine(Root, "staged-sibling.txt");
        await File.WriteAllTextAsync(stagedSibling, "staged outside the project\n");
        await RunGitAsync("add", "--", "staged-sibling.txt");
        bool targetHasProject = await service.ExecuteExclusiveAsync(
            transaction => transaction.RevisionContainsProjectFileAsync(
                targetSha,
                projectFile,
                CancellationToken.None),
            CancellationToken.None);
        await service.ExecuteExclusiveAsync(
            transaction => transaction.RestoreProjectTreeAsync(
                targetSha,
                "beutl: restore target",
                SnapshotKind.Restore,
                CancellationToken.None),
            CancellationToken.None);
        GitCommandResult restoreFiles = await RunGitAsync(
            "show",
            "--format=",
            "--name-only",
            "HEAD");
        GitCommandResult staged = await RunGitAsync("diff", "--cached", "--name-only");

        Assert.Multiple(() =>
        {
            // A nested project's file sits below the repository root in every commit.
            Assert.That(targetHasProject, Is.True);
            Assert.That(restoreFiles.Stdout, Does.Contain("nested/project/project.bep"));
            Assert.That(restoreFiles.Stdout, Does.Not.Contain("staged-sibling.txt"));
            Assert.That(staged.Stdout.Trim(), Is.EqualTo("staged-sibling.txt"));
            Assert.That(snapshot, Is.TypeOf<CommitResult.Committed>());
            Assert.That(snapshotFiles.Stdout, Does.Contain("nested/project/project.bep"));
            Assert.That(snapshotFiles.Stdout, Does.Not.Contain("sibling.scene"));
            Assert.That(File.ReadAllText(projectFile), Is.EqualTo("target\n"));
            Assert.That(File.Exists(laterElement), Is.False);
            Assert.That(File.ReadAllText(trackedSibling), Is.EqualTo("foreign worktree change\n"));
            Assert.That(
                File.ReadAllText(untrackedSibling),
                Is.EqualTo("must survive git clean\n"));
        });
    }

    [Test]
    public async Task Branch_push_and_pull_apply_to_the_whole_enclosing_repository()
    {
        string projectRoot = CreateProjectDirectory();
        await File.WriteAllTextAsync(Path.Combine(projectRoot, "project.bep"), "{}\n");
        await File.WriteAllTextAsync(Path.Combine(Root, "foreign.txt"), "foreign\n");
        await RunGitAsync("add", "-A");
        await RunGitAsync("commit", "-m", "whole repository baseline");

        var repository = new RepositoryInfo(Root, projectRoot);
        using var service = new GitCliVersionControlService(
            CreateInstalledLocator(),
            repository,
            watcher: null,
            _ => CreateRunner());
        string branchStart = (await RunGitAsync("rev-parse", "HEAD")).Stdout.Trim();
        await service.ExecuteExclusiveAsync(
            transaction => transaction.CreateBranchAsync("whole-repository", branchStart, CancellationToken.None),
            CancellationToken.None);
        GitCommandResult branchFiles = await RunGitAsync(
