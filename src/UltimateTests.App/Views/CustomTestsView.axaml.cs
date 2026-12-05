using Avalonia.Controls;
using Avalonia.Interactivity;

namespace UltimateTests.App.Views;

public sealed partial class CustomTestsView : UserControl
{
    public CustomTestsView() => InitializeComponent();

    private void OnErrorClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int line } && line > 0)
        {
            Editor.GoToLine(line);
        }
    }
}
