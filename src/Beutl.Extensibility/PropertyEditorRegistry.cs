using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;

namespace Beutl.Extensibility;

// Where a PropertyEditorExtension registers its editors, once, in RegisterEditors.
public sealed class PropertyEditorRegistry
{
    private readonly List<PropertyEditorRegistration> _registrations = [];

    internal PropertyEditorRegistry(PropertyEditorExtension owner)
    {
        Owner = owner;
    }

    internal PropertyEditorExtension Owner { get; }

    internal IReadOnlyList<PropertyEditorRegistration> Registrations => _registrations;

    // An editor with the standard look for properties whose value type is exactly TValue; its control edits TEdit values.
    public void RegisterValue<TValue, TEdit>(
        Func<IPropertyAdapter<TValue>, IValueEditorContext<TEdit>> createContext,
        Func<IValueEditorControl<TEdit>> createControl,
        PropertyEditorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(createContext);
        ArgumentNullException.ThrowIfNull(createControl);
        Add(new PropertyEditorRegistration
        {
            ValueType = typeof(TValue),
            Tier = options?.Match is null ? PropertyEditorTier.Type : PropertyEditorTier.Match,
            Match = MatchFirst<TValue>(options?.Match),
            CreateContext = properties => properties[0] is IPropertyAdapter<TValue> property ? createContext(property) : null,
            CreateControl = (context, surface) => CreateSurfaceControl(options, context, surface) ?? (Control)createControl(),
            Connect = static (context, control) =>
            {
                if (control is IValueEditorControl<TEdit> valueControl && context is IValueEditorContext<TEdit> valueContext)
                    valueControl.Connect(valueContext);
            },
            IsStandard = true,
            HasListItemControl = options?.CreateListItemControl is not null,
            Owner = Owner,
        });
    }

    // An editor with its own context and control for properties whose value type is exactly TValue, in the panel and
    // where options gives it a control; elsewhere the next editor takes the property.
    public void Register<TValue, TContext>(
