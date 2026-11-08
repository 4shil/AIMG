using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Beutl.Api.Services;
using Beutl.Testing.Headless;
using NuGet.Frameworks;
using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.HeadlessUITests;

[TestFixture]
[NonParallelizable]
public class PluginDependencyResolutionTests
{
    private string _prefix = null!;
    // The framework the fixture packages are built for.
    private string _packageFramework = null!;
    private readonly List<string> _directories = [];
    private readonly List<string> _archives = [];
    private readonly Dictionary<string, byte[]?> _originalFiles = [];

    [SetUp]
    public void SetUp()
    {
        Assert.That(Helper.AppRoot, Is.EqualTo(BeutlHomeIsolation.CurrentHome));
        _prefix = "Beutl.PluginTest." + Guid.NewGuid().ToString("N") + ".";
        _packageFramework = "net11.0";
        Directory.CreateDirectory(Helper.LocalSourcePath);
        foreach (string name in new[] { "nuget.config", "installedPackages.json" })
        {
            string path = Path.Combine(Helper.AppRoot, name);
            _originalFiles.Add(path, File.Exists(path) ? File.ReadAllBytes(path) : null);
        }
        File.Delete(Path.Combine(Helper.AppRoot, "installedPackages.json"));
        new XElement("configuration", new XElement("packageSources", new XElement("clear"),
            new XElement("add", new XAttribute("key", "test"), new XAttribute("value", Helper.LocalSourcePath))))
            .Save(Path.Combine(Helper.AppRoot, "nuget.config"));
    }

    [TearDown]
    public void TearDown()
    {
        foreach (string directory in _directories.Where(Directory.Exists)) Directory.Delete(directory, recursive: true);
        foreach (string archive in _archives) File.Delete(archive);
        foreach ((string path, byte[]? original) in _originalFiles)
        {
            if (original is null) File.Delete(path);
            else File.WriteAllBytes(path, original);
        }
        _directories.Clear();
        _archives.Clear();
        _originalFiles.Clear();
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Older_installs_resolve_the_whole_diamond_regardless_of_traversal_order(bool reverse)
    {
        var (root, current) = CreateDiamond(reverse);
        using var reader = new PackageFolderReader(root);
        var resolver = new PluginDependencyResolver(Path.Combine(root, "lib", "net11.0"), reader);

        Assert.That(Path.GetFullPath(resolver.ResolveAssemblyToPath(new AssemblyName(_prefix + "Common"))!),
            Is.EqualTo(Path.GetFullPath(Path.Combine(current, "lib", "net11.0", _prefix + "Common.dll"))));
    }

    [Test]
    public void Snapshot_keeps_the_selected_version_when_an_older_compatible_version_is_installed()
    {
        CreatePackage("Common", "1.0.0");
        string current = CreatePackage("Common", "2.0.0");
        string root = CreatePackage("Root", "1.0.0", ("Common", "1.0.0"));
        ResolvedPackageDependencies.Save(root, Helper.GetFrameworkName(), [Identity("Root", "1.0.0"), Identity("Common", "2.0.0")]);
        using var reader = new PackageFolderReader(root);
        var resolver = new PluginDependencyResolver(Path.Combine(root, "lib", "net11.0"), reader);

        Assert.That(Path.GetFullPath(resolver.ResolveAssemblyToPath(new AssemblyName(_prefix + "Common"))!),
            Is.EqualTo(Path.GetFullPath(Path.Combine(current, "lib", "net11.0", _prefix + "Common.dll"))));
    }

    // Beutl built for .NET 10 saved its snapshots under net10.0.
    [Test]
    public void Snapshot_saved_under_an_older_framework_keeps_the_selected_version()
    {
        _packageFramework = "net10.0";
        CreatePackage("Common", "1.0.0");
        string current = CreatePackage("Common", "2.0.0");
        string root = CreatePackage("Root", "1.0.0", ("Common", "1.0.0"));
        SaveSelection(root, NuGetFramework.Parse("net10.0"), ("Common", "2.0.0"));
        using var reader = new PackageFolderReader(root);
        var resolver = new PluginDependencyResolver(Path.Combine(root, "lib", "net10.0"), reader);

        Assert.That(Path.GetFullPath(resolver.ResolveAssemblyToPath(new AssemblyName(_prefix + "Common"))!),
            Is.EqualTo(Path.GetFullPath(Path.Combine(current, "lib", "net10.0", _prefix + "Common.dll"))));
    }

    // A package built for this framework too can depend on other packages under it.
    [Test]
    public void Snapshot_saved_under_another_framework_is_ignored_when_a_package_picks_another_dependency_group()
    {
        _packageFramework = "net10.0";
        string older = CreatePackage("Common", "1.0.0");
        CreatePackage("Common", "2.0.0");
        string root = CreatePackage("Root", "1.0.0", ("Common", "1.0.0"));
        AddDependencyGroup(root, "net11.0", ("Common", "1.0.0"));
        SaveSelection(root, NuGetFramework.Parse("net10.0"), ("Common", "2.0.0"));
        using var reader = new PackageFolderReader(root);
        var resolver = new PluginDependencyResolver(Path.Combine(root, "lib", "net10.0"), reader);

        Assert.That(Path.GetFullPath(resolver.ResolveAssemblyToPath(new AssemblyName(_prefix + "Common"))!),
            Is.EqualTo(Path.GetFullPath(Path.Combine(older, "lib", "net10.0", _prefix + "Common.dll"))));
    }

    [Test]
    public async Task Installer_persists_its_resolution_for_subsequent_loads()
    {
        var (root, current) = CreateDiamond(reverse: false);
        using var client = new HttpClient();
        await using var installer = new PackageInstaller(client, ownsHttpClient: false, new InstalledPackageRepository(), null!);
        PackageInstallContext context = installer.PrepareForInstall(_prefix + "Root", "1.0.0");

        await installer.ResolveDependencies(context, NuGet.Common.NullLogger.Instance);

        Assert.That(context.Phase, Is.EqualTo(PackageInstallPhase.ResolvedDependencies));
        Assert.That(File.Exists(Path.Combine(root, ResolvedPackageDependencies.FileName)), Is.True);
        using var reader = new PackageFolderReader(root);
        Assert.That(ResolvedPackageDependencies.Load(reader, Helper.GetFrameworkName()), Does.Contain(Identity("Common", "2.0.0")));
        var resolver = new PluginDependencyResolver(Path.Combine(root, "lib", "net11.0"), reader);
        Assert.That(Path.GetFullPath(resolver.ResolveAssemblyToPath(new AssemblyName(_prefix + "Common"))!),
            Is.EqualTo(Path.GetFullPath(Path.Combine(current, "lib", "net11.0", _prefix + "Common.dll"))));
    }

    // SDKs up to 2.0.0-preview.8 packed the build-time source generator as a dependency of every
    // extension, and no source the installer searches publishes it (#2730).
    [Test]
    public async Task Installer_ignores_the_source_generator_that_older_sdks_listed_as_a_dependency()
    {
        string root = CreatePackageDependingOn("Root", "1.0.0", ("Beutl.Engine.SourceGenerators", "2.0.0-preview.8"));
        using var client = new HttpClient();
        await using var installer = new PackageInstaller(client, ownsHttpClient: false, new InstalledPackageRepository(), null!);
        PackageInstallContext context = installer.PrepareForInstall(_prefix + "Root", "1.0.0");

        await installer.ResolveDependencies(context, NuGet.Common.NullLogger.Instance);

        Assert.That(context.Phase, Is.EqualTo(PackageInstallPhase.ResolvedDependencies));
        using var reader = new PackageFolderReader(root);
        Assert.That(ResolvedPackageDependencies.Load(reader, Helper.GetFrameworkName()), Is.EqualTo(new[] { Identity("Root", "1.0.0") }));
    }

    // PackageTools.UI deletes the downloaded nupkg from the local source after installing (#2832).
    [Test]
    public async Task Re_resolution_uses_the_installed_package_after_its_download_is_deleted()
    {
        CreatePackage("Common", "1.0.0");
        string root = CreatePackage("Root", "1.0.0", ("Common", "1.0.0"));
        DeleteDownloads();
        using var client = new HttpClient();
        await using var installer = new PackageInstaller(client, ownsHttpClient: false, new InstalledPackageRepository(), null!);

        await installer.ReResolveDependencies(Identity("Root", "1.0.0"), NuGet.Common.NullLogger.Instance);

        Assert.That(File.Exists(Path.Combine(root, ResolvedPackageDependencies.FileName)), Is.True);
        using var reader = new PackageFolderReader(root);
        Assert.That(ResolvedPackageDependencies.Load(reader, Helper.GetFrameworkName()),
            Is.EquivalentTo(new[] { Identity("Root", "1.0.0"), Identity("Common", "1.0.0") }));
    }

    [Test]
    public async Task Re_resolution_of_an_installed_graph_does_not_ask_other_sources()
    {
        CreatePackage("Common", "1.0.0");
        string root = CreatePackage("Root", "1.0.0", ("Common", "1.0.0"));
        DeleteDownloads();
        AddUnreachableSource();
        using var client = new HttpClient();
        await using var installer = new PackageInstaller(client, ownsHttpClient: false, new InstalledPackageRepository(), null!);

        await installer.ReResolveDependencies(Identity("Root", "1.0.0"), NuGet.Common.NullLogger.Instance);

        Assert.That(File.Exists(Path.Combine(root, ResolvedPackageDependencies.FileName)), Is.True);
    }

    [Test]
    public async Task Re_resolution_uses_the_saved_selection_when_a_diamond_selected_above_an_edges_minimum()
    {
        CreatePackage("Common", "2.0.0");
        CreatePackage("Left", "1.0.0", ("Common", "1.0.0"));
        CreatePackage("Right", "1.0.0", ("Common", "2.0.0"));
        string root = CreatePackage("Root", "1.0.0", ("Left", "1.0.0"), ("Right", "1.0.0"));
        SaveSelection(root, ("Left", "1.0.0"), ("Right", "1.0.0"), ("Common", "2.0.0"));
        DeleteDownloads();
        AddUnreachableSource();
        using var client = new HttpClient();
        await using var installer = new PackageInstaller(client, ownsHttpClient: false, new InstalledPackageRepository(), null!);

        await installer.ReResolveDependencies(Identity("Root", "1.0.0"), NuGet.Common.NullLogger.Instance);

        using var reader = new PackageFolderReader(root);
        Assert.That(ResolvedPackageDependencies.Load(reader, Helper.GetFrameworkName()), Does.Contain(Identity("Common", "2.0.0")));
    }

    // The first start after Beutl moved to .NET 11 re-resolves every extension from what a .NET 10 Beutl saved.
    [Test]
    public async Task Re_resolution_uses_a_selection_saved_under_an_older_framework()
    {
        _packageFramework = "net10.0";
        CreatePackage("Common", "2.0.0");
        CreatePackage("Left", "1.0.0", ("Common", "1.0.0"));
        CreatePackage("Right", "1.0.0", ("Common", "2.0.0"));
        string root = CreatePackage("Root", "1.0.0", ("Left", "1.0.0"), ("Right", "1.0.0"));
        SaveSelection(root, NuGetFramework.Parse("net10.0"), ("Left", "1.0.0"), ("Right", "1.0.0"), ("Common", "2.0.0"));
        DeleteDownloads();
        AddUnreachableSource();
        using var client = new HttpClient();
        await using var installer = new PackageInstaller(client, ownsHttpClient: false, new InstalledPackageRepository(), null!);

        await installer.ReResolveDependencies(Identity("Root", "1.0.0"), NuGet.Common.NullLogger.Instance);

        using var reader = new PackageFolderReader(root);
        Assert.That(ResolvedPackageDependencies.Load(reader, Helper.GetFrameworkName()), Does.Contain(Identity("Common", "2.0.0")));
    }

    // An interrupted install can leave a version that nothing selected, with dependencies that are not there.
    [Test]
    public async Task Re_resolution_does_not_walk_an_installed_version_outside_the_saved_selection()
    {
        CreatePackage("Common", "1.0.0", ("Missing", "1.0.0"));
        CreatePackage("Common", "2.0.0");
        string root = CreatePackage("Root", "1.0.0", ("Common", "1.0.0"));
        SaveSelection(root, ("Common", "2.0.0"));
        DeleteDownloads();
        AddUnreachableSource();
        using var client = new HttpClient();
        await using var installer = new PackageInstaller(client, ownsHttpClient: false, new InstalledPackageRepository(), null!);

        await installer.ReResolveDependencies(Identity("Root", "1.0.0"), NuGet.Common.NullLogger.Instance);

        using var reader = new PackageFolderReader(root);
        Assert.That(ResolvedPackageDependencies.Load(reader, Helper.GetFrameworkName()), Does.Contain(Identity("Common", "2.0.0")));
    }

    // On a case-sensitive file system the installed folder must be looked up with its own spelling.
    [Test]
    public async Task Re_resolution_keeps_the_saved_spelling_of_a_package_id()
    {
        CreatePackage("Common", "1.0.0");
