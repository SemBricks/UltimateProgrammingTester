using UltimateTests.Core;
using UltimateTests.Core.Custom;
using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Model;
using UltimateTests.Core.Running;
using UltimateTests.Core.Storage;
using UltimateTests.Core.Toolchains;

// Command-line front-end. Usage:
//   upt list
//   upt versions <language>
//   upt install <language> <version>
//   upt uninstall <language> <version>
//   upt run <benchmark> <language> <version> [--threads single|multi|<n>] [--param k=v]... [--set k=v]... [--no-install]
//   upt results [--csv <file>]
//   upt custom new <name> | list | check <id> <language> <version> [--set k=v]... | delete <id>

ChildProcessGuard.Install();
var paths = AppPaths.CreateDefault();
paths.EnsureCreated();
using var downloader = new SecureDownloader();
var registry = ToolchainRegistry.CreateDefault(paths, downloader);
var customTests = new CustomTestStore(paths);
var benchmarks = BenchmarkCatalog.Load(paths.BenchmarksRoot, Console.Error.WriteLine)
    .Concat(BenchmarkCatalog.Load(customTests.TestsRoot, Console.Error.WriteLine)).ToList();
var results = new JsonFileStore<RunResult>(paths.ResultsFile);

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

var log = new CallbackProgress<string>(Console.WriteLine);

try
{
    switch (args.FirstOrDefault())
    {
        case "list":
            Console.WriteLine($"Data folder: {paths.DataRoot}");
            foreach (var b in benchmarks)
            {
                Console.WriteLine($"{b.Id,-16} {b.Name}  [{string.Join(", ", b.Implementations.Keys)}]");
                foreach (var p in b.Parameters)
                {
                    Console.WriteLine($"    --param {p.Key}=<{(p.IsChoice ? string.Join("|", p.Options!) : "integer")}>  (default {p.Default})  {p.Label}");
                }
            }

            foreach (var t in registry.All)
            {
                Console.WriteLine($"{t.Id,-16} {t.DisplayName}");
                foreach (var s in t.Settings)
                {
                    Console.WriteLine($"    --set {s.Key}=<{string.Join("|", s.Options)}>  (default {s.Default})  {s.Label}");
                }
            }

            return 0;

        case "versions" when args.Length >= 2:
        {
            var toolchain = registry.Get(args[1]);
            foreach (var v in await toolchain.GetAvailableVersionsAsync(cts.Token))
            {
                Console.WriteLine($"{(v.IsInstalled ? "*" : " ")} {v.Version,-12} {v.Label,-28} {v.Notes}");
            }

            return 0;
        }

        case "install" when args.Length >= 3:
            await registry.Get(args[1]).InstallAsync(args[2], log, cts.Token);
            return 0;

        case "uninstall" when args.Length >= 3:
            await registry.Get(args[1]).UninstallAsync(args[2], log, cts.Token);
            return 0;

        case "code" when args.Length >= 5:
        {
            // upt code <benchmark> <language> <version> <strategy> [--set k=v]...
            var benchmark = benchmarks.FirstOrDefault(b => b.Id == args[1]) ?? throw new ArgumentException($"Unknown benchmark '{args[1]}'.");
            var settings = new Dictionary<string, string>();
            for (var i = 5; i + 1 < args.Length; i += 2)
            {
                if (args[i] == "--set")
                {
                    AddPair(settings, args[i + 1]);
                }
            }

            Console.WriteLine(benchmark.ReadStrategySource(args[2], args[4]));
            Console.WriteLine();
            var listing = await registry.Get(args[2]).DisassembleAsync(benchmark, args[3], settings, args[4], log, cts.Token);
            Console.WriteLine($"== {listing.Title}");
            Console.WriteLine(listing.Text);
            Console.WriteLine($"-- {listing.Note}");
            return 0;
        }

        case "custom" when args.Length >= 2:
            return await CustomAsync(args);

        case "run" when args.Length >= 4:
            return await RunAsync(args);

        case "results":
        {
            var all = results.Load();
            var csvIndex = Array.IndexOf(args, "--csv");
            if (csvIndex > 0 && csvIndex + 1 < args.Length)
            {
                await using var writer = new StreamWriter(args[csvIndex + 1]);
                CsvExporter.Write(writer, all);
                Console.WriteLine($"Wrote {all.Count} results to {args[csvIndex + 1]}");
            }
            else
            {
                foreach (var r in all)
                {
                    Print(r);
                }
            }

            return 0;
        }

        default:
            Console.WriteLine("""
                upt list
                upt versions <language>
                upt install <language> <version>
                upt uninstall <language> <version>
                upt code <benchmark> <language> <version> <strategy> [--set k=v]...
                upt run <benchmark> <language> <version> [--threads single|multi|<n>] [--param k=v]... [--set k=v]... [--no-install]
                upt custom new <name> | list | check <id> <language> <version> [--set k=v]... | delete <id>
                upt results [--csv <file>]
                """);
            return 1;
    }
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Cancelled.");
    return 130;
}
catch (Exception ex)
{
    Console.Error.WriteLine("Error: " + ex.Message);
    return 1;
}

async Task<int> CustomAsync(string[] a)
{
    switch (a[1])
    {
        case "new" when a.Length >= 3:
        {
            var def = customTests.Create(string.Join(' ', a.Skip(2)));
            Console.WriteLine($"Created {def.Id} \"{def.Name}\" in {Path.Combine(customTests.TestsRoot, def.Id)}");
            foreach (var language in customTests.Languages)
            {
                Console.WriteLine($"  {language,-8} edit {Path.Combine(customTests.TestsRoot, def.Id, language, customTests.Template(language).UserFile)}");
            }

            return 0;
        }

        case "list":
            foreach (var def in customTests.List())
            {
                Console.WriteLine($"{def.Id}  {def.Name}  (default N {def.DefaultN:N0}, modified {def.Modified:yyyy-MM-dd HH:mm})");
            }

            return 0;

        case "delete" when a.Length >= 3:
            customTests.Delete(a[2]);
            Console.WriteLine($"Deleted {a[2]}.");
            return 0;

        case "check" when a.Length >= 5:
        {
            // Compiles (or syntax-checks) the user's code exactly like a run would, and prints the compiler output.
            var benchmark = benchmarks.FirstOrDefault(b => b.Id == a[2]) ?? throw new ArgumentException($"Unknown custom test '{a[2]}'.");
            var settings = new Dictionary<string, string>();
            for (var i = 5; i + 1 < a.Length; i += 2)
            {
                if (a[i] == "--set")
                {
                    AddPair(settings, a[i + 1]);
                }
            }

            try
            {
                await registry.Get(a[3]).PrepareAsync(benchmark, a[4], settings, log, cts.Token);
                Console.WriteLine("OK — compiled without errors.");
                return 0;
            }
            catch (ToolchainException ex)
            {
                Console.Error.WriteLine("FAILED: " + ex.Message);
                return 1;
            }
        }

        default:
            throw new ArgumentException("Usage: upt custom new <name> | list | check <id> <language> <version> | delete <id>");
    }
}

async Task<int> RunAsync(string[] a)
{
    var benchmark = benchmarks.FirstOrDefault(b => b.Id == a[1]) ?? throw new ArgumentException($"Unknown benchmark '{a[1]}'.");
    var parameters = new Dictionary<string, string>();
    var settings = new Dictionary<string, string>();
    var threads = 1;
    var runner = new BenchmarkRunner(registry);

    for (var i = 4; i < a.Length; i++)
    {
        switch (a[i])
        {
            case "--threads" when i + 1 < a.Length:
                var t = a[++i];
                threads = t switch
                {
                    "single" => 1,
                    "multi" => BenchmarkRunner.DefaultMultiThreadCount,
                    _ => int.Parse(t, System.Globalization.CultureInfo.InvariantCulture),
                };
                break;
            case "--param" when i + 1 < a.Length:
                AddPair(parameters, a[++i]);
                break;
            case "--set" when i + 1 < a.Length:
                AddPair(settings, a[++i]);
                break;
            case "--no-install":
                runner.AutoInstallMissingRuntimes = false;
                break;
            default:
                throw new ArgumentException($"Unknown option '{a[i]}'.");
        }
    }

    var request = new RunRequest(benchmark, a[2], a[3], settings, parameters, threads, $"{a[2]} {a[3]}");
    var lastFraction = -1.0;
    var progress = new CallbackProgress<RunProgress>(p =>
    {
        if (p.Phase == RunPhase.Running && p.Fraction is { } f)
        {
            if (f - lastFraction >= 0.05 || f >= 1)
            {
                lastFraction = f;
                Console.WriteLine($"  {f:P0}");
            }
        }
        else
        {
            Console.WriteLine(p.Message);
        }
    });

    var result = await runner.RunAsync(request, progress, cts.Token);
    var all = results.Load();
    all.Add(result);
    results.Save(all);
    Print(result);
    return result.Status == RunStatus.Succeeded ? 0 : 1;
}

static void AddPair(Dictionary<string, string> target, string pair)
{
    var eq = pair.IndexOf('=');
    if (eq <= 0)
    {
        throw new ArgumentException($"Expected key=value, got '{pair}'.");
    }

    target[pair[..eq]] = pair[(eq + 1)..];
}

static void Print(RunResult r)
{
    Console.WriteLine(
        $"{r.StartedAt:yyyy-MM-dd HH:mm:ss}  {r.LanguageName} {r.Version}  [{r.SettingsText}]  {r.ParametersText}  threads={r.Threads}  {r.Status}");
    if (r.Status == RunStatus.Succeeded)
    {
        Console.WriteLine(
            $"    time {r.ElapsedMs:N1} ms (process {r.ProcessWallMs:N1} ms)  peak memory {r.PeakMemoryBytes / 1048576.0:N1} MB " +
            $"(host-sampled {r.HostPeakMemoryBytes / 1048576.0:N1} MB)  leaked {r.LeakedBytes:N0} B  allocated {r.AllocatedBytes:N0} B");
        Console.WriteLine($"    {r.Runtime} · checksum {r.Checksum}");
    }
    else
    {
        Console.WriteLine($"    {r.Error}");
    }
}
