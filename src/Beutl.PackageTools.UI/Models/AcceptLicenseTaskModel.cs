using Beutl.Logging;

using NuGet.Packaging;
using NuGet.Packaging.Core;

using Reactive.Bindings;

namespace Beutl.PackageTools.UI.Models;

public record LicenseItem(PackageIdentity Package, LicenseMetadata License)
{
    public string DisplayName { get; } = $"{PackageDisplayNames.Default.GetName(Package.Id)} {Package.Version}";

    public string Body
    {
        get
        {
            return License.License;
        }
    }

    public string ShortName
    {
        get
        {
            return License.LicenseExpression?.ToString() ?? License.License;
        }
    }
}

public class AcceptLicenseTaskModel : ITaskStepModel
{
    private readonly ILogger _logger = Log.CreateLogger<AcceptLicenseTaskModel>();
    private readonly BeutlApiApplication _app;
    private readonly PackageInstallContext _context;
    private readonly AcceptedLicenseManager _acceptedLicenseManager;

    public AcceptLicenseTaskModel(BeutlApiApplication app, PackageInstallContext context)
    {
        _app = app;
        _context = context;
