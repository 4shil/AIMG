using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Beutl.Agents;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AgentTab.GenerativeUi;
using FluentIcons.Avalonia.Fluent;
using FluentIcons.Common;
using AvaloniaFontFamily = Avalonia.Media.FontFamily;

namespace Beutl.Editor.Components.AgentTab.Views;

// One field of a form card: its label, help and input, and the inline error Submit shows when the field cannot be sent.
internal abstract class AgentFormFieldEditor
{
    private readonly TextBlock _error = new()
    {
        Name = "FormFieldError",
        FontSize = 11.5,
        TextWrapping = TextWrapping.Wrap,
        IsVisible = false
    };

    protected AgentFormFieldEditor(AgentUiFormField field)
    {
        Field = field;
        _error.Bind(TextBlock.ForegroundProperty, _error.GetResourceObservable("SystemFillColorCriticalBrush"));
    }

    public AgentUiFormField Field { get; }
    public StackPanel Root { get; private set; } = null!;
    public string? Error => _error.IsVisible ? _error.Text : null;

    // The answer as the agent gets it, or null when the field is not answered.
    public abstract JsonNode? GetValue();

    public virtual bool HasAnswer => GetValue() is not null;

    public bool Validate()
    {
        string? error = GetValidationError();
        _error.Text = error;
        _error.IsVisible = error is not null;
        return error is null;
    }

    public abstract void FocusInput();

    public virtual void Attach(Control host)
    {
    }

    public virtual void Detach()
    {
    }

    public virtual Task LoadImagesAsync(string? projectDirectory, CancellationToken ct) => Task.CompletedTask;

    public static AgentFormFieldEditor Create(AgentUiFormField field, AgentUiSurfaceServices services) => field switch
    {
        AgentUiChoiceField choice => new AgentFormChoiceEditor(choice),
        AgentUiNumberField number => new AgentFormNumberEditor(number),
        AgentUiColorField color => new AgentFormColorEditor(color),
        AgentUiPaletteField palette => new AgentFormPaletteEditor(palette),
        AgentUiDurationField duration => new AgentFormDurationEditor(duration, services),
        AgentUiFontField font => new AgentFormFontEditor(font),
        AgentUiToggleField toggle => new AgentFormToggleEditor(toggle),
        AgentUiTextField text => new AgentFormTextEditor(text),
        _ => throw new ArgumentOutOfRangeException(nameof(field), field.GetType().Name, "Unsupported form field.")
    };

    public static Border CreateSwatch(uint argb, double size)
    {
        var swatch = new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(Math.Max(2, size / 5)),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Color.FromUInt32(argb)),
            VerticalAlignment = VerticalAlignment.Center
        };
        swatch.Bind(Border.BorderBrushProperty, swatch.GetResourceObservable("ControlStrongStrokeColorDefaultBrush"));
        return swatch;
    }

    protected virtual string? GetValidationError()
        => Field.Required && !HasAnswer ? AgentStrings.SurfaceFormRequiredError : null;

    // A changed answer takes its error away until the next Submit.
    protected void ClearError() => _error.IsVisible = false;

    // TextChanged is raised after the dispatcher runs, which could clear an error that a Submit just after the edit showed.
    protected void ClearErrorOnTextChange(TextBox box)
        => box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty)
                ClearError();
        };

    private Control? _helpTarget;

    // The label and help to the left of a small input, such as a switch.
    protected void BuildBeside(Control input)
    {
        Root = new StackPanel { Name = "FormField", Spacing = 4 };
        AutomationProperties.SetName(Root, Field.Label);
        var text = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        AddLabel(text);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        row.Children.Add(text);
        input.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(input, Field.Label);
        SetHelp(input);
        Grid.SetColumn(input, 1);
        row.Children.Add(input);
        Root.Children.Add(row);
        Root.Children.Add(_error);
    }

    protected void Build(Control input)
    {
        Root = new StackPanel { Name = "FormField", Spacing = 4 };
        AutomationProperties.SetName(Root, Field.Label);
        AddLabel(Root);
        AutomationProperties.SetName(input, Field.Label);
        SetHelp(input);
        Root.Children.Add(input);
        Root.Children.Add(_error);
    }

    // The info glyph shows the help to a pointer; the input and every control in it that takes focus carry it too, so
    // keyboard and screen reader users reach it from whichever part of the field they focus.
    private void SetHelp(Control input)
    {
        _helpTarget = input;
        ApplyHelp();
    }

    // Call again after adding controls to the input, such as a palette's swatches.
    protected void ApplyHelp()
    {
        if (_helpTarget is not { } input || string.IsNullOrWhiteSpace(Field.Help))
            return;
        AutomationProperties.SetHelpText(input, Field.Help);
        foreach (Control control in input.GetLogicalDescendants().OfType<Control>())
        {
            if (control.Focusable)
                AutomationProperties.SetHelpText(control, Field.Help);
        }
    }

    // The label, with the help behind an info glyph at its end rather than a line of its own.
    private void AddLabel(Panel panel)
    {
        var label = new TextBlock
        {
            Name = "FormFieldLabel",
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Inlines = [new Run(Field.Required ? Field.Label + " *" : Field.Label)]
        };
        if (!string.IsNullOrWhiteSpace(Field.Help))
        {
            Control glyph = AgentCardChrome.InfoGlyph(Field.Help);
            glyph.Margin = new Thickness(4, 0, 0, -2);
            label.Inlines.Add(new InlineUIContainer(glyph));
        }
        panel.Children.Add(label);
    }
}

// Options as toggle chips, each with an optional image, color swatch or aspect-ratio chip.
internal sealed class AgentFormChoiceEditor : AgentFormFieldEditor
{
    private const int PreviewDecodeWidth = 320;
    private const int PreviewDecodeHeight = 180;
    private readonly AgentUiChoiceField _field;
    private readonly ToggleButton[] _buttons;
    private readonly Dictionary<int, (Image Image, Control Placeholder)> _previews = [];
    private bool _updating;

    public AgentFormChoiceEditor(AgentUiChoiceField field) : base(field)
    {
        _field = field;
        var panel = new WrapPanel { ItemSpacing = 6, LineSpacing = 6 };
        _buttons = new ToggleButton[field.Options.Count];
        for (int i = 0; i < field.Options.Count; i++)
        {
            AgentUiChoiceOption option = field.Options[i];
            var button = new ToggleButton
            {
                Name = "FormChoiceOption",
                Padding = option.Image is null ? new Thickness(9, 5) : new Thickness(5, 5, 5, 6),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                IsChecked = field.Default?.Contains(option.Id) == true,
                Content = CreateContent(option, i)
            };
            // The quiet outline shows a choice is interactive even before hovering.
            AgentCardChrome.UseQuietActionTheme(button);
            AutomationProperties.SetName(button, option.Label);
            int index = i;
            button.IsCheckedChanged += (_, _) => OnCheckedChanged(index);
            _buttons[i] = button;
            panel.Children.Add(button);
        }
        Build(panel);
    }

    internal IReadOnlyList<ToggleButton> OptionButtons => _buttons;
    internal IReadOnlyList<bool> PlaceholderStates => _previews.OrderBy(pair => pair.Key).Select(pair => pair.Value.Placeholder.IsVisible).ToArray();

    public override JsonNode? GetValue()
    {
        string[] chosen = _field.Options.Where((_, i) => _buttons[i].IsChecked == true).Select(option => option.Id).ToArray();
        // An unanswered field is null, as present_ui documents, whether it takes one option or several.
        if (chosen.Length == 0)
            return null;
        if (_field.Multiple)
            return new JsonArray(chosen.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        return JsonValue.Create(chosen[0]);
    }

    public override bool HasAnswer => _buttons.Any(button => button.IsChecked == true);

    public override void FocusInput() => _buttons[0].Focus();

    public override async Task LoadImagesAsync(string? projectDirectory, CancellationToken ct)
    {
        if (_previews.Count == 0)
            return;
        int[] indices = _previews.Keys.ToArray();
        string?[] images = indices.Select(index => _field.Options[index].Image).ToArray();
        await AgentUiImageSource.LoadAsync(images, projectDirectory, PreviewDecodeWidth, PreviewDecodeHeight, ct, loaded =>
        {
            for (int i = 0; i < indices.Length; i++)
            {
                (Image image, Control placeholder) = _previews[indices[i]];
                (image.Source as IDisposable)?.Dispose();
                image.Source = loaded[i].Bitmap;
                placeholder.IsVisible = loaded[i].Bitmap is null;
            }
        });
    }

    public override void Detach()
    {
        foreach ((Image image, _) in _previews.Values)
        {
            (image.Source as IDisposable)?.Dispose();
            image.Source = null;
        }
    }

    private void OnCheckedChanged(int index)
    {
        if (_updating)
            return;
        _updating = true;
        try
        {
            if (!_field.Multiple && _buttons[index].IsChecked == true)
            {
                for (int i = 0; i < _buttons.Length; i++)
                {
                    if (i != index)
                        _buttons[i].IsChecked = false;
                }
            }
        }
        finally
        {
            _updating = false;
        }
        ClearError();
    }

    private Control CreateContent(AgentUiChoiceOption option, int index)
    {
        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = option.Label, FontSize = 12.5, TextWrapping = TextWrapping.Wrap });
        string? detail = option.Detail;
        if (option.Aspect is { } aspect && !option.Label.Contains(aspect, StringComparison.Ordinal))
            detail = detail is null ? aspect : aspect + " · " + detail;
        if (!string.IsNullOrWhiteSpace(detail))
            text.Children.Add(AgentCardChrome.Line(detail, className: "agent-caption"));

        if (option.Image is not null)
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            Control placeholder = new FluentIcon
            {
                Icon = Icon.ImageProhibited,
                FontSize = 18,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsVisible = false
            };
            _previews[index] = (image, placeholder);
            var preview = new Border
            {
                Width = 128,
                Height = 72,
                CornerRadius = new CornerRadius(4),
                ClipToBounds = true,
                Child = new Panel { Children = { image, placeholder } }
            };
            preview.Bind(Border.BackgroundProperty, preview.GetResourceObservable("ControlAltFillColorTertiaryBrush"));
            text.MaxWidth = 128;
            return new StackPanel { Spacing = 5, Children = { preview, text } };
        }

        Control? visual = null;
        if (AgentUiFormValues.TryParseColor(option.Color, out uint argb))
            visual = CreateSwatch(argb, 16);
        else if (AgentUiFormValues.TryParseAspect(option.Aspect, out double ratio))
            visual = CreateAspectChip(ratio);
        if (visual is null)
            return text;

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 7 };
        grid.Children.Add(visual);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    // A frame of the ratio's shape inside a 20 px square.
    private static Control CreateAspectChip(double ratio)
    {
        const double box = 20;
        var frame = new Border
        {
            Width = ratio >= 1 ? box : Math.Max(4, box * ratio),
            Height = ratio >= 1 ? Math.Max(4, box / ratio) : box,
            CornerRadius = new CornerRadius(2),
            BorderThickness = new Thickness(1.5),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        frame.Bind(Border.BorderBrushProperty, frame.GetResourceObservable("TextFillColorSecondaryBrush"));
        return new Panel { Width = box, Height = box, VerticalAlignment = VerticalAlignment.Center, Children = { frame } };
    }
}

// A slider with the value beside it in a box the user can type into.
internal sealed class AgentFormNumberEditor : AgentFormFieldEditor
{
    private readonly AgentUiNumberField _field;
    private readonly int _decimals;
    private bool _updating;

    public AgentFormNumberEditor(AgentUiNumberField field) : base(field)
    {
        _field = field;
        // The grid starts at Min, so its values carry Min's decimals as well as Step's; rounding to fewer would move a value
        // off the grid or out of range.
        _decimals = field.Step is { } step ? AgentFormAnswers.GetDecimals(field, step) : 3;
        Value = Snap(field.Default ?? field.Min);
        double increment = field.Step ?? (field.Max - field.Min) / 100;

        Slider = new Slider
        {
            Name = "FormNumberSlider",
            Minimum = field.Min,
            Maximum = field.Max,
            SmallChange = increment,
            LargeChange = increment * 10,
            Value = Value,
            VerticalAlignment = VerticalAlignment.Center
        };
        Box = new NumericUpDown
        {
            Name = "FormNumberBox",
            Minimum = (decimal)field.Min,
            Maximum = (decimal)field.Max,
            Increment = (decimal)increment,
            Value = (decimal)Value,
            FormatString = field.Step is null ? "0.###" : "F" + _decimals,
            ShowButtonSpinner = false,
            Width = 84,
            VerticalAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(Box, field.Label);
        Slider.ValueChanged += (_, e) => SetValue(e.NewValue);
        Box.ValueChanged += (_, e) =>
        {
            if (e.NewValue is { } value)
                SetValue((double)value);
        };

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 8 };
        grid.Children.Add(Slider);
        Grid.SetColumn(Box, 1);
        grid.Children.Add(Box);
        if (field.Unit is { } unit)
        {
            var unitText = new TextBlock { Text = unit, Classes = { "agent-secondary" }, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(unitText, 2);
            grid.Children.Add(unitText);
        }
        Build(grid);
    }

    internal Slider Slider { get; }
    internal NumericUpDown Box { get; }
    internal double Value { get; private set; }

    public override JsonNode? GetValue() => JsonValue.Create(Value);

    public override void FocusInput() => Box.Focus();

