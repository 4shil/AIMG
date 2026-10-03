namespace Beutl.Extensibility;

/// <summary>
/// Offers tools to AI agents through the MCP servers that Beutl hosts.
/// </summary>
/// <remarks>
/// <para>
/// A tool runs where the agent calls it. In the live endpoint of a running Beutl editor,
/// <see cref="McpToolCall.EditorContext"/> is the editor. In the headless server that agents install
/// (<c>Beutl.AgentToolkit.Mcp</c>) there is no editor, so it is <see langword="null"/>; take what the tool
/// works on from its arguments, such as a folder to write to, and the same tool serves both. The headless server
/// loads the <see cref="McpToolExtension"/> types of the installed packages, and only those, when it starts. An
/// extension that cannot load there, for example because it needs UI types, is skipped and logged without
/// stopping the others; its tools are still listed by an editor that has loaded it.
/// </para>
/// <para>
/// Beutl lists each tool as <c>&lt;prefix&gt;.&lt;name&gt;</c>, where the prefix is the ID of the package that
/// holds the extension (<see cref="Extension.Name"/> for an extension that is not from a package), with every
/// character other than a letter, a digit, <c>_</c>, <c>-</c>, or <c>.</c> replaced by <c>_</c>. A name that
/// already starts with <c>&lt;prefix&gt;.</c> is listed as declared. The prefix is the same across versions of
/// a package, and extensions of different packages do not share names; if two tools still compose to one name, the
