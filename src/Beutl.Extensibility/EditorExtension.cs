using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using FluentAvalonia.UI.Controls;

namespace Beutl.Extensibility;

public abstract class EditorExtension : ViewExtension
{
    public abstract FilePickerFileType GetFilePickerFileType();

    /// <summary>Gets the editor icon as a FluentAvalonia 3 <see cref="FAIconSource"/>.</summary>
    /// <remarks>See docs/extension-authoring/avalonia-12-migration.md for the migration steps.</remarks>
    public abstract FAIconSource? GetIcon();

    public abstract bool TryCreateEditor(
        CoreObject obj,
        [NotNullWhen(true)] out Control? editor);

    /// <summary>
    /// Creates the editor context for <paramref name="obj"/>.
    /// </summary>
    /// <param name="obj">The object to open in the editor.</param>
    /// <param name="services">
    /// Host services the created context may need — e.g. <see cref="IEditorContextServices.ExtensionProvider"/>
    /// for querying other extensions. Owned by the composition root and passed in explicitly. An
    /// extension that needs nothing from the host may ignore it.
    /// </param>
    /// <param name="context">The created editor context, set when this returns <see langword="true"/>.</param>
    /// <returns><see langword="true"/> if a context was created for <paramref name="obj"/>.</returns>
