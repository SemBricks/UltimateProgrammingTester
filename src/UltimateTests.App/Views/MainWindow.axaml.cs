using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using UltimateTests.App.ViewModels;

namespace UltimateTests.App.Views;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Title = $"Ultimate Programming Tester {AppVersion}";
        VersionText.Text = $"version {AppVersion} · EUPL-1.2";
        ToolTip.SetTip(VersionText,
            "© 2026 SemBricks B.V. — free software under the European Union Public Licence v. 1.2.\n" +
            "The licence text (LICENSE.txt) and the licences of the components used (THIRD-PARTY-NOTICES.txt) are in the program folder.");
    }

    /// <summary>The product version (set from the release tag by the release pipeline).</summary>
    public static string AppVersion =>
        typeof(MainWindow).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : string.Empty;

    /// <summary>The only URL the app ever opens in the browser; fixed, never taken from data.</summary>
    private static readonly Uri Website = new("https://www.sembricks.com");

    private async void OnBrandClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            await Launcher.LaunchUriAsync(Website);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // No browser available — nothing else to do.
        }
    }

    private async void OnExportCsvClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export results",
            SuggestedFileName = $"benchmark-results-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }],
        });
        if (file is null)
        {
            return;
        }

        await using var stream = await file.OpenWriteAsync();
        await viewModel.ExportCsvAsync(stream);
    }
}
