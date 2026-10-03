using System.Reactive;
using System.Runtime.InteropServices;
using Avalonia.Input;

namespace Beutl.Extensibility;

// CanExecute の判定が状態変化に応じて変わる場合に実装する optional インターフェース。
// CommandPalette はスナップショット中のハンドラーが提供する CanExecuteChanged を購読し、
// 通知を受け取った時点でフィルタ結果を再評価する。
public interface IContextCommandStateNotifier
{
    IObservable<Unit> CanExecuteChanged { get; }
}

/// <summary>
/// Optional interface for a ViewExtension whose <see cref="ContextCommandScope.Extension"/> commands become
/// available or unavailable as the active editor's state changes (its playhead, its selection, ...).
/// The extension is shared by every editor, so the command palette passes the editor it evaluates the
/// commands against, and re-evaluates them while it is open each time the returned sequence signals.
/// </summary>
public interface IContextCommandEditorStateNotifier
{
    /// <summary>
    /// Returns a sequence that signals when <see cref="ContextCommandDefinition.CanExecute"/> may have changed
    /// for <paramref name="editorContext"/>. It may signal on any thread and as often as every frame.
    /// </summary>
    IObservable<Unit> GetCanExecuteChanged(IEditorContext editorContext);
}

public class ContextCommandExecution
{
    public ContextCommandExecution(string commandId)
    {
        CommandId = commandId;
    }

    public string CommandId { get; }

    public KeyEventArgs? KeyEventArgs { get; set; }

    /// <summary>Gets the active editor, if one was selected when the command was invoked.</summary>
    public IEditorContext? EditorContext { get; init; }

    /// <summary>Gets host services supplied by the command palette.</summary>
    public IEditorContextServices? Services { get; init; }

    /// <summary>
    /// Gets the command palette's input and selection UI. This is null for keyboard invocations.
    /// Await each request and stop the operation when it returns null (the user cancelled).
    /// </summary>
    public IContextCommandInteraction? Interaction { get; init; }

    /// <summary>Gets a token cancelled when the user dismisses the interactive command.</summary>
    public CancellationToken CancellationToken { get; init; }

    /// <summary>
    /// Whether the triggering key event came from a text-entry control (a <c>TextBox</c>, a terminal, ...).
    /// Handlers bound to plain keys should not run in that case so the keystroke is typed instead.
    /// See <see cref="ContextCommandInput"/>.
    /// </summary>
    public bool IsFromTextInput => ContextCommandInput.IsFromTextInput(KeyEventArgs);
}

