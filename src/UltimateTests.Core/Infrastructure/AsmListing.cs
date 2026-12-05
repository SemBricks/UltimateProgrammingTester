namespace UltimateTests.Core.Infrastructure;

/// <summary>Helpers for showing compiler-generated assembly (.s files from LLVM / GCC).</summary>
public static class AsmListing
{
    /// <summary>
    /// Extracts one function from an assembly file and drops assembler directives. Handles plain labels
    /// ("countOpaque:"), macOS-style leading underscores and Rust's length-prefixed mangled names.
    /// </summary>
    public static string? ExtractFunction(IReadOnlyList<string> lines, string symbol)
    {
        var start = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (IsGlobalLabel(lines[i]))
            {
                // GCC 16 may quote symbol names: "countOpaque":
                var label = WithoutComment(lines[i]).TrimEnd(':').Trim('"');
                if (label == symbol || label == "_" + symbol || label.Contains($"{symbol.Length}{symbol}", StringComparison.Ordinal))
                {
                    start = i;
                    break;
                }
            }
        }

        if (start < 0)
        {
            return null;
        }

        var result = new List<string>();
        for (var i = start; i < lines.Count; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();
            if (i > start &&
                (trimmed.StartsWith(".Lfunc_end", StringComparison.Ordinal) || trimmed == ".seh_endproc" || trimmed == ".cfi_endproc" ||
                 trimmed.StartsWith(".size", StringComparison.Ordinal) || IsGlobalLabel(line)))
            {
                break;
            }

            var code = WithoutComment(line);
            if (code.Length == 0 || (code.StartsWith('.') && !code.EndsWith(':')))
            {
                continue;
            }

            result.Add(line.Replace('\t', ' ').TrimEnd());
        }

        return string.Join(Environment.NewLine, result);
    }

    /// <summary>A label at column 0 that is not a local (".L…") label.</summary>
    private static bool IsGlobalLabel(string line) =>
        line.Length > 0 && !char.IsWhiteSpace(line[0]) && line[0] != '.' && line[0] != '#' && WithoutComment(line).EndsWith(':');

    /// <summary>Drops a trailing "# comment" (Clang writes e.g. "countOpaque:   # @countOpaque").</summary>
    private static string WithoutComment(string line)
    {
        var hash = line.IndexOf('#', StringComparison.Ordinal);
        return (hash >= 0 ? line[..hash] : line).Trim();
    }
}
