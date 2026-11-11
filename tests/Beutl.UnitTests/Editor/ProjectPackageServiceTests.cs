using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json.Nodes;
using Beutl.Editor;
using Beutl.Graphics;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Models;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.UnitTests.TestInfrastructure;
using NuGet.Versioning;

namespace Beutl.UnitTests.Editor;

public class ProjectPackageServiceTests
{
    private string _testDir = null!;
    private string _projectDir = null!;
    private string _exportDir = null!;
    private string _importDir = null!;

    [SetUp]
    public void Setup()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"beutl_pkg_test_{Guid.NewGuid():N}");
        _projectDir = Path.Combine(_testDir, "project");
        _exportDir = Path.Combine(_testDir, "export");
        _importDir = Path.Combine(_testDir, "import");

        Directory.CreateDirectory(_projectDir);
        Directory.CreateDirectory(_exportDir);
        Directory.CreateDirectory(_importDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_testDir))
        {
            try
            {
                Directory.Delete(_testDir, recursive: true);
            }
            catch
            {
            }
        }
    }

    #region ExportAsync Tests

    [Test]
    public async Task ExportAsync_WithNullProject_ThrowsArgumentNullException()
    {
        var service = ProjectPackageService.Current;
        string outputPath = Path.Combine(_exportDir, "test.zip");

        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await service.ExportAsync(null!, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), outputPath));
    }

    [Test]
    public async Task ExportAsync_WithNullOutputPath_ThrowsArgumentNullException()
    {
        var service = ProjectPackageService.Current;
        var project = new Project();

        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await service.ExportAsync(project, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), null!));
    }

    [Test]
    public async Task ExportAsync_WithUnsavedProject_ThrowsInvalidOperationException()
    {
        var service = ProjectPackageService.Current;
        var project = new Project(); // Uri is null
        string outputPath = Path.Combine(_exportDir, "test.zip");

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await service.ExportAsync(project, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), outputPath));
    }

    [Test]
    public async Task ExportAsync_WithValidProject_ExportsSuccessfully()
    {
        var service = ProjectPackageService.Current;
        Project project = CreateAndSaveTestProject();
        string outputPath = Path.Combine(_exportDir, "test.zip");

        ExportResult result = await service.ExportAsync(project, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), outputPath);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True);
            Assert.That(result.FailedResources, Is.Empty);
            Assert.That(File.Exists(outputPath), Is.True);
        });
    }

    // A page whose clips are elements is remembered by its path, which the package must give as its own.
    [TestCase(false)]
    [TestCase(true)]
    public async Task ExportAsync_KeepsWhatTheSceneRemembersOfAPageUnderThePackagedPath(bool pageOutsideProject)
    {
        string pageDirectory = pageOutsideProject ? Path.Combine(_testDir, "elsewhere") : _projectDir;
        Directory.CreateDirectory(pageDirectory);
        string page = Path.Combine(pageDirectory, "film.html");
        File.WriteAllText(page, "<!doctype html><html><body></body></html>");
        Project project = CreateAndSaveTestProjectWithItems();
        Scene scene = project.Items.OfType<Scene>().Single();
        var element = new Element { Uri = new Uri(Path.Combine(_projectDir, "page.belm")), Length = { Value = MediaTime.FromSeconds(1) } };
        element.AddObject(new HtmlClip { Source = { Value = HtmlSource.Open(page) }, ClipId = { Value = string.Empty } });
        scene.Children.Add(element);
        scene.SourceParts.Set(page, [string.Empty, "deleted"]);
        scene.SourceParts.Remember(page, new JsonObject { ["PageLength"] = 1 });
        // What no element of the scene is tied to any longer, which names a folder of this machine.
        scene.SourceParts.Set(Path.Combine(_testDir, "gone", "old.html"), [string.Empty]);
        scene.SourceParts.Remember(Path.Combine(_testDir, "gone", "old.html"), new JsonObject { ["PageLength"] = 2 });
        CoreSerializer.StoreToUri(project, project.Uri!);
        string package = Path.Combine(_exportDir, "test.zip");

        ExportResult result = await ProjectPackageService.Current.ExportAsync(project, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), package);

        ZipFile.ExtractToDirectory(package, _importDir);
        Project opened = CoreSerializer.RestoreFromUri<Project>(new Uri(Path.Combine(_importDir, "test_with_items.bep")));
        Scene openedScene = opened.Items.OfType<Scene>().Single();
        string openedPage = openedScene.Children.Single().Objects.OfType<HtmlClip>().Single().Source.Value!.Uri.LocalPath;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Success, Is.True);
            Assert.That(openedPage, Does.StartWith(_importDir));
            Assert.That(openedScene.SourceParts.Paths, Is.EqualTo(new[] { openedPage }));
            Assert.That(openedScene.SourceParts.Contains(openedPage, "deleted"), Is.True);
            Assert.That(openedScene.SourceParts.ReadingOf(openedPage)?.ToJsonString(), Is.EqualTo("""{"PageLength":1}"""));
            Assert.That(File.ReadAllText(openedScene.Uri!.LocalPath), Does.Not.Contain("old.html"));
        }
    }

    [Test]
    public async Task ExportAsync_WithCancellation_ThrowsOperationCanceledException()
    {
        var service = ProjectPackageService.Current;
        Project project = CreateAndSaveTestProject();
        string outputPath = Path.Combine(_exportDir, "test.zip");

        using CancellationTokenSource cts = new();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await service.ExportAsync(project, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), outputPath, cancellationToken: cts.Token));
    }

    [Test]
    public async Task ExportAsync_ExcludesBeutlDirectory()
    {
        var service = ProjectPackageService.Current;
        Project project = CreateAndSaveTestProject();
        string outputPath = Path.Combine(_exportDir, "test.zip");

        string beutlDir = Path.Combine(_projectDir, ".beutl");
        Directory.CreateDirectory(beutlDir);
        File.WriteAllText(Path.Combine(beutlDir, "state.json"), "{}");

        ExportResult result = await service.ExportAsync(project, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), outputPath);

        Assert.That(result.Success, Is.True);
        using var archive = ZipFile.OpenRead(outputPath);
        Assert.That(archive.Entries.Select(entry => entry.FullName), Has.None.StartsWith(".beutl/"));
    }

    [Test]
    public async Task ExportAsync_WithFileAndFontFailures_SurfacesBothInResult()
    {
        // Arrange: the stub returns canned failures from both file and font relocation
        // so we can verify ExportAsync concatenates them into ExportResult.FailedResources.
        var stub = new StubRelocationService(
            new RelocationResult(2, ["missing/file_a.png", "missing/file_b.png"]),
            new RelocationResult(1, ["MissingFamily1", "MissingFamily2"]));
        var service = new ProjectPackageService(stub);
        Project project = CreateAndSaveTestProject();
        string outputPath = Path.Combine(_exportDir, "partial_failure.zip");

        ExportResult result = await service.ExportAsync(project, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), outputPath);

        // Assert: the ZIP was still written (partial success), and FailedResources
        // contains file failures first, then font failures, preserving order.
        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True);
            Assert.That(File.Exists(outputPath), Is.True);
            Assert.That(result.FailedResources, Is.EqualTo(new[]
            {
                "missing/file_a.png",
                "missing/file_b.png",
                "MissingFamily1",
                "MissingFamily2",
            }));
        });
    }

    [Test]
    public async Task ExportAsync_WithOnlyFileFailures_SurfacesFileFailures()
    {
        var stub = new StubRelocationService(
            new RelocationResult(0, ["missing/only_file.png"]),
            new RelocationResult(0, []));
        var service = new ProjectPackageService(stub);
        Project project = CreateAndSaveTestProject();
        string outputPath = Path.Combine(_exportDir, "file_only.zip");

        ExportResult result = await service.ExportAsync(project, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), outputPath);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True);
            Assert.That(result.FailedResources, Is.EqualTo(new[] { "missing/only_file.png" }));
        });
    }

    [Test]
    public async Task ExportAsync_WithOnlyFontFailures_SurfacesFontFailures()
    {
        var stub = new StubRelocationService(
            new RelocationResult(0, []),
            new RelocationResult(0, ["MissingFontFamily"]));
        var service = new ProjectPackageService(stub);
        Project project = CreateAndSaveTestProject();
        string outputPath = Path.Combine(_exportDir, "font_only.zip");

        ExportResult result = await service.ExportAsync(project, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), outputPath);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.True);
            Assert.That(result.FailedResources, Is.EqualTo(new[] { "MissingFontFamily" }));
        });
    }

    [Test]
    public async Task ExportAsync_WhenZipCreationFails_PreservesAlreadyCollectedFailures()
    {
        // Failures collected before the ZIP step fails must still be reported.
        var stub = new StubRelocationService(
            new RelocationResult(0, ["pre_abort_file.png"]),
            new RelocationResult(0, ["pre_abort_font"]));
        var service = new ProjectPackageService(stub);
        Project project = CreateAndSaveTestProject();
        string invalidOutputPath = Path.Combine(_exportDir, "invalid_output_dir");
        Directory.CreateDirectory(invalidOutputPath);

        ExportResult result = await service.ExportAsync(project, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), invalidOutputPath);

        Assert.Multiple(() =>
        {
            Assert.That(result.Success, Is.False);
            Assert.That(result.FailedResources, Is.EqualTo(new[] { "pre_abort_file.png", "pre_abort_font" }));
        });
    }

    #endregion

    #region ImportAsync Tests

    [Test]
    public async Task ImportAsync_WithNullPackagePath_ThrowsArgumentNullException()
    {
        var service = ProjectPackageService.Current;

        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await service.ImportAsync(null!, _importDir));
    }

    [Test]
    public async Task ImportAsync_WithNullDestinationDirectory_ThrowsArgumentNullException()
    {
        var service = ProjectPackageService.Current;
        string packagePath = Path.Combine(_exportDir, "test.zip");

        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await service.ImportAsync(packagePath, null!));
    }

    [Test]
    public async Task ImportAsync_WithNonExistentPackage_ThrowsFileNotFoundException()
    {
        var service = ProjectPackageService.Current;
        string packagePath = Path.Combine(_exportDir, "nonexistent.zip");

        await Assert.ThrowsAsync<FileNotFoundException>(async () =>
            await service.ImportAsync(packagePath, _importDir));
    }

    [Test]
    public async Task ImportAsync_WithValidPackage_ImportsSuccessfully()
    {
        var service = ProjectPackageService.Current;
        Project originalProject = CreateAndSaveTestProject();
        string packagePath = Path.Combine(_exportDir, "test.zip");
        await service.ExportAsync(originalProject, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), packagePath);

        Project? importedProject = await service.ImportAsync(packagePath, _importDir);

        Assert.That(importedProject, Is.Not.Null);
    }

    [Test]
    public async Task ImportAsync_WithCancellation_ThrowsOperationCanceledException()
    {
        var service = ProjectPackageService.Current;
        Project originalProject = CreateAndSaveTestProject();
        string packagePath = Path.Combine(_exportDir, "test.zip");
        await service.ExportAsync(originalProject, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), packagePath);

        using CancellationTokenSource cts = new();
        cts.Cancel();

        var ex = await Assert.CatchAsync<Exception>(async () =>
            await service.ImportAsync(packagePath, _importDir, cancellationToken: cts.Token));
        Assert.That(ex, Is.InstanceOf<OperationCanceledException>());
    }

    [TestCase(1, "test_1")]
    [TestCase(3, "test_3")]
    public async Task ImportAsync_WhenDestinationExists_CreatesUniqueDirectory(int existingDirectories, string expected)
    {
        var service = ProjectPackageService.Current;
        Project originalProject = CreateAndSaveTestProject();
        string packagePath = Path.Combine(_exportDir, "test.zip");
        await service.ExportAsync(originalProject, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), packagePath);

        for (int i = 0; i < existingDirectories; i++)
            Directory.CreateDirectory(Path.Combine(_importDir, i == 0 ? "test" : $"test_{i}"));

        Project? importedProject = await service.ImportAsync(packagePath, _importDir);

        Assert.That(importedProject, Is.Not.Null);
        Assert.That(Path.GetFileName(Path.GetDirectoryName(importedProject!.Uri!.LocalPath)), Is.EqualTo(expected));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ImportAsync_WithProjectNeedingNewerVersion_ThrowsAndImportsNothing(bool elementNeedsIt)
    {
        // Arrange: the project file, or an element file its scene reads in parallel, needs a newer Beutl
        string packageDir = Path.Combine(_testDir, "newer");
        var project = new Project { Uri = new Uri(Path.Combine(packageDir, "newer.bep")) };
        var scene = new Scene { Uri = new Uri(Path.Combine(packageDir, "scene", "scene.scene")) };
        var element = new Element { Uri = new Uri(Path.Combine(packageDir, "scene", "element.belm")) };
        scene.AddChild(element, ElementOverlapHandling.Auto, true);
        project.Items.Add(scene);
        CoreSerializer.StoreToUri(project, project.Uri);
        string newerFile = elementNeedsIt ? element.Uri.LocalPath : project.Uri.LocalPath;
        string required = $"{NuGetVersion.Parse(BeutlApplication.Version).Major + 1}.0.0";
        JsonObject json = JsonNode.Parse(File.ReadAllText(newerFile))!.AsObject();
        json["minAppVersion"] = required;
        json.JsonSave(newerFile);
        string packagePath = Path.Combine(_exportDir, "newer.zip");
        ZipFile.CreateFromDirectory(packageDir, packagePath);

        UnsupportedFileVersionException? refused = await Assert.ThrowsAsync<UnsupportedFileVersionException>(
            async () => await ProjectPackageService.Current.ImportAsync(packagePath, _importDir));

        Assert.Multiple(() =>
        {
            Assert.That(refused!.RequiredVersion, Is.EqualTo(required));
            Assert.That(Path.GetFileName(refused.Uri.LocalPath), Is.EqualTo(Path.GetFileName(newerFile)));
            Assert.That(Directory.EnumerateFileSystemEntries(_importDir), Is.Empty);
        });
    }

    #endregion

    #region CopyDirectoryAsync Edge Cases

    [Test]
    public async Task ExportAsync_WithEmptySubDirectories_ExportsSuccessfully()
    {
        var service = ProjectPackageService.Current;
        Project project = CreateAndSaveTestProject();
        string outputPath = Path.Combine(_exportDir, "test.zip");

        Directory.CreateDirectory(Path.Combine(_projectDir, "empty_dir"));

        ExportResult result = await service.ExportAsync(project, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), outputPath);

        Assert.That(result.Success, Is.True);
    }

    [Test]
    public async Task ImportAsync_WithPackageWithoutProjectFile_CleansUpExtractedDirectory()
    {
        var service = ProjectPackageService.Current;

        string tempDir = Path.Combine(_testDir, "noprojectcleanup");
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "dummy.txt"), "content");
        string packagePath = Path.Combine(_exportDir, "noprojectcleanup.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(tempDir, packagePath);

        Project? importedProject = await service.ImportAsync(packagePath, _importDir);

        Assert.That(importedProject, Is.Null);
        Assert.That(Directory.GetDirectories(_importDir, ".beutl-import-*"), Is.Empty);
    }

    [Test]
    public async Task ImportAsync_WithInvalidProjectFile_CleansUpExtractedDirectory()
    {
        var service = ProjectPackageService.Current;

        string tempDir = Path.Combine(_testDir, "invalidbep");
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "test.bep"), "this is not valid bep content");
        string packagePath = Path.Combine(_exportDir, "invalidbep.zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(tempDir, packagePath);

        Project? importedProject = await service.ImportAsync(packagePath, _importDir);

        // Assert - should return null because RestoreFromUri fails
        Assert.That(importedProject, Is.Null);
        Assert.That(Directory.GetDirectories(_importDir, ".beutl-import-*"), Is.Empty);
    }

    #endregion

    #region Error Handling

    [Test]
    public async Task ImportAsync_WhenPackageIsCorrupt_ReturnsNull()
    {
        var service = ProjectPackageService.Current;

        string corruptPackagePath = Path.Combine(_exportDir, "corrupt.zip");
        File.WriteAllText(corruptPackagePath, "This is not a valid ZIP file");

        Project? result = await service.ImportAsync(corruptPackagePath, _importDir);

        // Assert - should return null because the import failed
        Assert.That(result, Is.Null);
    }

    #endregion

    [Test]
    public async Task ExportAsync_CancelledBeforeZipCreation_PreservesTheExistingPackage()
    {
        Project project = CreateAndSaveTestProject();
        string output = Path.Combine(_exportDir, "previous.beutlpkg");
        File.WriteAllText(output, "previous complete package");
        using var cancellation = new CancellationTokenSource();
        var progress = new InlineProgress(value =>
        {
            if (value.Progress == 0.9) cancellation.Cancel();
        });

        await Assert.CatchAsync<OperationCanceledException>(async () =>
            await ProjectPackageService.Current.ExportAsync(project, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), output, progress, cancellation.Token));

        Assert.That(File.ReadAllText(output), Is.EqualTo("previous complete package"));
        Assert.That(Directory.GetDirectories(_exportDir), Is.Empty);
    }

    [Test]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ExportAsync_ExcludesGitDirectoriesAndWorktreePointers(bool worktree)
    {
        Project project = CreateAndSaveTestProject();
        string git = Path.Combine(_projectDir, ".git");
        if (worktree)
            File.WriteAllText(git, "gitdir: /private/original/repository/.git/worktrees/project");
        else
        {
            Directory.CreateDirectory(Path.Combine(git, "objects"));
            File.WriteAllText(Path.Combine(git, "objects", "removed-content"), "private deleted content");
        }
        string nested = Directory.CreateDirectory(Path.Combine(_projectDir, "nested")).FullName;
        File.WriteAllText(Path.Combine(nested, ".git"), "gitdir: /private/submodule");
        File.WriteAllText(Path.Combine(nested, "asset.txt"), "shared asset");
        File.WriteAllText(Path.Combine(_projectDir, ".gitignore"), ".beutl/");
        string output = Path.Combine(_exportDir, "shared.beutlpkg");

        ExportResult result = await ProjectPackageService.Current.ExportAsync(project, TestFonts.Manager, new Beutl.Media.Decoding.DecoderRegistry(new()), output);

        Assert.That(result.Success, Is.True);
        using var archive = ZipFile.OpenRead(output);
        string[] entries = archive.Entries.Select(entry => entry.FullName).ToArray();
        Assert.That(entries.Any(path => path.Split('/').Any(part => part.Equals(".git", StringComparison.OrdinalIgnoreCase))), Is.False);
        Assert.That(entries, Does.Contain(".gitignore").And.Contain("nested/asset.txt"));
        Assert.That(worktree ? File.Exists(git) : Directory.Exists(git), Is.True, "Export must not alter the source repository.");
    }

    [Test]
    [TestCase(".git", false)]
    [TestCase(".git", true)]
    [TestCase(".GIT", false)]
    [TestCase(".GIT", true)]
    public async Task ImportAsync_RemovesGitMetadataBeforePublishing(string gitName, bool worktree)
    {
        CreateAndSaveTestProject();
        string git = Path.Combine(_projectDir, gitName);
        if (worktree)
            File.WriteAllText(git, "gitdir: /untrusted/repository");
        else
        {
            Directory.CreateDirectory(git);
            File.WriteAllText(Path.Combine(git, "config"), "[core]\nfsmonitor = untrusted-command\n");
        }
        string nested = Directory.CreateDirectory(Path.Combine(_projectDir, "assets")).FullName;
        File.WriteAllText(Path.Combine(nested, ".git"), "gitdir: /untrusted/submodule");
        File.WriteAllText(Path.Combine(nested, "keep.txt"), "shared asset");
        File.WriteAllText(Path.Combine(_projectDir, ".gitignore"), "*.tmp");
        File.WriteAllText(Path.Combine(_projectDir, ".gitattributes"), "*.scene text");
        string package = Path.Combine(_exportDir, "legacy.beutlpkg");
        ZipFile.CreateFromDirectory(_projectDir, package);

        Project? imported = await ProjectPackageService.Current.ImportAsync(package, _importDir);

        Assert.That(imported, Is.Not.Null);
        string root = Path.GetDirectoryName(imported!.Uri!.LocalPath)!;
        Assert.Multiple(() =>
        {
            Assert.That(Directory.GetFileSystemEntries(root, "*", SearchOption.AllDirectories)
                .Any(path => Path.GetFileName(path).Equals(".git", StringComparison.OrdinalIgnoreCase)), Is.False);
            Assert.That(File.ReadAllText(Path.Combine(root, "assets", "keep.txt")), Is.EqualTo("shared asset"));
            Assert.That(File.Exists(Path.Combine(root, ".gitignore")), Is.True);
            Assert.That(File.Exists(Path.Combine(root, ".gitattributes")), Is.True);
            Assert.That(worktree ? File.Exists(git) : Directory.Exists(git), Is.True);
            Assert.That(Directory.GetDirectories(_importDir, ".beutl-import-*"), Is.Empty);
        });
    }

    [Test]
    [TestCase(false)]
    [TestCase(true)]
    public async Task ImportAsync_ConcurrentImportsPreserveBothSuccessfulDestinations(bool secondFails)
    {
        CreateAndSaveTestProject();
        string package = Path.Combine(_exportDir, "shared.beutlpkg");
        ZipFile.CreateFromDirectory(_projectDir, package);
        string secondPackage = package;
        if (secondFails)
        {
            string other = Directory.CreateDirectory(Path.Combine(_exportDir, "other")).FullName;
            secondPackage = Path.Combine(other, "shared.beutlpkg");
            using var archive = ZipFile.Open(secondPackage, ZipArchiveMode.Create);
            using var writer = new StreamWriter(archive.CreateEntry("test.bep").Open());
            writer.Write("invalid project");
        }

        using var arrived = new CountdownEvent(2);
        using var releaseFirst = new ManualResetEventSlim();
        using var releaseSecond = new ManualResetEventSlim();
        InlineProgress Gate(ManualResetEventSlim release) => new(value =>
        {
            if (value.Progress != 0.3) return;
            arrived.Signal();
            if (!release.Wait(TimeSpan.FromSeconds(20))) throw new TimeoutException();
        });
        Task<Project?> firstTask = Task.Run(() => ProjectPackageService.Current.ImportAsync(package, _importDir, Gate(releaseFirst)));
        Task<Project?> secondTask = Task.Run(() => ProjectPackageService.Current.ImportAsync(secondPackage, _importDir, Gate(releaseSecond)));
        try
        {
            Assert.That(arrived.Wait(TimeSpan.FromSeconds(10)), Is.True);
            releaseFirst.Set();
            Project? first = await firstTask;
            Assert.That(first, Is.Not.Null);
            string firstFile = first!.Uri!.LocalPath;
            File.WriteAllText(Path.Combine(Path.GetDirectoryName(firstFile)!, "keep.txt"), "edits after first import");
