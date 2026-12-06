using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace UltimateTests.Core.Infrastructure;

public sealed class ProcessSpec
{
    public required string FileName { get; init; }
    public List<string> Arguments { get; init; } = [];
    public string? WorkingDirectory { get; init; }

    /// <summary>Variables to set (null value = remove).</summary>
    public Dictionary<string, string?> Environment { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Inherited variables starting with any of these prefixes are removed first.</summary>
    public IReadOnlyList<string> RemoveEnvironmentPrefixes { get; init; } = [];
}

public sealed record ProcessOutcome(int ExitCode, TimeSpan WallTime, IReadOnlyList<string> StandardErrorTail)
{
    public string ErrorSummary => StandardErrorTail.Count == 0
        ? $"exit code {ExitCode}"
        : $"exit code {ExitCode}: {string.Join(Environment.NewLine, StandardErrorTail)}";
}

/// <summary>
/// Starts child processes without a shell (arguments are passed as a list, never concatenated),
/// streams their output line by line and kills the whole process tree on cancellation.
/// </summary>
public static class ProcessRunner
{
    private const int StderrTailLines = 30;

    public static async Task<ProcessOutcome> RunAsync(
        ProcessSpec spec,
        Action<string>? onStandardOutput,
        Action<string>? onStandardError,
        CancellationToken ct,
        Func<Process, CancellationToken, Task>? monitor = null)
    {
        ct.ThrowIfCancellationRequested();

        var psi = new ProcessStartInfo(spec.FileName)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = spec.WorkingDirectory ?? string.Empty,
        };

        foreach (var argument in spec.Arguments)
        {
            psi.ArgumentList.Add(argument);
        }

        if (spec.RemoveEnvironmentPrefixes.Count > 0)
        {
            foreach (var key in psi.Environment.Keys.ToList())
            {
                if (spec.RemoveEnvironmentPrefixes.Any(p => key.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                {
                    psi.Environment.Remove(key);
                }
            }
        }

        foreach (var (key, value) in spec.Environment)
        {
            if (value is null)
            {
                psi.Environment.Remove(key);
            }
            else
            {
                psi.Environment[key] = value;
            }
        }

        var tail = new Queue<string>();
        using var process = new Process { StartInfo = psi };
        var stopwatch = Stopwatch.StartNew();
        if (!process.Start())
        {
            throw new InvalidOperationException($"Could not start '{spec.FileName}'.");
        }

        using var tracking = ChildProcessGuard.TrackScope(process);

        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
        }

        // Kill synchronously inside Cancel(), so closing the app never leaves orphaned children behind.
        using var killRegistration = ct.Register(() => Kill(process));
        using var monitorCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var monitorTask = monitor is null ? Task.CompletedTask : Task.Run(() => monitor(process, monitorCts.Token), CancellationToken.None);
        var stdoutTask = PumpAsync(process.StandardOutput, onStandardOutput);
        var stderrTask = PumpAsync(process.StandardError, line =>
        {
            lock (tail)
            {
                tail.Enqueue(line);
                if (tail.Count > StderrTailLines)
                {
                    tail.Dequeue();
                }
            }

            onStandardError?.Invoke(line);
        });

        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            stopwatch.Stop();
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15), CancellationToken.None).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }

            throw;
        }
        finally
        {
            await monitorCts.CancelAsync().ConfigureAwait(false);
        }

        // Grandchildren that inherited the pipes could keep them open; don't wait forever.
        await Task.WhenAny(Task.WhenAll(stdoutTask, stderrTask), Task.Delay(TimeSpan.FromSeconds(10), CancellationToken.None)).ConfigureAwait(false);
        try
        {
            await monitorTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        string[] tailCopy;
        lock (tail)
        {
            tailCopy = [.. tail];
        }

        return new ProcessOutcome(process.ExitCode, stopwatch.Elapsed, tailCopy);
    }

    /// <summary>Runs a process and returns its trimmed stdout, or null if it failed.</summary>
    public static async Task<string?> CaptureAsync(ProcessSpec spec, CancellationToken ct)
    {
        var output = new StringBuilder();
        var outcome = await RunAsync(spec, line => { lock (output) { output.AppendLine(line); } }, null, ct).ConfigureAwait(false);
        return outcome.ExitCode == 0 ? output.ToString().Trim() : null;
    }

    private static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }
    }

    /// <summary>Longer lines are cut off, so a child printing without newlines cannot exhaust the app's memory.</summary>
    public const int MaxLineChars = 64 * 1024;

    private static async Task PumpAsync(StreamReader reader, Action<string>? onLine)
    {
        try
        {
            await ReadLinesAsync(reader, onLine ?? (_ => { })).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>Splits the stream into lines like ReadLine, but never keeps more than <see cref="MaxLineChars"/> per line.</summary>
    internal static async Task ReadLinesAsync(TextReader reader, Action<string> onLine)
    {
        var buffer = new char[8192];
        var line = new StringBuilder();
        var truncated = false;
        var pendingCarriageReturn = false;

        void Emit()
        {
            onLine(truncated ? line + " … (line cut off: longer than 64K characters)" : line.ToString());
            line.Clear();
            truncated = false;
        }

        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory()).ConfigureAwait(false)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                var c = buffer[i];
                if (pendingCarriageReturn)
                {
                    pendingCarriageReturn = false;
                    if (c == '\n')
                    {
                        continue; // CR LF counts as one line break
                    }
                }

                if (c is '\n' or '\r')
                {
                    pendingCarriageReturn = c == '\r';
                    Emit();
                }
                else if (line.Length < MaxLineChars)
                {
                    line.Append(c);
                }
                else
                {
                    truncated = true;
                }
            }
        }

        if (line.Length > 0 || truncated)
        {
            Emit();
        }
    }
}
