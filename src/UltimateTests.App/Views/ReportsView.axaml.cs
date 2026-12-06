using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using UltimateTests.App.Services;
using UltimateTests.App.ViewModels;
using UltimateTests.Core.Reporting;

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

    private void OnExportHtmlClick(object? sender, RoutedEventArgs e) =>
        _ = ExportAsync("html", "HTML page", (doc, logo, stream) =>
        {
            var bytes = new UTF8Encoding(false).GetBytes(HtmlReportWriter.Write(doc, logo));
            stream.Write(bytes);
        });

    private void OnExportPdfClick(object? sender, RoutedEventArgs e) =>
        _ = ExportAsync("pdf", "PDF document", (doc, logo, stream) =>
        {
            using var writer = new PdfReportWriter();
            writer.Write(doc, stream, logo);
        });

    /// <summary>Asks where to save, renders the report off the UI thread and reports the outcome next to the buttons.</summary>
    private async Task ExportAsync(string extension, string kind, Action<ReportDocument, byte[]?, Stream> write)
    {
        if (DataContext is not ReportsViewModel viewModel || viewModel.SelectedCycle is not { } cycle ||
            viewModel.BuildDocument() is not { } doc || TopLevel.GetTopLevel(this) is not { } top)
        {
            return;
        }

        try
        {
            var safeName = new string(cycle.Title.Select(c => char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '-').ToArray()).Trim('-');
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = $"Export report as {kind}",
                SuggestedFileName = $"{safeName}-{cycle.StartedAt.LocalDateTime:yyyyMMdd-HHmm}.{extension}",
                DefaultExtension = extension,
                FileTypeChoices = [new FilePickerFileType(kind) { Patterns = [$"*.{extension}"] }],
            });
            if (file is null)
            {
                return;
            }

            viewModel.ExportStatus = $"Saving {kind}…";
            var logo = ReadLogo();
            using var buffer = new MemoryStream();
            await Task.Run(() => write(doc, logo, buffer));
            await using (var stream = await file.OpenWriteAsync())
            {
                buffer.Position = 0;
                await buffer.CopyToAsync(stream);
            }

            viewModel.ExportStatus = $"Saved {file.Name} ({buffer.Length / 1024.0:0} KB).";
        }
        catch (Exception ex)
        {
            viewModel.ExportStatus = $"Could not save the {kind}: {ex.Message}";
        }
    }

    private static byte[]? ReadLogo()
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://UltimateProgrammingTester/Assets/logo.png"));
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
        catch (Exception ex) when (ex is IOException or FileNotFoundException)
        {
            return null;
        }
    }
}
