using Reactive.Bindings;

namespace Beutl.PackageTools.UI.Models;

public class ChangesModel
{
    public ReactiveCollection<PackageChangeModel> InstallItems { get; } = [];

    public ReactiveCollection<PackageChangeModel> UninstallItems { get; } = [];

    public ReactiveCollection<PackageChangeModel> UpdateItems { get; } = [];

    public Task Load(
        BeutlApiApplication apiApp,
        string[] installItems,
        string[] uninstallItems,
        string[] updateItems,
        CancellationToken cancellationToken)
        => Load(apiApp, installItems, uninstallItems, updateItems, null, false, cancellationToken);

    internal async Task Load(
        BeutlApiApplication apiApp,
        string[] installItems,
        string[] uninstallItems,
        string[] updateItems,
        PackageChangesQueue? queue,
        bool fromEditor,
