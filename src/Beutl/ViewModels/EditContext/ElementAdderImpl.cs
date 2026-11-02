using System.Collections.Immutable;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.ViewModels;

internal sealed partial class ElementAdderImpl : IElementAdder, IAsyncDisposable
{
    private readonly ILogger _logger = Log.CreateLogger<ElementAdderImpl>();
    private readonly EditViewModel _context;
    private readonly ElementSourceHandlerRegistry _sourceHandlers;
    private readonly AsyncOperationLifetime _operations = new();

    // Set only by tests: runs after an imported video's element is created and before its audio opens, so a
    // test can make that step fail.
    internal Action? BeforeCompanionAudioMaterialization { get; set; }

    // Set only by tests: runs just before the history transaction that adds the elements, so a test can
    // cancel at that point.
    internal Action? BeforeHistoryTransaction { get; set; }

    public ElementAdderImpl(EditViewModel context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _context = context;
        _sourceHandlers = new ElementSourceHandlerRegistry(
        [
            new ElementSourceHandlerRegistration(new EngineObjectSourceHandler()),
            new ElementSourceHandlerRegistration(new ElementTemplateSourceHandler()),
            new ElementSourceHandlerRegistration(new ElementSetTemplateSourceHandler()),
            new ElementSourceHandlerRegistration(new FileSourceHandler(this)),
        ],
        context.ExtensionProvider,
        failure => _logger.LogWarning(
            failure.Exception,
            "Ignoring invalid element source-handler contribution from {ExtensionType}.",
            failure.ExtensionType));
    }

    internal bool HasFileSourceOverride()
    {
        if (!_sourceHandlers.TryAcquire(typeof(ElementSource.File), out var lease))
            return false;

        using (lease)
        {
            return lease.Handler is not FileSourceHandler;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _operations.DisposeAsync();
        await _sourceHandlers.DisposeAsync();
    }

    public ValueTask<ElementAddResult> AddAsync(
        IReadOnlyList<ElementDescription> descriptions,
        CancellationToken cancellationToken)
        => AddAsync(descriptions, cancellationToken, runCommit: null, captureValidation: null);

    internal async ValueTask<ElementAddResult> AddAsync(
        IReadOnlyList<ElementDescription> descriptions,
        CancellationToken cancellationToken,
        Func<Func<ElementAddResult>, CancellationToken, ValueTask<ElementAddResult>>? runCommit,
        Func<Scene, Action?>? captureValidation)
    {
        using AsyncOperationLifetime.Operation operation = _operations.TryEnter()
            ?? throw new ObjectDisposedException(nameof(ElementAdderImpl));
        using CancellationTokenSource linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            operation.CancellationToken);
        CancellationToken operationToken = linkedCancellation.Token;
        var handlerLeases = new List<IElementSourceHandlerLease>();
        var preflightLeases = new List<IElementSourcePreflight>();
        var materializationResources = new List<ElementMaterializationResource>();
        ElementAddResult? result = null;
        try
        {
            result = await AddCoreAsync(
                descriptions,
                handlerLeases,
                preflightLeases,
                materializationResources,
                runCommit,
                captureValidation,
                operationToken);
            return result;
        }
        finally
        {
            try
            {
                await ReleasePipelineResourcesAsync(preflightLeases, materializationResources);
            }
            finally
            {
                ReleaseHandlerLeases(handlerLeases);
            }
        }
    }

    private async ValueTask<ElementAddResult> AddCoreAsync(
        IReadOnlyList<ElementDescription> descriptions,
        ICollection<IElementSourceHandlerLease> handlerLeases,
        ICollection<IElementSourcePreflight> preflightLeases,
        ICollection<ElementMaterializationResource> materializationResources,
        Func<Func<ElementAddResult>, CancellationToken, ValueTask<ElementAddResult>>? runCommit,
        Func<Scene, Action?>? captureValidation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(descriptions);
        cancellationToken.ThrowIfCancellationRequested();
        if (descriptions.Count == 0)
            return ElementAddResult.Failed(new EmptyElementAddRequestFailure());

        _logger.LogInformation("Adding {Count} new element descriptions.", descriptions.Count);
        Scene scene = _context.Scene;
        Guid sceneId = scene.Id.Value;
        var plans = new List<ElementCreationPlan>(descriptions.Count);
        ElementAddResult? preflightFailure = await PreflightAsync(
            scene, descriptions, plans, handlerLeases, preflightLeases, cancellationToken);
        if (preflightFailure is not null)
            return preflightFailure;

        var itemResults = new List<ElementAddItemResult>(descriptions.Count);
        var groups = new List<ImmutableHashSet<Guid>>();
        var arrangements = new List<bool>(descriptions.Count);
        ElementAddResult? materializationFailure = await MaterializeAsync(
            scene,
            plans,
            itemResults,
            groups,
            arrangements,
            materializationResources,
            cancellationToken);
        if (materializationFailure is not null)
            return materializationFailure;

        ElementAddResult Commit() => CommitBatch(
            scene, sceneId, plans, itemResults, groups, arrangements, captureValidation, cancellationToken);

        if (runCommit is not null)
            return await runCommit(Commit, cancellationToken);

        // A batch prepared while an edit session is open is added after the session ends.
        ElementAddResult? result = null;
        await _context.HistoryManager.RunAfterEditAsync(() => result = Commit(), cancellationToken);

        return result!;
    }

    // Acquires a handler and a preflight for every description; returns the failure that rejects the batch.
    private async ValueTask<ElementAddResult?> PreflightAsync(
        Scene scene,
        IReadOnlyList<ElementDescription> descriptions,
        List<ElementCreationPlan> plans,
        ICollection<IElementSourceHandlerLease> handlerLeases,
        ICollection<IElementSourcePreflight> preflightLeases,
        CancellationToken cancellationToken)
    {
        foreach (ElementDescription description in descriptions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_sourceHandlers.TryAcquire(
                    description.Source.GetType(),
                    out IElementSourceHandlerLease? handlerLease))
            {
                return ElementAddResult.Failed(
                    new UnsupportedElementSourceFailure(description.Source.GetType()));
            }
            handlerLeases.Add(handlerLease);
            IElementSourceHandler handler = handlerLease.Handler;

            ElementSourcePreflightResult preflight;
            try
            {
                preflight = await handler.PreflightAsync(
                    new ElementSourcePreflightContext(scene, description),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ElementAddResult.Failed(
                    new ElementSourcePreflightFailure(
                        $"Preflight failed for element source '{description.Source.GetType().FullName}'.",
                        ex));
            }

            if (preflight is null)
            {
                return ElementAddResult.Failed(
                    new ElementSourcePreflightFailure("The element source handler returned no preflight result."));
            }
            if (!preflight.IsSuccess)
                return ElementAddResult.Failed(preflight.Failure!);
            if (preflight.Preflight is null || preflight.TargetLayers.Count == 0)
            {
                return ElementAddResult.Failed(
                    new ElementSourcePreflightFailure("The element source handler returned an incomplete preflight result."));
            }
            preflightLeases.Add(preflight.Preflight);

            if (FindLockedTargetLayer(scene, description, preflight.TargetLayers) is { } lockedLayer)
            {
                _logger.LogInformation(
                    "Refusing element batch because target layer {Layer} is locked.",
                    lockedLayer);
                return ElementAddResult.Failed(new LockedElementLayerFailure(lockedLayer));
            }

            plans.Add(new ElementCreationPlan(
                description,
                handlerLease,
                preflight.Preflight,
                preflight.TargetLayers.ToImmutableHashSet()));
        }

        return null;
    }

    // Materializes every plan into prepared elements with their URIs; returns the failure that rejects the batch.
    private async ValueTask<ElementAddResult?> MaterializeAsync(
        Scene scene,
        List<ElementCreationPlan> plans,
        List<ElementAddItemResult> itemResults,
        List<ImmutableHashSet<Guid>> groups,
        List<bool> arrangements,
        ICollection<ElementMaterializationResource> materializationResources,
        CancellationToken cancellationToken)
    {
        var elementReferences = new HashSet<Element>(ReferenceEqualityComparer.Instance);
        var elementIds = _context.Scene.Children
            .Select(element => element.Id.Value)
            .ToHashSet();

        foreach (ElementCreationPlan plan in plans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ElementSourceMaterializationResult result;
            try
            {
                result = await plan.HandlerLease.Handler.MaterializeAsync(
                    new ElementSourceMaterializationContext(scene, plan.Description),
                    plan.Preflight,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return ElementAddResult.Failed(
                    new ElementMaterializationFailure(
                        $"Materialization failed for element source '{plan.Description.Source.GetType().FullName}'.",
                        ex));
            }

            if (result is null)
            {
                return ElementAddResult.Failed(
                    new InvalidElementMaterializationFailure(
                        "The element source handler returned no materialization result."));
            }
            if (!result.IsSuccess)
                return ElementAddResult.Failed(result.Failure!);
            if (result.Materialization is not { } materialization)
            {
                return ElementAddResult.Failed(
                    new InvalidElementMaterializationFailure(
                        "The element source handler returned an incomplete materialization result."));
            }
            foreach (ElementMaterializationResource resource in materialization.Resources)
            {
                materializationResources.Add(resource);
            }

            ElementAddFailure? validationFailure = ValidateMaterialization(
                materialization,
                plan.TargetLayers,
                elementReferences,
                elementIds);
            if (validationFailure is not null)
            {
                return ElementAddResult.Failed(validationFailure);
            }

            try
            {
                AssignElementUris(scene, materialization);
            }
            catch (Exception ex)
            {
                return ElementAddResult.Failed(
                    new InvalidElementMaterializationFailure(
                        $"The materialized elements could not apply their request metadata: {ex.Message}"));
            }

            groups.AddRange(materialization.Groups.Select(group => group.ToImmutableHashSet()));
            arrangements.Add(materialization.KeepsArrangement);
            itemResults.Add(new ElementAddItemResult(
                plan.Description,
                materialization.PrimaryElement,
                materialization.CompanionElements));
        }

        return null;
    }

    // The elements take only their URIs: the next save writes their files, as it does for duplicates.
    private static void AssignElementUris(Scene scene, ElementMaterialization materialization)
    {
        foreach (Element element in materialization.Elements)
        {
            element.Uri = CreateElementUri(scene, element);
        }
    }

    // The file an element of the scene is saved to when it has none yet.
    internal static Uri CreateElementUri(Scene scene, Element element)
    {
        Uri? sceneUri = scene.Uri;
        return sceneUri is not null
            ? ElementFileNaming.GetUri(sceneUri, element.Id.Value)
            : RandomFileNameGenerator.GenerateUri(
                UnsavedSceneStorage.GetElementDirectory(scene.Id.Value),
                EditorConstants.ElementFileExtension);
