using Avalonia.Controls;

namespace UltimateTests.App.Views;

public sealed partial class RunView : UserControl
{
    public RunView()
    {
        InitializeComponent();

        // Keep the log scrolled to the newest line.
        LogBox.TextChanged += (_, _) => LogBox.CaretIndex = LogBox.Text?.Length ?? 0;
    }
}
