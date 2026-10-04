using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Nuke.Common.Tools.InnoSetup;
using static Nuke.Common.Tools.InnoSetup.InnoSetupTasks;

class Build : NukeBuild
{
    public static int Main() => Execute<Build>(x => x.Compile);

    [Parameter] Configuration Configuration = Configuration.Release;

    [Parameter] RuntimeIdentifier Runtime = null;

    [Parameter] bool SelfContained = false;

    [Parameter] string Version = "1.0.0";

    [Parameter] string AssemblyVersion = "1.0.0.0";

    [Parameter] string InformationalVersion = "1.0.0.0";

    AbsolutePath SourceDirectory => RootDirectory / "src";
    AbsolutePath TestsDirectory => RootDirectory / "tests";
    AbsolutePath OutputDirectory => RootDirectory / "output";
    AbsolutePath ArtifactsDirectory => RootDirectory / "artifacts";

    // The programs that ship beside Beutl, most of which it starts itself.
    private static readonly (string Name, bool HasWindowsTarget, bool HasPrivateFiles)[] s_helpers =
    [
        ("Beutl.ExceptionHandler", true, false),
        ("Beutl.PackageTools.UI", true, false),
        ("Beutl.FFmpegWorker", true, true),
        ("Beutl.CefWorker", false, false),
        ("Beutl.AgentToolkit.Mcp", false, true),
        ("Beutl.Agents.Worker", false, true),
    ];

    // The Dock tile plug-in in Beutl.app/Contents/PlugIns, which the app's Info.plist names.
    private const string DockTilePlugInName = "BeutlDockTile.docktileplugin";

    Target Clean => _ => _
        .Executes(() =>
        {
            SourceDirectory.GlobDirectories("**/bin", "**/obj").ForEach(p => p.DeleteDirectory());
            TestsDirectory.GlobDirectories("**/bin", "**/obj").ForEach(p => p.DeleteDirectory());
            OutputDirectory.CreateOrCleanDirectory();
            ArtifactsDirectory.CreateOrCleanDirectory();
        });

    Target Restore => _ => _
        .DependsOn(Clean)
        .Executes(() =>
        {
            // Forward the RID so the assets file gains the runtime-specific target the
            // subsequent --no-restore publish needs; without it publish fails with NETSDK1047.
            // The configuration selects the packages: a restore without it takes the developer tools of Debug.
            DotNetRestore(s => s
                .SetProperty("Configuration", Configuration)
                .When(_ => Runtime != null, s => s.SetRuntime(Runtime)));
        });

    Target Compile => _ => _
        .DependsOn(Restore)
        .Executes(() =>
        {
            DotNetBuild(s => s
                .SetConfiguration(Configuration)
                .SetVersions(Version, AssemblyVersion, InformationalVersion)
                .EnableNoRestore());
        });

    Target Dev => _ => _
        .Description("Run Beutl in Debug configuration for the current platform")
        .Executes(() =>
        {
            string tfm = GetTFM();

            DotNetRun(s => s
                .SetConfiguration(Configuration.Debug)
                .SetFramework(OperatingSystem.IsWindows() ? $"{tfm}-windows" : tfm)
                .SetProjectFile(SourceDirectory / "Beutl" / "Beutl.csproj"));
        });

    private string GetTFM()
    {
        AbsolutePath mainProj = SourceDirectory / "Beutl" / "Beutl.csproj";
        using IProcess proc = StartProcess(DotNetPath, $"msbuild --getProperty:TargetFrameworks {mainProj}");
        proc.AssertZeroExitCode();
        return proc.Output.First().Text.Split(';')[0];
    }

    // The projects marked BeutlPublicLibrary, each with the framework it builds for (build/BeutlLibraries.proj).
    private (AbsolutePath Project, string Framework)[] GetPublicLibraries()
    {
        using IProcess proc = StartProcess(
            DotNetPath,
            $"msbuild {RootDirectory / "build" / "BeutlLibraries.proj"} -t:CollectBeutlLibraries -getItem:BeutlLibrary",
            logOutput: false);
        proc.AssertZeroExitCode();
        using JsonDocument document = JsonDocument.Parse(string.Join('\n', proc.Output.Where(line => line.Type == OutputType.Std).Select(line => line.Text)));
        return [.. document.RootElement.GetProperty("Items").GetProperty("BeutlLibrary").EnumerateArray()
            .Where(item => item.GetProperty("Kind").GetString() == "Public")
            .Select(item => ((AbsolutePath)item.GetProperty("ProjectPath").GetString(), item.GetProperty("TargetFramework").GetString()!))];
    }

    private void CopyDistributionLicenses(AbsolutePath destination)
    {
        ReleaseLegalFiles.CopyTo(RootDirectory.ToString(), destination.ToString());
    }

    // Every target that ships Beutl adds the helpers here, so that none of them goes out without one. A helper with files
    // the app lacks, such as the agent worker's bridge, is merged whole with FileSkip. Of the others only their own files
    // are taken: the crash dialog would bring the symbols of the SkiaSharp that Beutl replaces.
    private void AddHelpers(AbsolutePath appDirectory, string tfm, bool selfContained, bool noRestore)
    {
        foreach ((string name, bool hasWindowsTarget, bool hasPrivateFiles) in s_helpers)
        {
            // Clean the output first so stale artifacts from an earlier RID or configuration stay out.
            AbsolutePath output = OutputDirectory / name;
            output.CreateOrCleanDirectory();
            DotNetPublish(s => s
                .When(_ => Runtime != null, s => s
                    .SetRuntime(Runtime)
                    .SetSelfContained(selfContained))
                .SetFramework(hasWindowsTarget && Runtime?.IsWindows == true ? $"{tfm}-windows" : tfm)
                .SetNoRestore(noRestore)
                .SetConfiguration(Configuration)
                .SetVersions(Version, AssemblyVersion, InformationalVersion)
                .SetProject(SourceDirectory / name / $"{name}.csproj")
                .SetOutput(output));

            output.GlobFiles(hasPrivateFiles ? "**/*" : $"**/{name}*")
                .Select(p => (Source: p, Target: appDirectory / output.GetRelativePathTo(p)))
                .ForEach(t => t.Source.Copy(t.Target, ExistsPolicy.FileSkip));
        }
    }

    private void TrimUnusedFiles(AbsolutePath appDirectory)
    {
        // Without a RID the output has the native libraries of every platform, and is not shipped.
        if (Runtime == null)
            return;

        string[] removed = DistributionTrimmer.Trim(appDirectory, Runtime.ToString());
        Serilog.Log.Information("Left out {Count} files that nothing loads: {Files}", removed.Length, removed.Order());
    }

    Target Publish => _ => _
        .DependsOn(Restore)
        .Executes(() =>
        {
            AbsolutePath mainProj = SourceDirectory / "Beutl" / "Beutl.csproj";
            AbsolutePath mainOutput = OutputDirectory / "AIMG";

            string tfm = GetTFM();

            DotNetPublish(s => s
                .EnableNoRestore()
                .When(_ => Runtime != null, s => s
                    .SetRuntime(Runtime)
                    .SetSelfContained(SelfContained))
                .When(_ => Runtime?.IsWindows == true, s => s.SetFramework($"{tfm}-windows"))
                .When(_ => Runtime?.IsWindows != true, s => s.SetFramework(tfm))
                .SetConfiguration(Configuration)
                .SetVersions(Version, AssemblyVersion, InformationalVersion)
                .SetProject(mainProj)
                .SetOutput(mainOutput)
                .SetProperty("NukePublish", true));

            AddHelpers(mainOutput, tfm, SelfContained, noRestore: true);
            TrimUnusedFiles(mainOutput);
            CopyDistributionLicenses(mainOutput);
        });

    Target Zip => _ => _
        .DependsOn(Publish)
        .Executes(() =>
        {
            AbsolutePath mainOutput = OutputDirectory / "AIMG";

            // Eg: Beutl-0.0.0+0000.zip
            var fileName = new StringBuilder();
            fileName.Append("AIMG");
            if (Runtime != null)
            {
                fileName.Append('-');
                fileName.Append(Runtime.ToString());
            }

            if (SelfContained && Runtime != null)
            {
                fileName.Append("-standalone");
            }

            fileName.Append('-');
            fileName.Append(Version);
            fileName.Append(".zip");

            mainOutput.ZipTo(ArtifactsDirectory / fileName.ToString(), compressionLevel: CompressionLevel.SmallestSize);
        });

    Target BuildInstaller => _ => _
        .DependsOn(Publish)
        .Executes(() =>
        {
            // win-arm64 installers get an "-arm64" suffix and the arm64 Inno Setup
            // architecture flags; win-x64 keeps its historical, suffix-less filename.
            bool isArm64 = Runtime == RuntimeIdentifier.win_arm64;
            string archSuffix = isArm64 ? "-arm64" : "";
            string architectures = isArm64 ? "arm64" : "x64compatible";

            InnoSetup(c => c
                .SetKeyValueDefinition("MyAppVersion", AssemblyVersion)
                .SetKeyValueDefinition("MyOutputDir", ArtifactsDirectory)
                .SetKeyValueDefinition("MyLicenseFile", RootDirectory / "LICENSE")
                .SetKeyValueDefinition("MyGPLLicenseFile", RootDirectory / "LICENSE.GPL")
                .SetKeyValueDefinition("MySetupIconFile", RootDirectory / "assets/logos/logo.ico")
                .SetKeyValueDefinition("MySource", OutputDirectory / "AIMG")
                .SetKeyValueDefinition("MyOutputBaseFilename", $"aimg{(SelfContained ? "-standalone" : "")}{archSuffix}-setup")
                .SetKeyValueDefinition("MyArchitecturesAllowed", architectures)
                .SetKeyValueDefinition("MyArchitecturesInstallIn64BitMode", architectures)
                .SetScriptFile(RootDirectory / "nukebuild/beutl-setup.iss"));
        });

    Target BundleApp => _ => _
        .Executes(() =>
        {
