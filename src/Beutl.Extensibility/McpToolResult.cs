using System.Text.Json;

namespace Beutl.Extensibility;

/// <summary>The result of one MCP tool call.</summary>
public sealed class McpToolResult
{
    /// <param name="content">The content blocks returned to the agent.</param>
    /// <param name="structuredContent">An optional JSON object that clients can parse directly.</param>
    /// <param name="isError">Whether the call failed in a way the agent should see and act on.</param>
    public McpToolResult(
        IEnumerable<McpToolContent> content,
        JsonElement? structuredContent = null,
        bool isError = false)
    {
        ArgumentNullException.ThrowIfNull(content);
        McpToolContent[] blocks = content.ToArray();
        if (blocks.Any(block => block is null))
            throw new ArgumentException("Content cannot contain null.", nameof(content));
        if (structuredContent is { ValueKind: not JsonValueKind.Object })
        {
            throw new ArgumentException(
                "Structured content must be a JSON object.",
                nameof(structuredContent));
        }

        Content = Array.AsReadOnly(blocks);
        StructuredContent = structuredContent?.Clone();
        IsError = isError;
    }
