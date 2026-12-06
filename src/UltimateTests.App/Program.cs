using Avalonia;

namespace UltimateTests.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsLinux())
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            {
                Console.Error.WriteLine(
                    "Ultimate Programming Tester needs a graphical desktop, but no display was found (DISPLAY is not set).\n" +
                    "On a server or over SSH, use the command-line version instead: ./upt list");
                return 1;
            }
        }

        UltimateTests.Core.Infrastructure.ChildProcessGuard.Install();
        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Ultimate Programming Tester could not start its window: " + ex.Message);
            return 1;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
