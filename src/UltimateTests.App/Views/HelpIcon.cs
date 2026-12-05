using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace UltimateTests.App.Views;

/// <summary>
/// Small round "?" that shows an explanation on hover — keeps secondary help text out of the way.
/// Hidden automatically when there is no text.
/// </summary>
public sealed class HelpIcon : Border
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<HelpIcon, string?>(nameof(Text));

    public HelpIcon()
    {
        Width = 17;
        Height = 17;
        CornerRadius = new CornerRadius(9);
        BorderThickness = new Thickness(1.2);
        BorderBrush = new SolidColorBrush(Color.FromArgb(150, 128, 128, 128));
        Margin = new Thickness(6, 0, 0, 0);
        VerticalAlignment = VerticalAlignment.Center;
        Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Help);
        Background = Brushes.Transparent; // makes the whole circle hoverable
        Child = new TextBlock
        {
            Text = "?",
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Opacity = 0.75,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetShowDelay(this, 120);
        IsVisible = false;
    }

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty)
        {
            var text = change.GetNewValue<string?>();
            IsVisible = !string.IsNullOrWhiteSpace(text);
            ToolTip.SetTip(this, IsVisible ? new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 } : null);
        }
    }
}
