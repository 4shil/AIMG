using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using FluentAvalonia.UI.Controls;
using Reactive.Bindings;

namespace Beutl.Extensibility;

public interface IToolContext : IDisposable, IJsonSerializable, IServiceProvider
{
    ToolTabExtension Extension { get; }

    IReactiveProperty<bool> IsSelected { get; }

    /// <summary>Gets the per-instance text shown on the tool's dock tab.</summary>
    /// <remarks>
    /// Update it on the UI thread when the tab identity changes. Unlike
    /// <see cref="ToolTabExtension.Header"/>, this title belongs to one instance.
    /// </remarks>
    IReadOnlyReactiveProperty<string> Header { get; }
}

