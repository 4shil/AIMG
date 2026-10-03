using Avalonia.Controls;

namespace Beutl.Extensibility;

// One editor an extension registered; the host chooses among them by Tier, then by value type.
internal sealed class PropertyEditorRegistration
{
    // The value type the editor takes, a class or an interface; null for the other tiers.
    public Type? ValueType { get; init; }

    public PropertyEditorTier Tier { get; init; } = PropertyEditorTier.Type;

    // Picks the properties a match-tier registration takes from those left.
    public Func<IReadOnlyList<IPropertyAdapter>, IReadOnlyList<IPropertyAdapter>>? Match { get; init; }

