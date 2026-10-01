namespace Beutl;

public static class CoreObjectExtensions
{
    // The property's value now and then each new one.
    public static IObservable<T> GetObservable<T>(this IProperty<T> property)
    {
        ArgumentNullException.ThrowIfNull(property);

        return new PropertyValueObservable<T>(property);
    }

    public static ICoreObject? FindById(this ICoreObject obj, Guid id, bool includeSelf = true)
    {
        return obj.Find(o => (o as ICoreObject)?.Id.Value == id, includeSelf) as ICoreObject;
    }

