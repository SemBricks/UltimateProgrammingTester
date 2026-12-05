using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Media;
using Avalonia.Threading;
using UltimateTests.Core.Custom;
using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Model;
using UltimateTests.Core.Running;

namespace UltimateTests.App.ViewModels;

/// <summary>The "Custom tests" tab: create your own test and write its code per language.</summary>
public sealed partial class CustomTestsViewModel : ViewModelBase
{
    private readonly CustomTestStore _store;
    private readonly IReadOnlyList<ToolchainViewModel> _toolchains;
    private readonly ObservableCollection<ConfigurationViewModel> _configurations;
    private readonly Action<string?> _testsChanged;
    private readonly Action<string> _openInRunTab;
    private readonly Action<string> _log;
    private CustomTestDefinition? _selectedTest;
    private CustomCodeViewModel? _selectedLanguage;
    private string _name = string.Empty;
    private string _description = string.Empty;
    private string _parameterLabel = string.Empty;
    private string _defaultN = string.Empty;
    private string _status = string.Empty;
    private bool _isBusy;
    private bool _metaDirty;
    private CancellationTokenSource? _cts;

    public CustomTestsViewModel(
        CustomTestStore store,
        IReadOnlyList<ToolchainViewModel> toolchains,
        ObservableCollection<ConfigurationViewModel> configurations,
        Action<string?> testsChanged,
        Action<string> openInRunTab,
        Action<string> log)
    {
        _store = store;
        _toolchains = toolchains;
        _configurations = configurations;
        _testsChanged = testsChanged;
        _openInRunTab = openInRunTab;
        _log = log;

        NewCommand = new RelayCommand(CreateTest, () => !IsBusy);
        DuplicateCommand = new RelayCommand(DuplicateTest, () => !IsBusy && SelectedTest is not null);
        DeleteCommand = new RelayCommand(DeleteTest, () => !IsBusy && SelectedTest is not null);
        SaveCommand = new RelayCommand(() => Save(announce: true), () => !IsBusy && SelectedTest is not null);
        UseInRunTabCommand = new RelayCommand(() =>
        {
            if (Save(announce: false) && SelectedTest is not null)
            {
                _openInRunTab(SelectedTest.Id);
            }
        }, () => !IsBusy && SelectedTest is not null);
        CheckSelectedCommand = new AsyncRelayCommand(() => CheckAsync([SelectedLanguage!]), () => !IsBusy && SelectedLanguage is not null);
        CheckAllCommand = new AsyncRelayCommand(() => CheckAsync(Languages.ToList()), () => !IsBusy && SelectedTest is not null);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy);
        ResetCodeCommand = new RelayCommand(() =>
        {
            if (SelectedLanguage is { } language)
            {
                language.Code = _store.TemplateUserCode(language.LanguageId);
            }
        }, () => SelectedLanguage is not null);

        Reload(null);
    }

    public ObservableCollection<CustomTestDefinition> Tests { get; } = [];
    public ObservableCollection<CustomCodeViewModel> Languages { get; } = [];

    public RelayCommand NewCommand { get; }
    public RelayCommand DuplicateCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand UseInRunTabCommand { get; }
    public AsyncRelayCommand CheckSelectedCommand { get; }
    public AsyncRelayCommand CheckAllCommand { get; }
    public RelayCommand CancelCommand { get; }
    public RelayCommand ResetCodeCommand { get; }

    public bool HasTests => Tests.Count > 0;
    public bool HasSelection => SelectedTest is not null;

    public CustomTestDefinition? SelectedTest
    {
        get => _selectedTest;
        set
        {
            if (_selectedTest == value)
            {
                return;
            }

            if (_selectedTest is not null && IsDirty)
            {
                Save(announce: false);
            }

            _selectedTest = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasSelection));
            LoadSelected();
            NotifyCommands();
        }
    }

    public CustomCodeViewModel? SelectedLanguage
    {
        get => _selectedLanguage;
        set
        {
            if (SetField(ref _selectedLanguage, value))
            {
                CheckSelectedCommand.NotifyCanExecuteChanged();
                ResetCodeCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public string Name
    {
        get => _name;
        set
        {
            if (SetField(ref _name, value ?? string.Empty))
            {
                _metaDirty = true;
            }
        }
    }

    public string Description
    {
        get => _description;
        set
        {
            if (SetField(ref _description, value ?? string.Empty))
            {
                _metaDirty = true;
            }
        }
    }

    public string ParameterLabel
    {
        get => _parameterLabel;
        set
        {
            if (SetField(ref _parameterLabel, value ?? string.Empty))
            {
                _metaDirty = true;
            }
        }
    }

    public string DefaultN
    {
        get => _defaultN;
        set
        {
            if (SetField(ref _defaultN, value ?? string.Empty))
            {
                _metaDirty = true;
            }
        }
    }

    public string Status
    {
        get => _status;
        private set => SetField(ref _status, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetField(ref _isBusy, value))
            {
                NotifyCommands();
            }
        }
    }

    private bool IsDirty => _metaDirty || Languages.Any(l => l.IsDirty);

    /// <summary>Saves pending edits (called when the app closes or the tab is left).</summary>
    public void SaveIfDirty()
    {
        if (SelectedTest is not null && IsDirty)
        {
            Save(announce: false);
        }
    }

    private void Reload(string? select)
    {
        var tests = _store.List();
        Tests.ReplaceAll(tests);
        OnPropertyChanged(nameof(HasTests));
        _selectedTest = null;
        SelectedTest = tests.FirstOrDefault(t => t.Id == select) ?? tests.FirstOrDefault();
    }

    private void LoadSelected()
    {
        var test = SelectedTest;
        if (test is null)
        {
            Languages.Clear();
            SelectedLanguage = null;
            Status = "Create a test with “+ New test”.";
            return;
        }

        _name = test.Name;
        _description = test.Description;
        _parameterLabel = test.ParameterLabel;
        _defaultN = test.DefaultN.ToString(CultureInfo.InvariantCulture);
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Description));
        OnPropertyChanged(nameof(ParameterLabel));
        OnPropertyChanged(nameof(DefaultN));
        _metaDirty = false;

        var previous = SelectedLanguage?.LanguageId;
        Languages.ReplaceAll(_store.Languages
            .Where(l => _toolchains.Any(t => t.Id == l))
            .Select(l =>
            {
                var toolchain = _toolchains.First(t => t.Id == l);
                var template = _store.Template(l);
                return new CustomCodeViewModel(l, toolchain, template, _store.ReadUserCode(test.Id, l), _configurations);
            }));
        SelectedLanguage = Languages.FirstOrDefault(l => l.LanguageId == previous) ?? Languages.FirstOrDefault();
        Status = $"Edit the work function per language. “Check” compiles it (or syntax-checks Python/Node.js) and test-runs it with a small N.";
    }

    private void CreateTest()
    {
        SaveIfDirty();
        var test = _store.Create($"My test {Tests.Count + 1}");
        _testsChanged(test.Id);
        Reload(test.Id);
        Status = "New test created with a working example in every language. Rename it and write your own code.";
    }

    private void DuplicateTest()
    {
        if (SelectedTest is null || !Save(announce: false))
        {
            return;
        }

        var copy = _store.Duplicate(SelectedTest.Id, SelectedTest.Name + " (copy)");
        _testsChanged(copy.Id);
        Reload(copy.Id);
        Status = "Duplicated.";
    }

    private void DeleteTest()
    {
        if (SelectedTest is not { } test)
        {
            return;
        }

        _metaDirty = false;
        foreach (var language in Languages)
        {
            language.MarkSaved();
        }

        _store.Delete(test.Id);
        _testsChanged(null);
        Reload(null);
        Status = $"Deleted “{test.Name}”. Its earlier results stay available in Reports.";
    }

    private bool Save(bool announce)
    {
        if (SelectedTest is not { } test)
        {
            return false;
        }

        var digits = new string(DefaultN.Where(char.IsAsciiDigit).ToArray());
        if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1)
        {
            Status = "Default N must be a whole number of at least 1.";
            return false;
        }

        test.Name = Name;
        test.Description = Description;
        test.ParameterLabel = ParameterLabel;
        test.DefaultN = n;
        try
        {
            _store.Save(test, Languages.ToDictionary(l => l.LanguageId, l => l.Code));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            Status = "Could not save: " + ex.Message;
            return false;
        }

        _metaDirty = false;
        foreach (var language in Languages)
        {
            language.MarkSaved();
        }

        _testsChanged(test.Id);
        var index = Tests.IndexOf(test);
        if (index >= 0)
        {
            // Refresh the list entry (name may have changed) without losing the selection.
            Tests[index] = test;
            _selectedTest = test;
            OnPropertyChanged(nameof(SelectedTest));
        }

        if (announce)
        {
            Status = $"Saved “{test.Name}”. It is available on the Run tab.";
        }

        return true;
    }

    /// <summary>Compiles (or syntax-checks) and quick-runs each language, then compares the checksums.</summary>
    private async Task CheckAsync(IReadOnlyList<CustomCodeViewModel> languages)
    {
        if (SelectedTest is null || !Save(announce: false))
        {
            return;
        }

        var benchmark = BenchmarkCatalog.Load(_store.TestsRoot).FirstOrDefault(b => b.Id == SelectedTest.Id);
        if (benchmark is null)
        {
            Status = "Could not load the saved test.";
            return;
        }

        IsBusy = true;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var runner = new BenchmarkRunner(new Core.Toolchains.ToolchainRegistry(_toolchains.Select(t => t.Toolchain)));
        var quickN = Math.Min(SelectedTest.DefaultN, 100_000).ToString(CultureInfo.InvariantCulture);
        try
        {
            foreach (var language in languages)
            {
                if (token.IsCancellationRequested)
                {
                    break;
                }

                SelectedLanguage = language;
                var configuration = language.Configuration;
                if (configuration is null)
                {
                    language.SetResult(CheckState.Failed, $"No {language.DisplayName} configuration on the Run tab — add one there first.", null);
                    continue;
                }

                language.SetResult(CheckState.Running, $"Checking with {configuration.Name}…", null);
                Status = $"Checking {language.DisplayName}…";
                var output = new StringBuilder();
                var request = new RunRequest(
                    benchmark, language.LanguageId, configuration.Model.Version, new Dictionary<string, string>(configuration.Model.Settings),
                    new Dictionary<string, string> { ["n"] = quickN }, 1, configuration.Name);
                var progress = new CallbackProgress<RunProgress>(p =>
                {
                    lock (output)
                    {
                        if (p.Phase != RunPhase.Running || p.Fraction is null)
                        {
                            output.AppendLine(p.Message);
                        }
                    }
                });

                var result = await Task.Run(() => runner.RunAsync(request, progress, token), CancellationToken.None);
                string log;
                lock (output)
                {
                    log = output.ToString();
                }

                _log($"--- Custom test check: {benchmark.Name} · {configuration.Name} ---{Environment.NewLine}{log.TrimEnd()}");
                if (result.Status == RunStatus.Succeeded)
                {
                    language.SetResult(CheckState.Ok,
                        $"✓ Compiled and ran with N = {long.Parse(quickN, CultureInfo.InvariantCulture):N0}: result {result.Checksum} in {Core.Reporting.Metrics.FormatMs(result.ElapsedMs ?? 0)}",
                        result.Checksum);
                }
                else
                {
                    language.SetResult(result.Status == RunStatus.Cancelled ? CheckState.None : CheckState.Failed,
                        $"✗ {result.Error}", null, ExtractErrors(log + Environment.NewLine + result.Error, language.Template.UserFile));
                }
            }

            CompareChecksums();
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            IsBusy = false;
            foreach (var toolchain in _toolchains)
            {
                toolchain.RefreshInstalledFlags(updateStatus: false);
            }
        }
    }

    private void CompareChecksums()
    {
        var ok = Languages.Where(l => l.State == CheckState.Ok && l.Checksum is not null).ToList();
        var failed = Languages.Count(l => l.State == CheckState.Failed);
        var groups = ok.GroupBy(l => l.Checksum).OrderByDescending(g => g.Count()).ToList();
        foreach (var language in ok)
        {
            language.MatchesMajority = groups.Count <= 1 || language.Checksum == groups[0].Key;
        }

        Status = groups.Count switch
        {
            0 => failed > 0 ? $"{failed} language(s) have errors — see the messages below the editor." : "Nothing checked.",
            1 when ok.Count > 1 => $"All {ok.Count} checked languages return the same result ({groups[0].Key}) — the test is apples to apples." +
                                   (failed > 0 ? $" {failed} language(s) still have errors." : string.Empty),
            1 => $"Checked: result {groups[0].Key}." + (failed > 0 ? $" {failed} language(s) have errors." : string.Empty),
            _ => $"Results differ between languages: {string.Join("; ", groups.Select(g => $"{string.Join(", ", g.Select(l => l.DisplayName))} → {g.Key}"))}. " +
                 "Make the code do the same work in every language for a fair comparison.",
        };
    }

    /// <summary>Picks the compiler/interpreter lines that mention the user's file, so errors are easy to find.</summary>
    private static IReadOnlyList<CodeError> ExtractErrors(string output, string userFile)
    {
        var fileName = Path.GetFileName(userFile);
        var errors = new List<CodeError>();
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || !line.Contains(fileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Drop the long work-folder path in front of the file name: "C:/.../src/user.rs:22:6: ..." becomes "user.rs:22:6: ...".
            var start = line.IndexOf(fileName, StringComparison.OrdinalIgnoreCase);
            var pathStart = start > 0 ? line.LastIndexOfAny([' ', '>', '\t', '"', '\''], start - 1) : -1;
            if (start > 0 && line[(pathStart + 1)..start].IndexOfAny(['\\', '/']) >= 0)
            {
                line = line[..(pathStart + 1)] + line[start..];
            }

            var match = LineNumberRegex().Match(line[line.IndexOf(fileName, StringComparison.OrdinalIgnoreCase)..]);
            var number = match.Success ? int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            if (errors.All(e => e.Text != line))
            {
                errors.Add(new CodeError(number, line.Length > 400 ? line[..400] + "…" : line));
            }
        }

        return errors.Take(30).ToList();
    }

    private void NotifyCommands()
    {
        NewCommand.NotifyCanExecuteChanged();
        DuplicateCommand.NotifyCanExecuteChanged();
        DeleteCommand.NotifyCanExecuteChanged();
        SaveCommand.NotifyCanExecuteChanged();
        UseInRunTabCommand.NotifyCanExecuteChanged();
        CheckSelectedCommand.NotifyCanExecuteChanged();
        CheckAllCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
    }

    // file.rs:12:5 · file.cs(12,5) · file.py", line 12 · file.java:12 · file.go:12:3
    [GeneratedRegex(@"(?:[:(]|"",\s*line\s+)(\d{1,6})")]
    private static partial Regex LineNumberRegex();
}

public enum CheckState
{
    None,
    Running,
    Ok,
    Failed,
}

/// <summary>A compiler/interpreter message about the user's code; Line is 0 when unknown.</summary>
public sealed record CodeError(int Line, string Text)
{
    public bool HasLine => Line > 0;
    public string LineText => Line > 0 ? $"line {Line}" : string.Empty;
}

/// <summary>The user's code for one language inside a custom test.</summary>
public sealed class CustomCodeViewModel : ViewModelBase
{
    private string _code;
    private string _savedCode;
    private string _result = "Not checked yet.";
    private CheckState _state;
    private string? _checksum;
    private bool _matchesMajority = true;
    private ConfigurationViewModel? _configuration;
    private string _caret = string.Empty;

    public CustomCodeViewModel(string languageId, ToolchainViewModel toolchain, CustomLanguageTemplate template, string code, ObservableCollection<ConfigurationViewModel> configurations)
    {
        LanguageId = languageId;
        Toolchain = toolchain;
        Template = template;
        _code = code;
        _savedCode = code;
        AllConfigurations = configurations;
        _configuration = configurations.FirstOrDefault(c => c.Model.Language == languageId);
    }

    public string LanguageId { get; }
    public ToolchainViewModel Toolchain { get; }
    public CustomLanguageTemplate Template { get; }
    public string DisplayName => Toolchain.DisplayName;
    public IBrush Color => LanguageColors.For(LanguageId);
    public ObservableCollection<ConfigurationViewModel> AllConfigurations { get; }
    public ObservableCollection<CodeError> Errors { get; } = [];
    public bool HasErrors => Errors.Count > 0;

    public string Signature => LanguageId switch
    {
        "csharp" => "public static long Work(long n, int thread, int threads)",
        "rust" => "pub fn work(n: i64, thread: i64, threads: i64) -> i64",
        "java" => "public static long work(long n, int thread, int threads)",
        "go" => "func work(n int64, thread int, threads int) int64",
        "c" or "cpp" => "int64_t work(int64_t n, int thread, int threads)",
        "node" => "function work(n, thread, threads) → Number",
        "python" => "def work(n, thread, threads) -> int",
        _ => "work(n, thread, threads)",
    };

    public string Code
    {
        get => _code;
        set
        {
            if (SetField(ref _code, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(IsDirty));
                OnPropertyChanged(nameof(TabLabel));
            }
        }
    }

    public bool IsDirty => _code != _savedCode;

    public string TabLabel => (IsDirty ? "● " : string.Empty) + DisplayName + _state switch
    {
        CheckState.Ok => MatchesMajority ? "  ✓" : "  ≠",
        CheckState.Failed => "  ✗",
        _ => string.Empty,
    };

    /// <summary>Which configuration (version + settings) "Check" uses for this language.</summary>
    public ConfigurationViewModel? Configuration
    {
        get => _configuration;
        set => SetField(ref _configuration, value);
    }

    public IEnumerable<ConfigurationViewModel> Configurations => AllConfigurations.Where(c => c.Model.Language == LanguageId);

    public string Result
    {
        get => _result;
        private set => SetField(ref _result, value);
    }

    public CheckState State
    {
        get => _state;
        private set
        {
            if (SetField(ref _state, value))
            {
                OnPropertyChanged(nameof(TabLabel));
            }
        }
    }

    public string? Checksum
    {
        get => _checksum;
        private set => SetField(ref _checksum, value);
    }

    public bool MatchesMajority
    {
        get => _matchesMajority;
        set
        {
            if (SetField(ref _matchesMajority, value))
            {
                OnPropertyChanged(nameof(TabLabel));
                if (!value && State == CheckState.Ok)
                {
                    Result += "  ≠ differs from the other languages";
                }
            }
        }
    }

    public string Caret
    {
        get => _caret;
        set => SetField(ref _caret, value ?? string.Empty);
    }

    public void MarkSaved()
    {
        _savedCode = _code;
        OnPropertyChanged(nameof(IsDirty));
        OnPropertyChanged(nameof(TabLabel));
    }

    public void SetResult(CheckState state, string message, string? checksum, IReadOnlyList<CodeError>? errors = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        State = state;
        Result = message;
        Checksum = checksum;
        _matchesMajority = true;
        Errors.ReplaceAll(errors ?? []);
        OnPropertyChanged(nameof(HasErrors));
        OnPropertyChanged(nameof(TabLabel));
    }
}
