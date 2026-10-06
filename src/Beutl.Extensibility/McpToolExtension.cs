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
/// first is listed and the others are skipped and logged. <see cref="McpToolCall.Name"/> is the name
/// declared by <see cref="McpToolDefinition.Name"/>, without the prefix.
/// </para>
/// <para>
/// The host reads <see cref="Tools"/> whenever the set of loaded extensions changes, possibly from a
/// background thread, and copies the metadata, so return the same definitions on every read without
/// touching UI state.
/// </para>
/// <para>
/// <see cref="InvokeAsync"/> runs on the UI thread in the editor, so editor objects reachable from
/// <see cref="McpToolCall.EditorContext"/> can be used directly; in the headless server it runs on a thread
/// pool thread. Move long-running work off the UI thread. The package stays loaded until every running call
/// completes.
/// </para>
/// <para>
/// To hand media to the agent, write a standard file and return its path: WAV for audio, WebVTT for cue timings
/// such as captions, PNG for pictures, WebM for video. Beutl defines no format of its own for this. The agent places
/// the file with <c>apply_edit</c>, and an HTML clip reads it like any other file, so a voice extension can write a
/// WAV file and the WebVTT cues of its text, and a clip shows the captions in sync with the voice.
/// </para>
/// </remarks>
