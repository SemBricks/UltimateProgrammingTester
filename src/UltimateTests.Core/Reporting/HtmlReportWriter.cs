using System.Globalization;
using System.Net;
using System.Text;

namespace UltimateTests.Core.Reporting;

/// <summary>
/// Writes a report as one self-contained HTML file: styles and the logo are embedded, there are no scripts and no
/// external requests (enforced with a Content-Security-Policy), so it can be mailed or archived as is and printed to PDF.
/// All text is HTML-encoded; colours are validated hex values.
/// </summary>
public static class HtmlReportWriter
{
    public static string Write(ReportDocument doc, byte[]? logoPng = null)
    {
        var html = new StringBuilder(64 * 1024);
        html.Append("""
            <!doctype html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; style-src 'unsafe-inline'">
            <meta name="generator" content="Ultimate Programming Tester">
            """);
        html.Append("<title>").Append(E(doc.Title)).Append(" — report</title>\n<style>").Append(Css).Append("</style>\n</head>\n<body>\n<main>\n");

        // Header
        html.Append("<header>");
        if (logoPng is { Length: > 0 })
        {
            html.Append("<img class=\"logo\" alt=\"SemBricks\" src=\"data:image/png;base64,").Append(Convert.ToBase64String(logoPng)).Append("\">");
        }

        html.Append("<h1>").Append(E(doc.Title)).Append("</h1>");
        foreach (var line in doc.HeaderLines)
        {
            html.Append("<p class=\"meta\">").Append(E(line)).Append("</p>");
        }

        html.Append("<p class=\"ranked\">Ranked by: <strong>").Append(E(doc.RankedBy)).Append("</strong></p></header>\n");

        // Findings
        html.Append("<section class=\"card\"><h2>Findings</h2>");
        foreach (var section in doc.Findings)
        {
            var warning = section.Title.StartsWith('⚠');
            html.Append(warning ? "<div class=\"finding warn\">" : "<div class=\"finding\">")
                .Append("<h3>").Append(E(section.Title)).Append("</h3><ul>");
            foreach (var item in section.Items)
            {
                html.Append("<li>").Append(E(item)).Append("</li>");
            }

            html.Append("</ul></div>");
        }

        html.Append("</section>\n");

        // Winner tiles
        if (doc.Winners.Count > 0)
        {
            html.Append("<section class=\"tiles\">");
            foreach (var tile in doc.Winners)
            {
                html.Append("<div class=\"tile\" style=\"border-left-color:").Append(ReportColors.Safe(tile.Color)).Append("\">")
                    .Append("<div class=\"caption\">").Append(E(tile.Caption)).Append("</div>")
                    .Append("<div class=\"winner\">").Append(E(tile.Winner)).Append("</div>")
                    .Append("<div class=\"value\">").Append(E(tile.Value)).Append("</div></div>");
            }

            html.Append("</section>\n");
        }

        // Charts
        foreach (var chart in doc.Charts)
        {
            html.Append("<section class=\"card chart\"><h2>").Append(E(chart.Title));
            if (chart.IsPrimary)
            {
                html.Append(" <span class=\"star\">★ most important</span>");
            }

            html.Append("</h2><p class=\"explain\">").Append(E(chart.Explanation)).Append("</p><table class=\"bars\">");
            foreach (var bar in chart.Bars)
            {
                var width = Math.Clamp(bar.Percent, 0, 100).ToString("0.##", CultureInfo.InvariantCulture);
                html.Append(bar.IsBest ? "<tr class=\"best\">" : bar.Help is not null ? "<tr class=\"skipped\">" : "<tr>")
                    .Append("<td class=\"label\">").Append(bar.IsBest ? TrophySvg : string.Empty)
                    .Append(E(bar.Help is null ? bar.Label : bar.Label.Replace(" ⚠ work skipped", string.Empty, StringComparison.Ordinal))).Append("</td>")
                    .Append("<td class=\"bar\"><div class=\"track\"><div class=\"fill\" style=\"width:").Append(width)
                    .Append("%;background:").Append(ReportColors.Safe(bar.Color)).Append("\"></div><span>")
                    .Append(E(bar.ValueText)).Append("</span></div></td>")
                    .Append("<td class=\"rel\">").Append(E(bar.Relative));
                if (bar.Range is not null)
                {
                    html.Append("<small>").Append(E(bar.Range)).Append("</small>");
                }

                html.Append("</td></tr>");
                if (bar.Help is not null)
                {
                    html.Append("<tr class=\"help\"><td colspan=\"3\"><details><summary>Why is this marked “work skipped”?</summary>")
                        .Append(Paragraphs(bar.Help)).Append("</details></td></tr>");
                }
            }

            html.Append("</table>");
            if (chart.Note is not null)
            {
                html.Append("<p class=\"note\">").Append(E(chart.Note)).Append("</p>");
            }

            html.Append("</section>\n");
        }

        // Runs table
        html.Append("<section class=\"card\"><h2>Every run in this cycle</h2><div class=\"scroll\"><table class=\"runs\"><thead><tr>");
        foreach (var header in doc.Runs.Headers)
        {
            html.Append("<th>").Append(E(header)).Append("</th>");
        }

        html.Append("</tr></thead><tbody>");
        foreach (var row in doc.Runs.Rows)
        {
            html.Append("<tr>");
            foreach (var cell in row)
            {
                html.Append("<td>").Append(E(cell)).Append("</td>");
            }

            html.Append("</tr>");
        }

        html.Append("</tbody></table></div></section>\n");
        html.Append("<footer>").Append(E(doc.Footer)).Append("</footer>\n</main>\n</body>\n</html>\n");
        return html.ToString();
    }

    /// <summary>Drawn trophy (same shape as in the app): emoji fonts are missing on many Linux systems.</summary>
    private const string TrophySvg =
        "<svg class=\"trophy\" viewBox=\"0 0 16 16\" width=\"15\" height=\"15\" role=\"img\" aria-label=\"Best result\"><path fill=\"#E8B007\" d=\"" + TrophyPath + "\"/></svg> ";

    /// <summary>16×16 trophy outline, shared with the app and the PDF export.</summary>
    public const string TrophyPath =
        "M4,1.5 H12 V5.6 C12,8.3 10.3,10 8.75,10.4 V12.2 H10.6 V14.5 H5.4 V12.2 H7.25 V10.4 C5.7,10 4,8.3 4,5.6 Z " +
        "M3.4,2.6 H4 V4 H3.5 C3.15,4 3,4.25 3,4.7 C3,6 3.7,7.1 4.75,7.6 L4.3,8.7 C2.7,8 1.7,6.5 1.7,4.7 C1.7,3.4 2.35,2.6 3.4,2.6 Z " +
        "M12.6,2.6 H12 V4 H12.5 C12.85,4 13,4.25 13,4.7 C13,6 12.3,7.1 11.25,7.6 L11.7,8.7 C13.3,8 14.3,6.5 14.3,4.7 C14.3,3.4 13.65,2.6 12.6,2.6 Z";

    private static string E(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);

    private static string Paragraphs(string text) =>
        string.Concat(text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(p => "<p>" + E(p).Replace("\n", "<br>", StringComparison.Ordinal) + "</p>"));

    private const string Css = """
        :root { --fg:#1d1f23; --muted:#5d6470; --card:#ffffff; --bg:#f3f4f6; --line:#dde1e6; --track:#e6e8eb; --warn:#a86500; --accent:#e8b007; }
        @media (prefers-color-scheme: dark) {
          :root { --fg:#e8eaed; --muted:#a0a6b0; --card:#22252a; --bg:#17191c; --line:#3a3f46; --track:#33373d; --warn:#e8a33d; }
        }
        * { box-sizing: border-box; }
        body { margin:0; background:var(--bg); color:var(--fg); font:14px/1.5 "Inter","Segoe UI",system-ui,-apple-system,sans-serif; }
        main { max-width:1100px; margin:0 auto; padding:28px 24px 40px; }
        header { position:relative; margin-bottom:18px; }
        .logo { position:absolute; right:0; top:0; height:40px; }
        h1 { font-size:26px; margin:0 0 6px; padding-right:150px; }
        h2 { font-size:17px; margin:0 0 8px; }
        h3 { font-size:14px; margin:12px 0 4px; }
        .meta { margin:0; color:var(--muted); font-size:13px; }
        .ranked { margin:8px 0 0; }
        .card { background:var(--card); border:1px solid var(--line); border-radius:10px; padding:16px 18px; margin:0 0 14px; break-inside:avoid; }
        .finding ul { margin:0; padding-left:20px; }
        .finding li { margin:2px 0; }
        .finding.warn h3, .note { color:var(--warn); }
        .tiles { display:grid; grid-template-columns:repeat(auto-fill,minmax(230px,1fr)); gap:10px; margin:0 0 14px; }
        .tile { background:var(--card); border:1px solid var(--line); border-left:5px solid; border-radius:8px; padding:10px 12px; break-inside:avoid; }
        .tile .caption { color:var(--muted); font-size:12px; }
        .tile .winner { font-weight:600; }
        .explain { color:var(--muted); font-size:12.5px; margin:0 0 10px; }
        .star { color:var(--accent); font-size:13px; font-weight:500; }
        table.bars { width:100%; border-collapse:collapse; }
        table.bars td { padding:3px 0; vertical-align:middle; }
        svg.trophy { vertical-align:-2px; }
        td.label { width:38%; padding-right:12px !important; }
        tr.best td.label { font-weight:600; }
        td.bar { width:46%; }
        td.rel { width:16%; padding-left:12px !important; font-size:12.5px; }
        td.rel small { display:block; color:var(--muted); font-size:10.5px; }
        tr.skipped td.rel { color:var(--warn); }
        .track { position:relative; height:24px; background:var(--track); border-radius:5px; overflow:hidden; }
        .fill { height:100%; border-radius:5px; print-color-adjust:exact; -webkit-print-color-adjust:exact; }
        .track span { position:absolute; left:8px; top:2px; font-weight:600; color:#fff; text-shadow:0 0 3px rgba(0,0,0,.55); }
        tr.skipped .track span { color:var(--fg); text-shadow:none; }
        tr.help td { padding:0 0 6px; font-size:12.5px; }
        details summary { cursor:pointer; color:var(--warn); }
        details p { margin:6px 0 0; }
        .note { font-size:12.5px; margin:8px 0 0; }
        .scroll { overflow-x:auto; }
        table.runs { border-collapse:collapse; font-size:12px; width:100%; }
        table.runs th, table.runs td { border-bottom:1px solid var(--line); padding:4px 8px; text-align:left; white-space:nowrap; }
        table.runs th { color:var(--muted); font-weight:600; }
        footer { color:var(--muted); font-size:12px; margin-top:18px; text-align:center; }
        @media print {
          body { background:#fff; color:#000; font-size:11px; }
          main { padding:0; max-width:none; }
          .card, .tile { border-color:#ccc; }
          details { display:block; }
          details > summary { list-style:none; }
          .scroll { overflow:visible; }
          table.runs { font-size:9px; }
          table.runs th, table.runs td { white-space:normal; }
        }
        """;
}
