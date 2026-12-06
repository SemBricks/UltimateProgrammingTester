using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Model;
using UltimateTests.Core.Toolchains;

namespace UltimateTests.Core.Running;

/// <summary>
/// Installs (if needed), builds and runs one benchmark configuration in a separate process and
/// collects its measurements. Never throws for benchmark failures: they end up in the result.
/// </summary>
public sealed class BenchmarkRunner(ToolchainRegistry registry)
{
    /// <summary>How many lines a test may print (besides the protocol) before further output is suppressed.</summary>
    public const int MaxOutputLinesPerRun = 200;

    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(10);

    public bool AutoInstallMissingRuntimes { get; set; } = true;

    public static int DefaultMultiThreadCount => Math.Max(1, Environment.ProcessorCount - 1);

    public async Task<RunResult> RunAsync(RunRequest request, IProgress<RunProgress>? progress, CancellationToken ct)
    {
        var result = new RunResult
        {
            StartedAt = DateTimeOffset.Now,
            BenchmarkId = request.Benchmark.Id,
            BenchmarkName = request.Benchmark.Name,
            Language = request.Language,
            Version = request.Version,
            ConfigurationName = request.ConfigurationName,
            Settings = new Dictionary<string, string>(request.Settings),
            Threads = request.Threads,
            CycleId = request.CycleId,
            CycleStartedAt = request.CycleStartedAt,
        };

        try
        {
            var toolchain = registry.Get(request.Language);
            result.LanguageName = toolchain.DisplayName;
            toolchain.ValidateVersion(request.Version);
            result.Parameters = request.Benchmark.NormalizeParameters(request.Parameters);
            request.Benchmark.CheckLanguageLimits(request.Language, result.Parameters);
            result.Settings = toolchain.NormalizeSettings(request.Settings);
            result.Strategy = request.Benchmark.StrategyParameter is { } sp && result.Parameters.TryGetValue(sp, out var strategy) ? strategy : null;
            result.Machine = MachineInfo.Description;
            if (request.Threads is < 1 or > 4096)
            {
                throw new ArgumentException("Thread count must be between 1 and 4096.");
            }

            var log = new CallbackProgress<string>(m => progress?.Report(new RunProgress(RunPhase.Building, m)));

            if (!toolchain.IsInstalled(request.Version))
            {
                if (!AutoInstallMissingRuntimes)
                {
                    throw new ToolchainException($"{toolchain.DisplayName} {request.Version} is not installed.");
                }

                progress?.Report(new RunProgress(RunPhase.Installing, $"{toolchain.DisplayName} {request.Version} is not installed yet — installing…"));
                await toolchain.InstallAsync(request.Version, new CallbackProgress<string>(m => progress?.Report(new RunProgress(RunPhase.Installing, m))), ct).ConfigureAwait(false);
            }

            progress?.Report(new RunProgress(RunPhase.Building, $"Preparing {toolchain.DisplayName} {request.Version}…"));
            var prepared = await toolchain.PrepareAsync(request.Benchmark, request.Version, request.Settings, log, ct).ConfigureAwait(false);

            var arguments = new List<string>(prepared.Arguments) { "--threads", request.Threads.ToString(CultureInfo.InvariantCulture) };
            foreach (var (key, value) in result.Parameters)
            {
                arguments.Add("--param");
                arguments.Add($"{key}={value}");
            }

            var spec = new ProcessSpec
            {
                FileName = prepared.FileName,
                Arguments = arguments,
                WorkingDirectory = prepared.WorkingDirectory,
                Environment = new Dictionary<string, string?>(prepared.Environment, StringComparer.OrdinalIgnoreCase),
                RemoveEnvironmentPrefixes = ToolchainBase.SanitizedEnvironmentPrefixes,
            };

            progress?.Report(new RunProgress(RunPhase.Running, $"Running on {request.Threads} thread(s)…", 0));
            string? resultJson = null;
            long hostPeak = 0;
            var freeTextLines = 0;

            // A test that prints in a loop must not flood the screen and the log file: pass on only the first lines.
            void ReportOutput(string text)
            {
                var count = Interlocked.Increment(ref freeTextLines);
                if (count <= MaxOutputLinesPerRun)
                {
                    progress?.Report(new RunProgress(RunPhase.Running, text));
                }
                else if (count == MaxOutputLinesPerRun + 1)
                {
                    progress?.Report(new RunProgress(RunPhase.Running,
                        $"(the test printed more than {MaxOutputLinesPerRun} lines — further output of this run is not shown)"));
                }
            }

            var outcome = await ProcessRunner.RunAsync(
                spec,
                line =>
                {
                    if (ResultProtocol.TryParseProgress(line, out var done, out var total) && total > 0)
                    {
                        progress?.Report(new RunProgress(RunPhase.Running, $"Running… {done:N0} / {total:N0}", (double)done / total));
                    }
                    else if (ResultProtocol.TryGetResultJson(line, out var json))
                    {
                        resultJson = json;
                    }
                    else if (line != "READY")
                    {
                        ReportOutput("output: " + line);
                    }
                },
                line => ReportOutput("stderr: " + line),
                ct,
                async (process, token) => hostPeak = await SamplePeakMemoryAsync(process, token).ConfigureAwait(false)).ConfigureAwait(false);

            result.ProcessWallMs = outcome.WallTime.TotalMilliseconds;
            result.HostPeakMemoryBytes = hostPeak > 0 ? hostPeak : null;

            if (outcome.ExitCode != 0)
            {
                throw new InvalidOperationException($"Benchmark process failed ({outcome.ErrorSummary}).");
            }

            if (resultJson is null)
            {
                throw new InvalidDataException("Benchmark process exited without reporting a RESULT line.");
            }

            ResultProtocol.Apply(resultJson, result);
            result.Runtime ??= prepared.ToolchainDescription;
            result.PeakMemoryBytes ??= result.HostPeakMemoryBytes;
            if (result.Valid == false)
            {
                throw new InvalidDataException("Checksum mismatch: the benchmark produced a wrong result.");
            }

            result.Status = RunStatus.Succeeded;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            result.Status = RunStatus.Cancelled;
            result.Error = "Cancelled by user.";
        }
        catch (Exception ex)
        {
            result.Status = RunStatus.Failed;
            result.Error = ex.Message;
        }

        result.FinishedAt = DateTimeOffset.Now;
        progress?.Report(new RunProgress(RunPhase.Finished, $"{result.Status}: {request.ConfigurationName}", 1));
        return result;
    }

    /// <summary>Polls the OS-tracked peak working set of the child until it exits.</summary>
    private static async Task<long> SamplePeakMemoryAsync(Process process, CancellationToken ct)
    {
        long peak = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                process.Refresh();
                if (process.HasExited)
                {
                    break;
                }

                peak = Math.Max(peak, Math.Max(process.PeakWorkingSet64, process.WorkingSet64));
                await Task.Delay(SampleInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }
        catch (NotSupportedException)
        {
        }

        return peak;
    }
}
