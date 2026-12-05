using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Media;
using Avalonia.Styling;
using AvaloniaEdit;
using AvaloniaEdit.TextMate;
using TextMateSharp.Grammars;

namespace UltimateTests.App.Views;

/// <summary>
/// Code editor with line numbers and syntax highlighting (AvaloniaEdit + TextMate grammars), exposing
/// bindable <see cref="Code"/> and <see cref="LanguageId"/> properties.
/// </summary>
public sealed class CodeEditor : UserControl
{
    public static readonly StyledProperty<string?> CodeProperty =
        AvaloniaProperty.Register<CodeEditor, string?>(nameof(Code), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string?> LanguageIdProperty =
        AvaloniaProperty.Register<CodeEditor, string?>(nameof(LanguageId));

    public static readonly StyledProperty<bool> IsReadOnlyProperty =
        AvaloniaProperty.Register<CodeEditor, bool>(nameof(IsReadOnly));

    public static readonly StyledProperty<string> CaretTextProperty =
        AvaloniaProperty.Register<CodeEditor, string>(nameof(CaretText), string.Empty, defaultBindingMode: BindingMode.OneWayToSource);

    private static readonly Dictionary<string, string> Extensions = new(StringComparer.Ordinal)
    {
        ["csharp"] = ".cs", ["rust"] = ".rs", ["java"] = ".java", ["go"] = ".go",
        ["c"] = ".c", ["cpp"] = ".cpp", ["node"] = ".js", ["python"] = ".py",
    };

    private readonly TextEditor _editor;
    private readonly RegistryOptions _registry;
    private readonly TextMate.Installation _textMate;
    private bool _updating;

    public CodeEditor()
    {
        _editor = new TextEditor
        {
            ShowLineNumbers = true,
            FontFamily = new FontFamily("Cascadia Mono,Consolas,DejaVu Sans Mono,Menlo,monospace"),
            FontSize = 13,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            WordWrap = false,
        };
        _editor.Options.ConvertTabsToSpaces = true;
        _editor.Options.IndentationSize = 4;
        _editor.Options.HighlightCurrentLine = true;

        var dark = Application.Current?.ActualThemeVariant != ThemeVariant.Light;
        _registry = new RegistryOptions(dark ? ThemeName.DarkPlus : ThemeName.LightPlus);
        _textMate = _editor.InstallTextMate(_registry);

        _editor.TextChanged += (_, _) =>
        {
            if (!_updating)
            {
                _updating = true;
                SetCurrentValue(CodeProperty, _editor.Text);
                _updating = false;
            }
        };
        _editor.TextArea.Caret.PositionChanged += (_, _) =>
            SetCurrentValue(CaretTextProperty, $"Line {_editor.TextArea.Caret.Line}, column {_editor.TextArea.Caret.Column}");

        Content = new Border
        {
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(Color.FromArgb(60, 128, 128, 128)),
            CornerRadius = new CornerRadius(4),
            Child = _editor,
        };
    }

    public string? Code
    {
        get => GetValue(CodeProperty);
        set => SetValue(CodeProperty, value);
    }

    public string? LanguageId
    {
        get => GetValue(LanguageIdProperty);
        set => SetValue(LanguageIdProperty, value);
    }

    public bool IsReadOnly
    {
        get => GetValue(IsReadOnlyProperty);
        set => SetValue(IsReadOnlyProperty, value);
    }

    public string CaretText
    {
        get => GetValue(CaretTextProperty);
        set => SetValue(CaretTextProperty, value);
    }

    /// <summary>Moves the caret to a line (1-based) and scrolls it into view, e.g. when an error is clicked.</summary>
    public void GoToLine(int line)
    {
        line = Math.Clamp(line, 1, Math.Max(1, _editor.Document.LineCount));
        _editor.TextArea.Caret.Line = line;
        _editor.TextArea.Caret.Column = 1;
        _editor.ScrollToLine(line);
        _editor.TextArea.Focus();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == CodeProperty && !_updating)
        {
            _updating = true;
            _editor.Text = change.GetNewValue<string?>() ?? string.Empty;
            _updating = false;
        }
        else if (change.Property == LanguageIdProperty)
        {
            var id = change.GetNewValue<string?>();
            if (id is not null && Extensions.TryGetValue(id, out var extension) && _registry.GetLanguageByExtension(extension) is { } language)
            {
                _textMate.SetGrammar(_registry.GetScopeByLanguageId(language.Id));
            }
            else
            {
                _textMate.SetGrammar(null);
            }
        }
        else if (change.Property == IsReadOnlyProperty)
        {
            _editor.IsReadOnly = change.GetNewValue<bool>();
        }
    }
}
