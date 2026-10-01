using System.Reflection;
using System.Runtime.CompilerServices;

namespace Beutl;

// The IProperty members of a type, which ScanProperties<T>() registers in the order the type declares them.
public abstract partial class CoreObject : IChildObjectSource
{
    // The members ScanPropertiesCore reads, found once per type rather than for each object.
    private static readonly ConditionalWeakTable<Type, ScannedMember[]> s_scannedMembers = [];
    private List<IProperty>? _properties;

    public virtual IReadOnlyList<IProperty> Properties => RegisteredProperties;

    /// <summary>Raised once when a property is added to this object's registry.</summary>
    /// <remarks>
    /// Dynamic properties must have their name, attributes and owner set before registration. Registration is
    /// permanent: a property is never removed from the registry, so there is no matching removal event.
    /// </remarks>
    public event EventHandler<IProperty>? PropertyRegistered;

    // The properties registered here, whatever a derived type shows as Properties.
    internal IReadOnlyList<IProperty> RegisteredProperties => (IReadOnlyList<IProperty>?)_properties ?? [];

    // ChildObjects goes on from each property to its value and keyframes.
    IEnumerable<object?> IChildObjectSource.GetChildObjects() => Properties;

    protected virtual IEnumerable<IProperty> ScanPropertiesCore<T>() where T : CoreObject
    {
        var type = typeof(T);
        ScannedMember[] members = s_scannedMembers.GetValue(type, static type =>
        [
            .. type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Where(info => typeof(IProperty).IsAssignableFrom(info.PropertyType))
                .Select(info => new ScannedMember(
                    info.Name,
                    PropertyReflectionCache.GetOrCreateAccessor(type, info),
