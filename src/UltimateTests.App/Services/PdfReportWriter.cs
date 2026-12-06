using System.Text;
using Avalonia.Platform;
using SkiaSharp;
using UltimateTests.Core.Reporting;

namespace UltimateTests.App.Services;

/// <summary>
/// Writes a report as an A4 PDF with SkiaSharp's PDF backend (already part of the app through Avalonia, so no extra
/// dependency). Uses the app's own Inter font (embedded in the PDF), falls back per character to a system font for
/// symbols Inter lacks, and lays out text, bars, tiles and the run table with page breaks.
/// </summary>
public sealed class PdfReportWriter : IDisposable
{
    private const float PageWidth = 595.28f;  // A4 in points
    private const float PageHeight = 841.89f;
    private const float Margin = 40f;
    private const float FooterHeight = 22f;
    private const float ContentWidth = PageWidth - (2 * Margin);

    private static readonly SKColor Text = new(0x1D, 0x1F, 0x23);
    private static readonly SKColor Muted = new(0x5D, 0x64, 0x70);
    private static readonly SKColor Line = new(0xDD, 0xE1, 0xE6);
    private static readonly SKColor Track = new(0xE9, 0xEB, 0xEE);
    private static readonly SKColor Warn = new(0xA8, 0x65, 0x00);
    private static readonly SKColor Gold = new(0xE8, 0xB0, 0x07);

    private readonly SKTypeface _regular;
    private readonly SKTypeface _semiBold;
    private readonly Dictionary<int, SKTypeface> _fallbacks = [];
    private SKDocument? _document;
    private SKCanvas? _canvas;
    private float _y;
    private int _page;
    private string _footer = string.Empty;

    public PdfReportWriter()
    {
        _regular = LoadInter("Inter-Regular.ttf") ?? SKTypeface.Default;
        _semiBold = LoadInter("Inter-SemiBold.ttf") ?? SKTypeface.FromFamilyName(null, SKFontStyle.Bold);
    }

    public void Write(ReportDocument doc, Stream output, byte[]? logoPng = null)
    {
        var metadata = new SKDocumentPdfMetadata
        {
            Title = doc.Title + " — report",
            Creator = "Ultimate Programming Tester",
            Producer = "Ultimate Programming Tester (SkiaSharp)",
            Creation = DateTime.Now,
            Modified = DateTime.Now,
            RasterDpi = 300,
        };
        using var document = SKDocument.CreatePdf(output, metadata);
        _document = document;
        _footer = doc.Footer;
        _page = 0;
        NewPage();

        // Header
        if (logoPng is { Length: > 0 })
        {
            using var logo = SKImage.FromEncodedData(logoPng);
            if (logo is not null)
            {
                var h = 26f;
                var w = logo.Width * h / logo.Height;
                _canvas!.DrawImage(logo, SKRect.Create(PageWidth - Margin - w, Margin - 4, w, h), new SKSamplingOptions(SKCubicResampler.Mitchell));
            }
        }

        Paragraph(doc.Title, _semiBold, 19, Text, ContentWidth - 150, after: 4);
        foreach (var line in doc.HeaderLines)
        {
            Paragraph(line, _regular, 8.5f, Muted, ContentWidth, after: 1);
        }

        Paragraph("Ranked by: " + doc.RankedBy, _semiBold, 9.5f, Text, ContentWidth, before: 4, after: 10);

        // Findings
        SectionTitle("Findings");
        foreach (var section in doc.Findings)
        {
            var warning = section.Title.StartsWith('⚠');
            Need(30);
            Paragraph(section.Title, _semiBold, 10, warning ? Warn : Text, ContentWidth, before: 4, after: 2);
            foreach (var item in section.Items)
            {
                Bullet(item);
            }
        }

        _y += 8;

        // Winner tiles (3 per row)
        if (doc.Winners.Count > 0)
        {
            const int columns = 3;
            const float gap = 8;
            var tileWidth = (ContentWidth - ((columns - 1) * gap)) / columns;
            Need(50 + doc.Winners.Take(columns).Max(t => TileHeight(t, tileWidth))); // keep the heading with the first row
            SectionTitle("Winners");
            foreach (var row in doc.Winners.Chunk(columns))
            {
                var heights = row.Select(t => TileHeight(t, tileWidth)).ToList();
                var height = heights.Max();
                Need(height + gap);
                for (var i = 0; i < row.Length; i++)
                {
                    DrawTile(row[i], Margin + (i * (tileWidth + gap)), _y, tileWidth, height);
                }

                _y += height + gap;
            }

            _y += 6;
        }

        // Charts
        foreach (var chart in doc.Charts)
        {
            DrawChart(chart);
        }

        // Runs table
        DrawRunsTable(doc.Runs);

        FinishPage();
        document.Close();
        _document = null;
        _canvas = null;
    }

    public void Dispose()
    {
        foreach (var typeface in _fallbacks.Values.Distinct())
        {
            if (typeface != _regular && typeface != _semiBold)
            {
                typeface.Dispose();
            }
        }

        _regular.Dispose();
        _semiBold.Dispose();
    }

    // ------------------------------------------------------------------ layout blocks

    private void SectionTitle(string title)
    {
        Need(40);
        _y += 4;
        Paragraph(title, _semiBold, 13, Text, ContentWidth, after: 3);
        using var paint = new SKPaint { Color = Line, StrokeWidth = 0.8f, IsAntialias = true };
        _canvas!.DrawLine(Margin, _y, PageWidth - Margin, _y, paint);
        _y += 6;
    }

    private void Bullet(string text)
    {
        const float indent = 12;
        var lines = Wrap(text, _regular, 9, ContentWidth - indent);
        var lineHeight = 9 * 1.38f;
        for (var i = 0; i < lines.Count; i++)
        {
            Need(lineHeight);
            if (i == 0)
            {
                DrawText("•", Margin + 2, _y + 9, _regular, 9, Muted);
            }

            DrawText(lines[i], Margin + indent, _y + 9, _regular, 9, Text);
            _y += lineHeight;
        }

        _y += 1.5f;
    }

    private float TileHeight(ReportTile tile, float width) =>
        8 + 10 + (Wrap(tile.Winner, _semiBold, 9, width - 16).Count * 12) + 12 + 6;

    private void DrawTile(ReportTile tile, float x, float y, float width, float height)
    {
        using var border = new SKPaint { Color = Line, Style = SKPaintStyle.Stroke, StrokeWidth = 0.8f, IsAntialias = true };
        using var accent = new SKPaint { Color = Color(tile.Color), IsAntialias = true };
        var rect = SKRect.Create(x, y, width, height);
        _canvas!.DrawRoundRect(rect, 5, 5, border);
        _canvas.DrawRoundRect(SKRect.Create(x, y, 4, height), 2, 2, accent);

        var ty = y + 8 + 8;
        DrawText(tile.Caption, x + 12, ty, _regular, 8, Muted);
        ty += 4;
        foreach (var line in Wrap(tile.Winner, _semiBold, 9, width - 16))
        {
            ty += 12;
            DrawText(line, x + 12, ty, _semiBold, 9, Text);
        }

        ty += 12;
        DrawText(tile.Value, x + 12, ty, _regular, 8.5f, Text);
    }

    private void DrawChart(ReportChart chart)
    {
        const float rowHeight = 19;
        var labelWidth = ContentWidth * 0.38f;
        var barWidth = ContentWidth * 0.44f;
        var relX = Margin + labelWidth + barWidth + 10;
        var explanation = Wrap(chart.Explanation, _regular, 8, ContentWidth);
        // The numbers behind "work skipped" are listed once, under the most important graph.
        var skipped = chart.IsPrimary ? chart.Bars.Where(b => b.Help is not null).ToList() : [];
        var footnotes = skipped.Select(b => PlainLabel(b) + ": " + FirstParagraphAfterHeading(b.Help!)).ToList();
        var footnoteHeight = footnotes.Sum(f => Wrap(f, _regular, 7.5f, ContentWidth).Count * 10.5f) +
                             (chart.Note is null ? 0 : Wrap(chart.Note, _regular, 8, ContentWidth).Count * 11);

        // Keep a chart on one page when it fits on one.
        var total = 30 + (explanation.Count * 11) + (chart.Bars.Count * rowHeight) + footnoteHeight + 16;
        Need(Math.Min(total, PageHeight - (2 * Margin) - FooterHeight - 20));

        _y += 6;
        var titleWidth = Measure(chart.Title, _semiBold, 12);
        DrawText(chart.Title, Margin, _y + 12, _semiBold, 12, Text);
        if (chart.IsPrimary)
        {
            DrawText("★ most important", Margin + titleWidth + 8, _y + 12, _regular, 9, Gold);
        }

        _y += 18;
        foreach (var line in explanation)
        {
            DrawText(line, Margin, _y + 8, _regular, 8, Muted);
            _y += 11;
        }

        _y += 4;
        using var trackPaint = new SKPaint { Color = Track, IsAntialias = true };
        foreach (var bar in chart.Bars)
        {
            Need(rowHeight);
            var baseline = _y + 12;
            var labelX = Margin;
            if (bar.IsBest)
            {
                DrawTrophy(labelX, _y + 2, 12);
                labelX += 16;
            }

            var labelFont = bar.IsBest ? _semiBold : _regular;
            DrawText(Ellipsize(PlainLabel(bar), labelFont, 8.5f, Margin + labelWidth - labelX - 6), labelX, baseline, labelFont, 8.5f, Text);

            var barX = Margin + labelWidth;
            var track = SKRect.Create(barX, _y + 2, barWidth, 14);
            _canvas!.DrawRoundRect(track, 3, 3, trackPaint);
            var fillWidth = (float)(Math.Clamp(bar.Percent, 0, 100) / 100 * barWidth);
            if (fillWidth > 0.5f)
            {
                using var fill = new SKPaint { Color = Color(bar.Color), IsAntialias = true };
                _canvas.DrawRoundRect(SKRect.Create(barX, _y + 2, fillWidth, 14), 3, 3, fill);
            }

            var valueWidth = Measure(bar.ValueText, _semiBold, 8);
            var valueOnBar = fillWidth >= valueWidth + 10;
            DrawText(bar.ValueText, valueOnBar ? barX + 5 : barX + fillWidth + 5, _y + 12, _semiBold, 8, valueOnBar ? SKColors.White : Text);

            DrawText(Ellipsize(bar.Relative, _regular, 8, PageWidth - Margin - relX), relX, _y + 9, _regular, 8, bar.Help is not null ? Warn : Text);
            if (bar.Range is not null)
            {
                DrawText(Ellipsize(bar.Range, _regular, 6, PageWidth - Margin - relX), relX, _y + 16.5f, _regular, 6, Muted);
            }

            _y += rowHeight;
        }

        if (chart.Note is not null)
        {
            _y += 3;
            Paragraph(chart.Note, _regular, 8, Warn, ContentWidth, after: 1);
        }

        foreach (var footnote in footnotes)
        {
            Paragraph(footnote, _regular, 7.5f, Muted, ContentWidth, after: 1);
        }

        _y += 10;
    }

    private void DrawRunsTable(ReportTable table)
    {
        // Runtime (last column) is long; it gets the remaining width.
        float[] widths = [88, 44, 30, 42, 34, 34, 34, 38, 32, 36, 26, 32];
        var columns = Math.Min(table.Headers.Count, widths.Length + 1);
        var runtimeWidth = ContentWidth - widths.Take(columns - 1).Sum();
        float Width(int i) => i < widths.Length && i < columns - 1 ? widths[i] : Math.Max(runtimeWidth, 40);
        const float size = 6.5f;
        const float rowHeight = 11;

        SectionTitle("Every run in this cycle");
        void Header()
        {
            // Headers may wrap onto two lines so none of them gets cut off.
            var x = Margin;
            var lines = 1;
            for (var i = 0; i < columns; i++)
            {
                var wrapped = Wrap(table.Headers[i], _semiBold, size, Width(i) - 3).Take(2).ToList();
                for (var l = 0; l < wrapped.Count; l++)
                {
                    DrawText(Ellipsize(wrapped[l], _semiBold, size, Width(i) - 3), x, _y + 8 + (l * 8.5f), _semiBold, size, Muted);
                }

                lines = Math.Max(lines, wrapped.Count);
                x += Width(i);
            }

            _y += rowHeight + 1 + ((lines - 1) * 8.5f);
        }

        Header();
        using var line = new SKPaint { Color = Line, StrokeWidth = 0.5f };
        foreach (var row in table.Rows)
        {
            if (_y + rowHeight > PageHeight - Margin - FooterHeight)
            {
                NewPage();
                Header();
            }

            var x = Margin;
            for (var i = 0; i < columns && i < row.Count; i++)
            {
                DrawText(Ellipsize(row[i], _regular, size, Width(i) - 3), x, _y + 8, _regular, size, Text);
                x += Width(i);
            }

            _y += rowHeight;
            _canvas!.DrawLine(Margin, _y - 1.5f, PageWidth - Margin, _y - 1.5f, line);
        }
    }

    private void DrawTrophy(float x, float y, float size)
    {
        using var path = SKPath.ParseSvgPathData(HtmlReportWriter.TrophyPath);
        using var paint = new SKPaint { Color = Gold, IsAntialias = true };
        _canvas!.Save();
        _canvas.Translate(x, y);
        _canvas.Scale(size / 16f);
        _canvas.DrawPath(path, paint);
        _canvas.Restore();
    }

    // ------------------------------------------------------------------ pages

    private void NewPage()
    {
        if (_canvas is not null)
        {
            FinishPage();
        }

        _page++;
        _canvas = _document!.BeginPage(PageWidth, PageHeight);
        _y = Margin;
    }

    private void FinishPage()
    {
        if (_canvas is null)
        {
            return;
        }

        var y = PageHeight - Margin + 8;
        DrawText(Ellipsize(_footer, _regular, 7, ContentWidth - 60), Margin, y, _regular, 7, Muted);
        var page = $"Page {_page}";
        DrawText(page, PageWidth - Margin - Measure(page, _regular, 7), y, _regular, 7, Muted);
        _document!.EndPage();
        _canvas = null;
    }

    private void Need(float height)
    {
        if (_y + height > PageHeight - Margin - FooterHeight)
        {
            NewPage();
        }
    }

    // ------------------------------------------------------------------ text

    private void Paragraph(string text, SKTypeface typeface, float size, SKColor color, float width, float before = 0, float after = 0)
    {
        _y += before;
        var lineHeight = size * 1.35f;
        foreach (var line in Wrap(text, typeface, size, width))
        {
            Need(lineHeight);
            DrawText(line, Margin, _y + size, typeface, size, color);
            _y += lineHeight;
        }

        _y += after;
    }

    /// <summary>Word wrap; words longer than a line are broken by character.</summary>
    private List<string> Wrap(string text, SKTypeface typeface, float size, float width)
    {
        var lines = new List<string>();
        foreach (var paragraph in text.Replace("\r", string.Empty, StringComparison.Ordinal).Split('\n'))
        {
            var current = new StringBuilder();
            foreach (var word in paragraph.Split(' '))
            {
                var candidate = current.Length == 0 ? word : current + " " + word;
                if (Measure(candidate, typeface, size) <= width)
                {
                    current.Clear().Append(candidate);
                    continue;
                }

                if (current.Length > 0)
                {
                    lines.Add(current.ToString());
                    current.Clear();
                }

                var rest = word;
                while (Measure(rest, typeface, size) > width && rest.Length > 1)
                {
                    var take = rest.Length - 1;
                    while (take > 1 && Measure(rest[..take], typeface, size) > width)
                    {
                        take--;
                    }

                    lines.Add(rest[..take]);
                    rest = rest[take..];
                }

                current.Append(rest);
            }

            lines.Add(current.ToString());
        }

        return lines;
    }

    private string Ellipsize(string text, SKTypeface typeface, float size, float width)
    {
        if (Measure(text, typeface, size) <= width)
        {
            return text;
        }

        var cut = text.Length;
        while (cut > 0 && Measure(text[..cut] + "…", typeface, size) > width)
        {
            cut--;
        }

        return cut == 0 ? string.Empty : text[..cut].TrimEnd() + "…";
    }

    private float Measure(string text, SKTypeface typeface, float size)
    {
        float width = 0;
        foreach (var (run, face) in Runs(text, typeface))
        {
            using var font = new SKFont(face, size);
            width += font.MeasureText(run);
        }

        return width;
    }

    private void DrawText(string text, float x, float baseline, SKTypeface typeface, float size, SKColor color)
    {
        using var paint = new SKPaint { Color = color, IsAntialias = true };
        foreach (var (run, face) in Runs(text, typeface))
        {
            using var font = new SKFont(face, size) { Subpixel = true };
            _canvas!.DrawText(run, x, baseline, SKTextAlign.Left, font, paint);
            x += font.MeasureText(run);
        }
    }

    /// <summary>Splits text into runs per typeface: Inter where it has the glyph, otherwise a matching system font.</summary>
    private IEnumerable<(string Run, SKTypeface Face)> Runs(string text, SKTypeface primary)
    {
        var run = new StringBuilder();
        SKTypeface? current = null;
        foreach (var rune in text.EnumerateRunes())
        {
            var face = Face(rune.Value, primary);
            if (current is not null && face != current)
            {
                yield return (run.ToString(), current);
                run.Clear();
            }

            current = face;
            run.Append(rune.ToString());
        }

        if (current is not null && run.Length > 0)
        {
            yield return (run.ToString(), current);
        }
    }

    private static readonly string[] SymbolFonts =
        ["Segoe UI Symbol", "DejaVu Sans", "Noto Sans Symbols 2", "Noto Sans Symbols", "Noto Sans", "Liberation Sans", "Arial Unicode MS"];

    private SKTypeface Face(int codepoint, SKTypeface primary)
    {
        if (codepoint < 0x80 || primary.ContainsGlyph(codepoint))
        {
            return primary;
        }

        if (!_fallbacks.TryGetValue(codepoint, out var fallback))
        {
            // Prefer plain (monochrome) symbol fonts: colour emoji fonts are huge and end up as bitmaps in the PDF.
            fallback = SymbolFonts
                .Select(family => SKFontManager.Default.MatchFamily(family))
                .FirstOrDefault(face => face is not null && face.ContainsGlyph(codepoint))
                ?? SKFontManager.Default.MatchCharacter(codepoint)
                ?? primary;
            _fallbacks[codepoint] = fallback;
        }

        return fallback;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>The "⚠ work skipped" mark already shows in the right-hand column; keep the label readable.</summary>
    private static string PlainLabel(ReportBar bar) =>
        bar.Help is null ? bar.Label : bar.Label.Replace(" ⚠ work skipped", string.Empty, StringComparison.Ordinal);

    private static SKColor Color(string hex) => SKColor.TryParse(ReportColors.Safe(hex), out var c) ? c : new SKColor(0x8A, 0x8A, 0x8A);

    /// <summary>The explanation starts with a heading line, then the run's numbers: show just the numbers.</summary>
    private static string FirstParagraphAfterHeading(string help)
    {
        var first = help.Split("\n\n")[0];
        var newline = first.IndexOf('\n', StringComparison.Ordinal);
        return newline >= 0 ? first[(newline + 1)..] : first;
    }

    private static SKTypeface? LoadInter(string file)
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://Avalonia.Fonts.Inter/Assets/" + file));
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            using var data = SKData.CreateCopy(buffer.ToArray());
            return SKTypeface.FromData(data);
        }
        catch (Exception ex) when (ex is IOException or FileNotFoundException or InvalidOperationException)
        {
            return null;
        }
    }
}
