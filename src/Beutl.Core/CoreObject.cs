using System.Collections;
using System.ComponentModel;
using System.Text.Json.Nodes;
using Beutl.Serialization;

namespace Beutl;

public interface ICoreObject : INotifyPropertyChanged, INotifyDataErrorInfo, ICoreSerializable
{
    IProperty<Guid> Id { get; }

    IProperty<string> Name { get; }
}

public abstract partial class CoreObject : ICoreObject
{
    // Validation errors by property name.
    private Dictionary<string, string>? _errors;

    protected CoreObject()
    {
        RegisterOwnField(Id, nameof(Id));
        RegisterOwnField(Name, nameof(Name));
        Id.Value = Guid.NewGuid();
    }

    // Every object has these, so the constructor registers them without a scan. They raise no Edited.
    [Browsable(false)]
    public IProperty<Guid> Id { get; } = new ValueOnlyProperty<Guid>(Guid.Empty) { AffectsRender = false };

    [Browsable(false)]
    public IProperty<string> Name { get; } = new ValueOnlyProperty<string>(string.Empty) { AffectsRender = false };

    public Uri? Uri { get; set; }

    // Non-null while this object stands in for a file the serializer must not regenerate:
    // StoreToUri skips the source location and copies the raw text verbatim to any new one.
    internal SuppressedStorageSource? SuppressedStorageSource
    {
        get;
        set
        {
            bool wasSuppressed = field is not null;
            field = value;
            if (wasSuppressed != value is not null)
            {
                OnStorageSuppressionChanged();
            }
        }
    }

    // Called after SuppressedStorageSource changes between null and non-null.
    internal virtual void OnStorageSuppressionChanged()
    {
    }

    // The members of the JSON this object was read from that it did not read, usually ones that a newer
    // version of Beutl or of an extension wrote. Serializing the object writes them back after its own
    // members, so an older version keeps that data instead of dropping it on save.
    internal JsonObject? UnknownMembers { get; private set; }

    // Adds members to UnknownMembers; a member read again replaces the one kept before.
    internal void KeepUnknownMembers(JsonObject members)
    {
        if (UnknownMembers is null)
        {
            UnknownMembers = members;
            return;
        }

        foreach ((string key, JsonNode? node) in members)
        {
            UnknownMembers[key] = node?.DeepClone();
        }
    }

    private Dictionary<string, string> Errors => _errors ??= [];

    public bool HasErrors => _errors?.Count > 0;

    public event PropertyChangedEventHandler? PropertyChanged;

    public event EventHandler<DataErrorsChangedEventArgs>? ErrorsChanged;

    public IEnumerable GetErrors(string? propertyName)
    {
        if (_errors == null)
        {
            return Enumerable.Empty<string>();
        }

        if (string.IsNullOrEmpty(propertyName))
        {
            return _errors.Values;
        }
        else if (_errors.TryGetValue(propertyName, out string? message))
        {
            return Enumerable.Repeat(message, 1);
        }
        else
        {
            return Enumerable.Empty<string>();
        }
    }

    // Records the validation error of the property named name, or clears it when message is null.
    internal void SetPropertyError(string name, string? message)
    {
        if (message == null && _errors == null) return;

        bool oldHasErrors = HasErrors;
        string? oldError = _errors != null && _errors.TryGetValue(name, out string? v) ? v : null;
        if (message != null)
        {
            Errors[name] = message;
        }
        else
        {
            _errors!.Remove(name);
        }

        if (ErrorsChanged != null && oldError != message)
        {
