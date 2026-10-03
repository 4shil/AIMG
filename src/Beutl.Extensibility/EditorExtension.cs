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

