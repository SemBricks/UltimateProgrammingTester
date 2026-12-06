using System.Text.RegularExpressions;

namespace UltimateTests.Core.Reporting;

/// <summary>
/// Everything a report export shows, independent of the output format (HTML or PDF): exactly what the Reports tab
/// shows for the selected test cycle, ranking and strategy.
/// </summary>
public sealed record ReportDocument(
    string Title,
    IReadOnlyList<string> HeaderLines,
    string RankedBy,
    IReadOnlyList<InsightSection> Findings,
    IReadOnlyList<ReportTile> Winners,
    IReadOnlyList<ReportChart> Charts,
    ReportTable Runs,
    string Footer);

/// <summary>A winner tile, e.g. "Fastest — Rust stable · opaque — Time: 2.71 s".</summary>
public sealed record ReportTile(string Caption, string Winner, string Value, string Color);

/// <summary>One bar chart (one metric).</summary>
public sealed record ReportChart(string Title, string Explanation, bool IsPrimary, IReadOnlyList<ReportBar> Bars, string? Note);

/// <summary>One bar: <see cref="Percent"/> is the bar length (0–100); <see cref="Help"/> explains a flagged bar.</summary>
public sealed record ReportBar(string Label, string ValueText, double Percent, string Color, string Relative, string? Range, bool IsBest, string? Help);

public sealed record ReportTable(IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Rows);

public static partial class ReportColors
{
    /// <summary>Only plain #RRGGBB colours are written into exported files; anything else becomes neutral grey.</summary>
    public static string Safe(string? color) => color is not null && HexColor().IsMatch(color) ? color : "#8A8A8A";

    [GeneratedRegex("^#[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColor();
}
