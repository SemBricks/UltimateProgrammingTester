using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using UltimateTests.App.ViewModels;
using UltimateTests.App.Views;
using UltimateTests.Core;
using UltimateTests.Core.Infrastructure;
using UltimateTests.Core.Toolchains;

namespace UltimateTests.App;

public sealed class App : Application
{
    private SecureDownloader? _downloader;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var paths = AppPaths.CreateDefault();
            paths.EnsureCreated();
            _downloader = new SecureDownloader();
            var registry = ToolchainRegistry.CreateDefault(paths, _downloader);
            var viewModel = new MainViewModel(paths, registry);

            // Never lose an unexpected error silently: write it to the log file.
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception ex)
                {
                    viewModel.LogError("app", ex);
                }
            };
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                viewModel.LogError("background task", e.Exception);
                e.SetObserved();
            };
            Avalonia.Threading.Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                viewModel.LogError("UI", e.Exception);
                e.Handled = true;
            };

            desktop.MainWindow = new MainWindow { DataContext = viewModel };
            desktop.ShutdownRequested += (_, _) => viewModel.Shutdown();
            desktop.Exit += (_, _) => _downloader?.Dispose();
            viewModel.Initialize();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
