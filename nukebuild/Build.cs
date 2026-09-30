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
