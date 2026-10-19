using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.Language;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.Editor.Services;

internal enum UndisplayableDataKind
{
    TypeNotFound,
    DeserializationFailed,
    UnmigratedLegacyContent,
    UnknownMembers,
    UnknownAnimations,
    UnknownExpressions,
    LossyEasing,
    DroppedValue,
}

internal sealed record UndisplayableDataEntry
{
    private static readonly JsonSerializerOptions s_indented = new() { WriteIndented = true };

    public Scene? Scene { get; init; }
    public Element? Element { get; init; }
    public CoreObject? TargetObject { get; init; }
    public CoreObject? PropertyOwner { get; init; }
    public string? PropertyName { get; init; }
    public ElementEdge? TransitionEdge { get; init; }
    public GraphModel? RootGraph { get; init; }
    public GraphModel? ContainingGraph { get; init; }
    public GraphNode? GraphNode { get; init; }
    public IKeyFrameAnimation? Animation { get; init; }
    public KeyFrame? KeyFrame { get; init; }
    public TimelineLayer? Layer { get; init; }
    public SceneMarker? Marker { get; init; }
    public required string Breadcrumb { get; init; }
    public required UndisplayableDataKind Kind { get; init; }
    public string? TypeName { get; init; }
    public IReadOnlyList<string> UnknownKeys { get; init; } = [];
    public string? ErrorMessage { get; init; }
    public string? SourceFilePath { get; init; }
    public bool IsRecoveryProtected { get; init; }
    public bool IsUnreadableElement { get; init; }
    public bool IsLegacyNodeTree { get; init; }
    public JsonNode? Json { get; init; }
    public byte[]? OriginalFile { get; init; }

    public bool HasPreview => Json is not null || OriginalFile is not null || Kind == UndisplayableDataKind.LossyEasing;

    public static string GetKindLabel(UndisplayableDataKind kind, bool unreadable = false, bool? legacyNodeTree = null)
        => kind switch
        {
            UndisplayableDataKind.TypeNotFound => UndisplayableDataStrings.TypeNotFound,
            UndisplayableDataKind.DeserializationFailed => unreadable
                ? UndisplayableDataStrings.UnreadableElement : UndisplayableDataStrings.DeserializationFailed,
            UndisplayableDataKind.UnmigratedLegacyContent => legacyNodeTree switch
            {
                true => UndisplayableDataStrings.LegacyNodeTree,
                false => UndisplayableDataStrings.LegacyOperator,
                null => UndisplayableDataStrings.LegacyContent,
            },
            UndisplayableDataKind.UnknownMembers => UndisplayableDataStrings.UnknownMembers,
            UndisplayableDataKind.UnknownAnimations => UndisplayableDataStrings.UnknownAnimations,
            UndisplayableDataKind.UnknownExpressions => UndisplayableDataStrings.UnknownExpressions,
            UndisplayableDataKind.LossyEasing => UndisplayableDataStrings.LossyEasing,
            _ => UndisplayableDataStrings.DroppedValue,
        };

    public string GetPreview()
    {
        if (OriginalFile is { } bytes)
        {
            string text = RecoveredElementJsonScanner.DecodeRecoveryMetadata(bytes);
            return RecoveredElementJsonScanner.TryParseTopLevelObject(text)?.ToJsonString(s_indented) ?? text;
        }

        return Json?.ToJsonString(s_indented) ?? "null";
    }
}

internal static class UndisplayableDataScanner
{
    public static IReadOnlyList<UndisplayableDataEntry> Scan(Project project, Scene? currentScene = null)
    {
        var entries = new List<UndisplayableDataEntry>();
        var scenes = project.Items.OfType<Scene>().ToArray();
        if (currentScene is not null && scenes.Contains(currentScene))
            ScanScene(currentScene, project, entries);

        foreach (Scene scene in scenes)
        {
            if (!ReferenceEquals(scene, currentScene))
                ScanScene(scene, project, entries);
        }

        foreach (ProjectItem item in project.Items)
        {
            if (item is not Scene)
                VisitObjectGraph(item, project, scene: null, element: null, (visit, issue) => entries.Add(CreateEntry(visit, issue, project, scene: null)));
        }

        ReportDirectObjectIssues(project, project, scene: null, entries);
        return entries;
    }

    public static IReadOnlyList<UndisplayableDataEntry> Scan(Scene scene)
    {
        var entries = new List<UndisplayableDataEntry>();
        ScanScene(scene, scene.FindHierarchicalParent<Project>(), entries);
        return entries;
    }

    // The timeline only needs counts. It does not build breadcrumbs, detail rows or JSON previews.
    public static IReadOnlyDictionary<UndisplayableDataKind, int> CountIssues(Element element)
    {
        Dictionary<UndisplayableDataKind, int>? counts = null;
        VisitObjectGraph(element, project: null, element.FindHierarchicalParent<Scene>(), element, (_, issue) =>
        {
            counts ??= new();
            counts[issue.Kind] = counts.GetValueOrDefault(issue.Kind) + 1;
        });
        return counts is not null ? counts : System.Collections.ObjectModel.ReadOnlyDictionary<UndisplayableDataKind, int>.Empty;
    }

    private static void ScanScene(Scene scene, Project? project, List<UndisplayableDataEntry> entries)
    {
        ReportDirectObjectIssues(scene, project, scene, entries);
        foreach (TimelineLayer layer in scene.Layers)
            VisitObjectGraph(layer, project, scene, element: null, (visit, issue) => entries.Add(CreateEntry(visit, issue, project, scene)));

        foreach (SceneMarker marker in scene.Markers)
            VisitObjectGraph(marker, project, scene, element: null, (visit, issue) => entries.Add(CreateEntry(visit, issue, project, scene)));

        foreach (SceneInput input in scene.Inputs)
            VisitObjectGraph(input, project, scene, element: null, (visit, issue) => entries.Add(CreateEntry(visit, issue, project, scene)));

        foreach (Element element in scene.Children)
            VisitObjectGraph(element, project, scene, element, (visit, issue) => entries.Add(CreateEntry(visit, issue, project, scene)));
    }

    private static void ReportDirectObjectIssues(CoreObject obj, Project? project, Scene? scene, List<UndisplayableDataEntry> entries)
    {
        var visit = new CoreSerializationVisit(obj, null, null, null, null);
        if (obj is IFallback fallback)
        {
            entries.Add(CreateEntry(visit, FallbackIssue(fallback), project, scene));
            return;
        }

        if (obj.UnknownMembers is { Count: > 0 } members)
            entries.Add(CreateEntry(visit, new(UndisplayableDataKind.UnknownMembers, Json: members), project, scene));
    }

    private static void VisitObjectGraph(
        CoreObject root,
        Project? project,
        Scene? scene,
        Element? element,
        Action<CoreSerializationVisit, Issue> report)
    {
        HashSet<object>? reported = null;
        Dictionary<CoreObject, CoreSerializationVisit>? recoveryLocations = element is { IsRecoveryProtected: true }
            ? new(ReferenceEqualityComparer.Instance)
            : null;
        CoreSerializer.Visit(root, visit =>
        {
            if (CrossedOwnershipBoundary(visit, root, scene, element))
                return CoreSerializationVisitAction.SkipChildren;

            if (recoveryLocations is not null && visit.Value is CoreObject core)
                recoveryLocations.TryAdd(core, visit);

            if (visit.Value is IFallback fallback)
            {
                if (FirstReport(fallback)) report(visit, FallbackIssue(fallback));
            }
            else if (visit.Value is CoreObject obj)
            {
                JsonObject? members = obj.UnknownMembers;
                JsonObject? animations = (obj as EngineObject)?.UnknownAnimations;
                JsonObject? expressions = (obj as EngineObject)?.UnknownExpressions;
                bool lossy = obj is KeyFrame { HasLossyEasing: true };
                if ((members is { Count: > 0 } || animations is { Count: > 0 } || expressions is { Count: > 0 } || lossy)
                    && FirstReport(obj))
                {
                    if (members is { Count: > 0 }) report(visit, new(UndisplayableDataKind.UnknownMembers, Json: members));
                    if (animations is { Count: > 0 }) report(visit, new(UndisplayableDataKind.UnknownAnimations, Json: animations));
                    if (expressions is { Count: > 0 }) report(visit, new(UndisplayableDataKind.UnknownExpressions, Json: expressions));
                    if (lossy) report(visit, EasingIssue((KeyFrame)obj));
                }
            }

            return CoreSerializationVisitAction.Continue;
        });

        if (element is { IsRecoveryProtected: true } && recoveryLocations is not null)
        {
            ReportRecovery(element, recoveryLocations, report);
        }

        bool FirstReport(object value) => (reported ??= new(ReferenceEqualityComparer.Instance)).Add(value);
    }

    // Reference properties (such as SceneDrawable.ReferencedScene or BrushPresenter.Target) serialize their
    // target object directly, so CoreSerializer.Visit would otherwise walk across ownership boundaries.
    // Prune foreign targets before they or their descendants are visited so each issue is reported only
    // under its real owner and bounce-back references never mark local descendants visited early.
    private static bool CrossedOwnershipBoundary(CoreSerializationVisit visit, CoreObject root, Scene? scene, Element? element)
    {
        if (ReferenceEquals(visit.Value, root))
            return false;

        if (visit.Value is Scene or Element or Project)
            return true;

        if (visit.Value is IHierarchical hierarchical)
        {
            if (element is not null
                && hierarchical.FindHierarchicalParent<Element>(includeSelf: true) is { } ownerElement
                && !ReferenceEquals(ownerElement, element))
            {
                return true;
            }

            if (scene is not null
                && hierarchical.FindHierarchicalParent<Scene>(includeSelf: true) is { } ownerScene
                && !ReferenceEquals(ownerScene, scene))
            {
                return true;
            }
        }

        return false;
    }

    private static void ReportRecovery(
        Element element,
        Dictionary<CoreObject, CoreSerializationVisit> locations,
        Action<CoreSerializationVisit, Issue> report)
    {
        if (element.SuppressedStorageSource is not { } source) return;

        var incidentsByOwner = (source.RecoveryIncidents ?? []).ToLookup(incident =>
            incident.Owner is { } reference && reference.TryGetTarget(out var owner) ? owner : null,
            ReferenceEqualityComparer.Instance);
        CoreSerializationVisit elementVisit = locations[element];
        HashSet<CoreObject>? saved = null;

