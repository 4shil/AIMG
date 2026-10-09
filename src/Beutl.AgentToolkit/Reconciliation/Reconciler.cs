using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.Editor.PropertyEditors;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.JsonConverters;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Reconciliation;

public sealed partial class Reconciler(Media.FontManager fonts)
{
    private const string DefaultHistoryName = "Agent edit";

    private static readonly HashSet<string> s_typedIdentityArrayNames = new(StringComparer.Ordinal)
    {
        "Elements",
        "Objects",
        "Children",
        "KeyFrames"
    };

    private static readonly HashSet<string> s_metadataPropertyNames = new(StringComparer.Ordinal)
    {
        "$type",
        "$delete",
        "$index",
        "$after",
        "$before",
        SchemaVersion.PropertyName,
        nameof(CoreObject.Id),
        nameof(CoreObject.Name),
        "Animations",
        nameof(EngineObject.Duration),
        "Expressions",
        nameof(EngineObject.Start),
        "Uri"
    };

    // Set for an edit that an agent wrote: a time it writes as a number is seconds, as in any document an agent wrote. An
    // edit that the toolkit builds itself, from objects it copies or a template it applies, holds flick counts as files do,
    // and is not read so.
    internal bool ReadsNumbersAsSeconds { get; init; }

    private IDisposable? ReadAgentTimes()
        => ReadsNumbersAsSeconds ? MediaTimeJsonConverter.ReadNumbersAsSeconds() : null;

    // Set for the full desired document of an agent, which a script may rebuild from scratch: an entry of a list that omits Id
    // takes the Id of the sibling with its type and Name (see NameIdMatcher), so what holds the old Ids still finds its
    // target. Apply reads it; a document that is merged from a patch, or that the toolkit builds, is not matched.
    internal bool KeepsIdsByName { get; init; }

    private ReconcilePlan PlanPrepared(
        IEditingSession session,
        JsonObject desiredDocument,
        IReadOnlySet<Guid>? knownNewIds,
        bool honorLocks = true,
        bool keepIdsByName = false,
        bool splitsCompositions = false)
    {
        JsonObject currentDocument = session.Documents.Read(session.Root);
        // Before any Id is minted: what is matched is not new.
        NameIdMatches matches = keepIdsByName ? NameIdMatcher.Match(currentDocument, desiredDocument) : NameIdMatches.None;
        PrepareNewObjectAnimations(desiredDocument);
        ThrowIfMalformedTypedObjects(desiredDocument, currentDocument);

        HashSet<Guid> newIds = CollectionReconciler.MintMissingIds(
            desiredDocument,
            CollectionReconciler.CollectIds(currentDocument));
        if (knownNewIds is not null)
        {
            newIds.UnionWith(knownNewIds);
        }

        ThrowIfIdentityConflicts(currentDocument, desiredDocument, newIds);

        var validation = new List<ValidationOutcome>(matches.Warnings);
        var sandbox = new ObjectLookup(BuildValidationSandbox(session, currentDocument, desiredDocument));
        if (ExpandAnimationShorthand(sandbox, desiredDocument))
        {
            newIds.UnionWith(CollectionReconciler.MintMissingIds(
                desiredDocument,
                CollectionReconciler.CollectIds(currentDocument)));
            ThrowIfMalformedTypedObjects(desiredDocument, currentDocument);
            ThrowIfIdentityConflicts(currentDocument, desiredDocument, newIds);

            // Use the same expanded, Id-complete document for validation, change reporting, and
            // eventual live application so plan/apply parity does not depend on synthetic $kf nodes.
            sandbox = new ObjectLookup(BuildValidationSandbox(session, currentDocument, desiredDocument));
        }

        ValidateChangedAnimationValues(sandbox, currentDocument, desiredDocument, validation);

        var changes = new List<ChangeSetEntry>();
        var appliedObjects = new Lazy<Dictionary<Guid, JsonObject>>(() => IndexObjectsById(session.Documents.Read(sandbox.Root)));
        CompareObject(new ObjectLookup(session.Root), appliedObjects, currentDocument, desiredDocument, "$", changes, validation);
        if (honorLocks)
        {
            ThrowIfLockedChanges(session, sandbox.Root, currentDocument);
            if (splitsCompositions && sandbox.Root is Scene sandboxScene)
            {
                ThrowIfCompositionClipsAreLocked(session, sandboxScene, changes);
            }
        }

        ValidateInsertedSubtrees(sandbox, changes, validation);
        ValidateChangedElementTimelines(sandbox, changes, validation);
        ValidateChangedObjectTimelines(sandbox, changes, validation);
        ValidateSceneInvariants(sandbox.Root, validation);
        WarnAboutRemovedInputs(session.Root, sandbox, validation);
        ValidateMarkers(session.Root, sandbox.Root, currentDocument, desiredDocument, validation);
        AddRelativeKeyFrameRangeWarnings(desiredDocument, validation);

        if (validation.FirstOrDefault(item => item.Status == ValidationStatus.Rejected) is { } rejected)
        {
            throw new ReconcileException(new ToolError(
                ErrorCode.ValidationRejected,
                rejected.Message ?? "Validation rejected the requested value.",
                null,
                rejected.Hint));
        }

        return new ReconcilePlan(changes, validation) { KeptIds = matches.Kept };
    }

    private static void WarnAboutRemovedInputs(CoreObject root, ObjectLookup sandbox, List<ValidationOutcome> validation)
    {
        if (root is not Scene scene || scene.Inputs.Count == 0) return;

        // Check the final graph so an edit can remove the input and retarget its followers together.
        HashSet<Guid> removed = scene.Inputs.Select(input => input.Holder.Value)
            .OfType<EngineObject>().Select(holder => holder.Id.Value)
            .Where(id => sandbox.Find(id) is null).ToHashSet();
        if (removed.Count == 0) return;

        foreach (CoreObject owner in ChildObjects.Walk(sandbox.Root).OfType<CoreObject>())
        {
            foreach (IExpressionProperty property in owner.Properties.OfType<IExpressionProperty>())
            {
                if (property.Expression is not { } expression)
                {
                    continue;
                }

                Guid holderId;
                bool follows = expression is IReferenceExpression link
                    ? removed.Contains(holderId = link.ObjectId)
                    : PropertyPaths.TryParseGetPropertyCode(expression.ExpressionString, property.ValueType, out holderId, out _)
                      && removed.Contains(holderId);
                if (!follows) continue;

                validation.Add(ValidationOutcome.Warning(holderId,
                    $"Property {owner.Id.Value}.{property.Name} still follows removed scene input holder {holderId}.",
                    options: null, "Remove or replace this property's expression to restore its value."));
            }
        }
    }

    private static void ThrowIfMalformedTypedObjects(JsonObject desiredDocument, JsonObject currentDocument)
    {
        if (ValidateNewTypedObjectDiscriminators(desiredDocument, "$") is { } discriminatorError)
        {
            throw new ReconcileException(discriminatorError);
        }

        if (ValidateEngineObjectProperties(desiredDocument, "$", IndexObjectsById(currentDocument)) is { } propertyError)
        {
            throw new ReconcileException(propertyError);
        }
    }

    private static void ThrowIfIdentityConflicts(JsonObject currentDocument, JsonObject desiredDocument, HashSet<Guid> newIds)
    {
        // Ids already duplicated in the current document are tolerated so a
        // previously corrupted project stays editable and repairable.
        if (CollectionReconciler.ValidateNoDuplicateIdsInIdentityArrays(
                desiredDocument,
                CollectionReconciler.CollectDuplicatedIds(currentDocument)) is { } duplicateError)
        {
            throw new ReconcileException(duplicateError);
        }

        if (CollectionReconciler.ValidateIdentityReferences(currentDocument, desiredDocument, newIds) is { } referenceError)
        {
            throw new ReconcileException(referenceError);
        }
    }

    public ReconcileResult Apply(
        IEditingSession session,
        JsonObject desired,
        IReadOnlySet<Guid>? knownNewIds = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(desired);

        return session.EditOnSession(() =>
        {
            using (ReadSharedMediaFolders(session))
                return ApplyCore(session, desired, knownNewIds, keepIdsByName: KeepsIdsByName);
        }, cancellationToken);
    }

    // Read, merge, plan and mutate in one dispatch, so the live scene cannot change in between.
    public ReconcileResult ApplyFromCurrent(
        IEditingSession session,
        Func<JsonObject, (JsonObject Desired, IReadOnlySet<Guid>? KnownNewIds)> resolve,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(resolve);

        return ApplyFromCurrent(session, () => resolve(session.Documents.Read(session.Root)), DefaultHistoryName, cancellationToken);
    }

    // readFromFiles says the desired document was read from the scene's own files; see DocumentAdapter.Write. honorLocks false
    // lets the user's own reload change locked elements, which no agent edit may. written runs once the document is in the scene,
    // with what was changed, for what comes from the files and is no part of the document.
    internal ReconcileResult ApplyFromCurrent(
        IEditingSession session,
        Func<(JsonObject Desired, IReadOnlySet<Guid>? KnownNewIds)> resolve,
        string historyName,
        CancellationToken cancellationToken,
        bool readFromFiles = false,
        bool honorLocks = true,
        Action<ReconcilePlan>? written = null)
    {
        return session.EditOnSession(() =>
        {
            using (ReadSharedMediaFolders(session))
            {
                (JsonObject desired, IReadOnlySet<Guid>? knownNewIds) = resolve();
                return ApplyCore(
                    session, desired, knownNewIds, historyName: historyName, readFromFiles: readFromFiles, honorLocks: honorLocks,
                    written: written);
            }
        }, cancellationToken);
    }

    // Resolve, validate the change set and mutate in one dispatch, so a UI edit cannot slip between
    // the check and the write.
    public ReconcileResult ApplyValidated(
        IEditingSession session,
        Func<JsonObject, (JsonObject Desired, IReadOnlySet<Guid>? KnownNewIds)> resolve,
        Func<ReconcilePlan, ToolError?> validate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(resolve);
        ArgumentNullException.ThrowIfNull(validate);

        return session.EditOnSession(() =>
        {
            using (ReadSharedMediaFolders(session))
            {
                (JsonObject desired, IReadOnlySet<Guid>? knownNewIds) = resolve(session.Documents.Read(session.Root));
                return ApplyCore(session, desired, knownNewIds, validate);
            }
        }, cancellationToken);
    }

    private ReconcileResult ApplyCore(
        IEditingSession session,
        JsonObject desired,
        IReadOnlySet<Guid>? knownNewIds,
        Func<ReconcilePlan, ToolError?>? validate = null,
        string historyName = DefaultHistoryName,
        bool readFromFiles = false,
        bool honorLocks = true,
        bool keepIdsByName = false,
        Action<ReconcilePlan>? written = null)
    {
        JsonObject desiredDocument;
        ReconcilePlan plan;
        // What is read from the scene's own files is not new media, whatever an Element holds.
        bool splitsCompositions = SplitsCompositions && !readFromFiles;
        // Planning reads the times of the document, in the sandbox and where it checks them, and so does applying it.
        using (ReadAgentTimes())
        {
            desiredDocument = PrepareDesired(session, desired, readFromFiles);
            plan = PlanPrepared(session, desiredDocument, knownNewIds, honorLocks, keepIdsByName, splitsCompositions);
        }

        if (validate?.Invoke(plan) is { } error)
        {
            throw new ReconcileException(error);
        }

        Element[] affectedSuppressedElements = GetAffectedSuppressedElements(session.Root, plan);
        CompositionSplits splits = CompositionSplits.None;
        // Looked at before the write, to tell which pages the edit places.
        Dictionary<Guid, ClipBefore> clipsBefore = splitsCompositions && session.Root is Scene open ? ReadClips(open, plan) : [];
        List<DeclaredVariables> declared = [];
        session.History.ExecuteInTransaction(
            () =>
            {
                using (ReadAgentTimes())
                {
                    session.Documents.Write(session.Root, desiredDocument, readFromFiles);
                }
