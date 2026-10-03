using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Avalonia.Controls;

using Reactive.Bindings;

namespace Beutl.Extensibility;

/// <summary>Provides the settings and complete execution body for one output profile.</summary>
public interface IOutputContext : IDisposable, IJsonSerializable
{
    OutputExtension Extension { get; }

    CoreObject Object { get; }

    IReactiveProperty<string> Name { get; }

    /// <summary>Runs the complete output operation.</summary>
    /// <remarks>
    /// The returned task must not complete until all output I/O and cleanup have finished. Controls
    /// must request execution through the host-provided <see cref="IOutputExecutionController"/>
    /// instead of calling this method directly.
    /// </remarks>
    Task RunAsync(CancellationToken cancellationToken);
}

/// <summary>Controls host-admitted execution of an output profile.</summary>
