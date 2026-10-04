using Beutl.Logging;
using Beutl.PackageTools.UI.ViewModels;

using NuGet.Packaging;
using NuGet.Packaging.Core;
using NuGet.Versioning;

namespace Beutl.PackageTools.UI.Models;

public enum PackageChangeAction
{
    Install,
    Uninstall,
    Update
}

public record PackageChangeModel(
    string Id,
    NuGetVersion Version,
    string DisplayName,
    bool IsRemote,
    PackageChangeAction Action)
{
    private static readonly ILogger s_logger = Log.CreateLogger<PackageChangeModel>();

    public string? LogoUrl { get; init; }

    public string? Description { get; init; }

    public string? Publisher { get; init; }

    public bool Conflict { get; init; }

    internal bool AllowUnsupportedVersion { get; init; }

    private static string GetLocalNupkgPath(PackageIdentity package)
    {
        return Path.Combine(Helper.LocalSourcePath, $"{package}.nupkg");
    }

    private static bool CheckLocalSource(PackageIdentity package)
    {
        string localNupkgPath = GetLocalNupkgPath(package);
        return File.Exists(localNupkgPath);
    }

    private static async Task<PackageChangeModel?> ReadLocalSource(
        PackageIdentity package,
        PackageChangeAction action,
        CancellationToken cancellationToken)
    {
        string localNupkgPath = GetLocalNupkgPath(package);
        s_logger.LogDebug("Reading local source for package {PackageId} at path {Path}", package.Id, localNupkgPath);
        if (File.Exists(localNupkgPath))
        {
            try
            {
                using var reader = new PackageArchiveReader(localNupkgPath);
                NuspecReader nuspec = await reader.GetNuspecReaderAsync(cancellationToken);
                s_logger.LogInformation("Successfully read local package {PackageId} from path {Path}", package.Id, localNupkgPath);
                return new PackageChangeModel(package.Id, package.Version, PackageDisplayNames.Default.GetName(new LocalPackage(nuspec)), false, action)
                {
                    Description = nuspec.GetDescription(),
                    Publisher = nuspec.GetAuthors()
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                s_logger.LogError(ex, "An exception occurred while reading nupkg file for package {PackageId} at path {Path}", package.Id, localNupkgPath);
            }
