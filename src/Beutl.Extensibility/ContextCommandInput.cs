using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace Beutl.Extensibility;

/// <summary>
/// Describes which parts of the UI accept typed text so that plain-key context command gestures
/// (for example <c>Space</c>, <c>J</c>, <c>K</c>, <c>L</c>, <c>M</c>) are not treated as shortcuts while the
/// user is typing into them.
/// </summary>
public static partial class ContextCommandInput
{
