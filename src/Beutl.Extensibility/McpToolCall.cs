using System.Text.Json;

namespace Beutl.Extensibility;

/// <summary>Carries one MCP tool call to <see cref="McpToolExtension.InvokeAsync"/>.</summary>
public sealed class McpToolCall
{
    public McpToolCall(
        string name,
        JsonElement arguments,
        IEditorContext? editorContext,
        IEditorContextServices services)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(services);
        if (arguments.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Tool arguments must be a JSON object.", nameof(arguments));
