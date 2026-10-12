using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Logging;

using Beutl.Extensibility;
using Beutl.Reactive;

namespace Beutl.Controls.PropertyEditors;

// The parts, pseudo-classes and text box handling of Vector2Editor, Vector3Editor and Vector4Editor, by component
// index. The derived editors set Values, which holds the values behind the text boxes.
public abstract class VectorEditorBase : PropertyEditor
{
    private static readonly string[] s_textBoxNames =
        ["PART_InnerFirstTextBox", "PART_InnerSecondTextBox", "PART_InnerThirdTextBox", "PART_InnerFourthTextBox"];

    private static readonly string[] s_headerNames =
        ["PART_HeaderFirstTextBlock", "PART_HeaderSecondTextBlock", "PART_HeaderThirdTextBlock"];

    private static readonly string[] s_focusPseudoClasses =
        [":focus-1st-textbox", ":focus-2nd-textbox", ":focus-3rd-textbox", ":focus-4th-textbox"];

    private const string FocusAnyTextBox = ":focus-any-textbox";
    private const string BorderPointerOver = ":border-pointerover";
    private const string Uniform = ":uniform";
    private const string ScrubBox = "scrub-box";

    private readonly CompositeDisposable _disposables = [];
    private readonly DirectPropertyBase<string>[] _textProperties;
    private readonly string[] _texts;
    private readonly StyledProperty<bool> _isUniformProperty;
    private readonly TextBox?[] _textBoxes;
    private readonly TextBlock?[] _componentHeaders;
    private Border? _backgroundBorder;
    private Border? _fieldBorder;
    private VectorFieldPanel? _fieldPanel;
    private VectorLetters? _letters;
    private TextBlock? _header;
    private readonly NumberBoxDrag _boxDrag;
    private readonly NumberBoxDrag _headerDrag;
    private Control? _editSource;
    // Whether the user changed a value since a box took the focus.
    private bool _edited;
    private (RoutedEventArgs Args, int EditedComponents, bool IsUnderlyingEdit)? _valueChange;

    private bool IsRelativeEdit => _editSource is not TextBox;

    // With componentHeaders, each component has a header that scrubs that component alone; otherwise only the
    // editor's header scrubs, and it scrubs every component.
    private protected VectorEditorBase(
        DirectPropertyBase<string>[] textProperties, StyledProperty<bool> isUniformProperty, bool componentHeaders)
    {
        _textProperties = textProperties;
        _texts = new string[textProperties.Length];
        Array.Fill(_texts, string.Empty);
        _isUniformProperty = isUniformProperty;
        _textBoxes = new TextBox?[textProperties.Length];
        _componentHeaders = componentHeaders ? new TextBlock?[textProperties.Length] : [];
        _boxDrag = new NumberBoxDrag(
            this,
            began: () => Values!.Snapshot(),
            scrub: ScrubBoxComponent,
            ended: () => Values!.RaiseConfirmedIfChanged(),
            clicked: box =>
            {
                if (box is TextBox textBox && textBox.Focus())
                    textBox.SelectAll();
            },
            // A press on a box being edited, or on a value that does not parse, goes to the text box.
            canArm: box => !box.IsKeyboardFocusWithin && !DataValidationErrors.GetHasErrors(this),
            left: () => IsPointerOverChanged(false),
            origin: this);
        _headerDrag = new NumberBoxDrag(
            this,
            began: () => Values!.Snapshot(),
            scrub: ScrubFromHeader,
            ended: () => Values!.RaiseConfirmedIfChanged(),
            canArm: _ => !DataValidationErrors.GetHasErrors(this),
            left: () => IsPointerOverChanged(false),
            origin: this,
            beginOnPress: true);
    }

    internal override bool EditsNumbers => true;

    // One number can stand for all of them, and two fit beside a short name.
    internal override double? SharedValueWidth => IsUniformValue ? NumberWidth : _textBoxes.Length == 2 ? PairWidth : null;

    // What each number is called, or null until the theme or the context names it.
    internal string?[] Letters
        => [.. new[]
        {
            Vector4Editor.FirstHeaderProperty, Vector4Editor.SecondHeaderProperty,
            Vector4Editor.ThirdHeaderProperty, Vector4Editor.FourthHeaderProperty,
        }.Take(_textBoxes.Length).Select(GetValue)];

    private protected VectorValues? Values { get; init; }

    internal bool IsUniformValue => GetValue(_isUniformProperty);

    internal ITuple? HapticReferenceValues { get; set; }

    // Whether the numbers are a place, so that a drag of a field's name moves it in two dimensions. That of any other name
    // changes all of the numbers alike.
    internal bool IsPoint
    {
        get;
        set
        {
            field = value;
            UpdateHeaderCursor();
        }
    }

    // Whether the numbers are the corners of a box, for which a table has marks in place of letters.
    internal bool MarksCorners { get; set; }

    // The numbers that differ between the things the editor stands for, by their bits.
    internal int MixedNumbers
    {
        get;
        set
        {
            if (field == value) return;

            field = value;
            _fieldPanel?.UpdateNumbers();
        }
    }

    // The numbers of a field that a press or a drag would change where the pointer is, by their bits.
    internal int LitNumbers { get; private set; }

    // The number of a field whose text is being edited, or -1.
    internal int EditedNumber => Array.FindIndex(_textBoxes, textBox => textBox?.IsKeyboardFocusWithin == true);

    // What the numbers of a field that light up are called, which nothing says at rest.
    internal string? LitNames
    {
        get
        {
            int numbers = EditedNumber is >= 0 and int edited ? 1 << edited : LitNumbers;
            return numbers == 0 ? null : string.Join(' ', Letters.Where((_, i) => (numbers & (1 << i)) != 0));
        }
    }

    // A field takes a list of numbers in any of its boxes.
    internal bool TakesSeveralNumbers => EditorStyle == PropertyEditorStyle.Field;

    // The decimals of a field's numbers at rest, which they give up while they do not fit.
    internal int DecimalsAtRest
    {
        get;
        set
        {
            if (field == value) return;

            field = value;
            if (EditorStyle != PropertyEditorStyle.Field) return;

            for (int i = 0; i < _textBoxes.Length; i++)
            {
                // What is being typed stays, although other text in it leaves the rest more or less room.
                if (!IsTextBoxFocused(i)) Values?.FormatText(i, focused: false);
            }
        }
    } = NumberEditorHelper.ShortDecimals;

    private int NumbersOfHeader => IsPoint && !IsUniformValue ? 0b11 : (1 << _textBoxes.Length) - 1;

    internal string TextAtRest(int index, int decimals) => Values?.TextAtRest(index, decimals) ?? _texts[index];

    // Where the numbers of a field with three or four stand, which its letters stand above.
    internal TableRow? FieldRow
    {
        get;
        set
        {
            if (field == value) return;

            field = value;
            _letters?.InvalidateVisual();
        }
    }

    internal string GetText(int index) => _texts[index];

    internal void SetText(int index, string value)
    {
        // A text being typed that is no number yet, such as "-", stays while the value follows the playhead.
        if (_textBoxes[index] is { IsKeyboardFocusWithin: true } box && Values?.IsValid(box.Text) == false) return;

        if (_editSource == null || _editSource != _textBoxes[index])
        {
            // The text is the editor's own unless an edit already holds the source.
            using var edit = new PropertyEditorEditScope(ref _editSource, _editSource ?? this);
            using var selection = new WholeTextSelection(_textBoxes[index]);
            SetAndRaise(_textProperties[index], ref _texts[index], value);
        }
    }

    internal bool IsTextBoxFocused(int index)
        => index >= 0 && index < _textBoxes.Length && _textBoxes[index]?.IsFocused == true;

    internal void MarkEdited() => _edited = true;

    internal void RaiseValueChanged(RoutedEventArgs args, int editedComponents, bool isUnderlyingEdit = false)
    {
        MarkEdited();
        var previous = _valueChange;
        _valueChange = (args, editedComponents, isUnderlyingEdit);
        try
        {
            RaiseEvent(args);
        }
        finally
        {
            _valueChange = previous;
        }
    }

    internal bool SetComponent<T>(DirectPropertyBase<T> property, ref T field, T value)
        => SetAndRaise(property, ref field, value);

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        _disposables.Clear();
        base.OnApplyTemplate(e);
        _textBoxes[0] = e.NameScope.Get<TextBox>(s_textBoxNames[0]);
        for (int i = 1; i < _textBoxes.Length; i++)
            _textBoxes[i] = e.NameScope.Find<TextBox>(s_textBoxNames[i]);

        for (int i = 0; i < _componentHeaders.Length; i++)
            _componentHeaders[i] = e.NameScope.Find<TextBlock>(s_headerNames[i]);

        _backgroundBorder = e.NameScope.Find<Border>("PART_BackgroundBorder");
        _fieldBorder = e.NameScope.Find<Border>("FieldBorder");
        _fieldPanel = e.NameScope.Find<VectorFieldPanel>("PART_FieldPanel");
        _letters = e.NameScope.Find<VectorLetters>("PART_Letters");
        FieldRow = null;
        DecimalsAtRest = NumberEditorHelper.ShortDecimals;
        _header = e.NameScope.Find<TextBlock>("PART_HeaderTextBlock");
        LitNumbers = 0;
        UpdateJoins();
        UpdateNumberNames();

        foreach (TextBox? textBox in _textBoxes)
        {
            if (textBox == null) continue;
            textBox.AddDisposableHandler(GotFocusEvent, OnInnerTextBoxFocusChanged).DisposeWith(_disposables);
            textBox.AddDisposableHandler(LostFocusEvent, OnInnerTextBoxFocusChanged).DisposeWith(_disposables);
            textBox.GetObservable(IsPointerOverProperty).Subscribe(IsPointerOverChanged).DisposeWith(_disposables);
        }

        foreach (TextBlock? header in _componentHeaders)
            header?.GetObservable(IsPointerOverProperty).Subscribe(IsPointerOverChanged).DisposeWith(_disposables);

        _backgroundBorder?.GetObservable(IsPointerOverProperty).Subscribe(IsPointerOverChanged).DisposeWith(_disposables);

        if (Values is not { } values) return;

        values.FormatTexts();

        foreach (TextBox? textBox in _textBoxes)
        {
            if (textBox == null) continue;
            textBox.AddDisposableHandler(GotFocusEvent, OnInnerTextBoxGotFocus).DisposeWith(_disposables);
            textBox.AddDisposableHandler(LostFocusEvent, OnInnerTextBoxLostFocus).DisposeWith(_disposables);
            textBox.GetPropertyChangedObservable(TextBox.TextProperty)
                .Subscribe(change =>
                {
                    if (change is AvaloniaPropertyChangedEventArgs<string> args && args.Sender is TextBox sender)
                        OnInnerTextBoxTextChanged(sender, args.NewValue.GetValueOrDefault(), args.OldValue.GetValueOrDefault());
                })
                .DisposeWith(_disposables);
            textBox.AddDisposableHandler(PointerWheelChangedEvent, OnInnerTextBoxPointerWheelChanged, RoutingStrategies.Tunnel)
                .DisposeWith(_disposables);
            textBox.AddDisposableHandler(TextInputEvent, OnInnerTextBoxTextInput, RoutingStrategies.Tunnel)
                .DisposeWith(_disposables);
            textBox.AddDisposableHandler(TextBox.PastingFromClipboardEvent, OnInnerTextBoxPasting)
                .DisposeWith(_disposables);
        }

        RoutingStrategies headerRoutes = _componentHeaders.Length > 0
            ? RoutingStrategies.Tunnel
            : RoutingStrategies.Direct | RoutingStrategies.Bubble;
        foreach (TextBlock? header in _componentHeaders)
            _headerDrag.SubscribeHeader(header, _disposables, headerRoutes);

        _headerDrag.SubscribeHeader(_header, _disposables, headerRoutes);
        UpdateHeaderCursor();
