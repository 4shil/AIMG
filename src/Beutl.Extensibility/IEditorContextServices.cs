using System.Diagnostics.CodeAnalysis;

namespace Beutl.Extensibility;

/// <summary>
/// Host services supplied to <see cref="EditorExtension.TryCreateContext"/> so a created
/// <see cref="IEditorContext"/> can reach host capabilities. The host owns the instance and
/// passes it in explicitly; an extension that needs nothing from the host may ignore it.
/// </summary>
public interface IEditorContextServices
{
    /// <summary>
    /// Gets the host's metadata and lease provider for querying other registered extensions.
    /// Executable extension instances must not be retained beyond their lease.
    /// </summary>
    IExtensionProvider ExtensionProvider { get; }

    /// <summary>
    /// Resolves a host-provided service of type <typeparamref name="T"/> by type. This is the
    /// escape hatch for capabilities that live downstream of <c>Beutl.Extensibility</c> (for example
