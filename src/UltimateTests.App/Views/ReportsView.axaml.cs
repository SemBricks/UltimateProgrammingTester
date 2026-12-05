using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using UltimateTests.App.ViewModels;

namespace UltimateTests.App.Views;

public sealed partial class ReportsView : UserControl
{
    public ReportsView() => InitializeComponent();

    private async void OnExportCsvClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ReportsViewModel viewModel || viewModel.SelectedCycle is null || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export report",
            SuggestedFileName = $"report-{viewModel.SelectedCycle.StartedAt.LocalDateTime:yyyyMMdd-HHmmss}.csv",
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }],
        });
        if (file is not null)
        {
            await using var stream = await file.OpenWriteAsync();
            await viewModel.ExportSelectedCsvAsync(stream);
        }
    }
}
