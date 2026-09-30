using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

// Takes the files that nothing loads out of a published output, which every package is made from. The deps.json files
// still list the native ones, which is harmless: the .NET host does not look for a listed file until something asks for it.
internal static class DistributionTrimmer
{
    // Beutl uses a part of ASP.NET Core. The base framework ships whole, since extensions may use any of it.
    private const string AspNetCoreRuntimePack = "runtimepack.Microsoft.AspNetCore.App.Runtime.";

    private static readonly JsonSerializerOptions s_manifestOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // Returns the paths of the removed files, relative to the directory and with forward slashes.
    internal static string[] Trim(string directory, string runtimeIdentifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeIdentifier);

        bool isMacOS = runtimeIdentifier.StartsWith("osx-", StringComparison.Ordinal);
        string[] assemblies = [.. FindUnreferencedAspNetCoreAssemblies(directory)];
        string[] unused =
        [
            .. Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(directory, path).Replace('\\', '/'))
                .Where(path => IsNeverLoaded(directory, path, isMacOS)),
            .. assemblies,
        ];
        foreach (string path in unused)
            File.Delete(Path.Combine(directory, path));
        RemoveFromManifests(directory, assemblies);

