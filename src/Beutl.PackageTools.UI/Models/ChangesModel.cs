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
        CancellationToken cancellationToken)
    {
        var queuedInstalls = queue?.GetInstalls().Select(PackageChangesQueue.ToArgument) ?? [];
        var queuedUninstalls = queue?.GetUninstalls().Select(PackageChangesQueue.ToArgument) ?? [];
        List<PackageChangeModel> installViewModels = await ParseUniqueAsync(
            apiApp, installItems, queuedInstalls, PackageChangeAction.Install, fromEditor, cancellationToken);
        List<PackageChangeModel> updateViewModels = await ParseUniqueAsync(
            apiApp, updateItems, [], PackageChangeAction.Update, fromEditor, cancellationToken);
        List<PackageChangeModel> uninstallViewModels = await ParseUniqueAsync(
            apiApp, uninstallItems, queuedUninstalls, PackageChangeAction.Uninstall, fromEditor, cancellationToken);

        cancellationToken.ThrowIfCancellationRequested();
        AddAll(InstallItems, installViewModels);
        AddAll(UpdateItems, updateViewModels);
        AddAll(UninstallItems, uninstallViewModels);
    }

    private static async Task<List<PackageChangeModel>> ParseUniqueAsync(
        BeutlApiApplication apiApp,
        string[] items,
        IEnumerable<string> queuedItems,
        PackageChangeAction action,
        bool fromEditor,
        CancellationToken cancellationToken)
    {
        var viewModels = new List<PackageChangeModel>();
        var ids = new HashSet<string>();
