using System.Diagnostics;
using Avalonia;
using NinjaVideo.Compositing;

namespace NinjaVideo.App;

internal static class Program
{
    public static readonly long StartupTimestamp = Stopwatch.GetTimestamp();
    public static bool SmokeStartupMode { get; private set; }
    public static string? SmokeOutputPath { get; private set; }

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0].Equals("--export-worker", StringComparison.OrdinalIgnoreCase))
        {
            return ExportWorkerRunner.RunFromArgsAsync(args).GetAwaiter().GetResult();
        }

        foreach (string arg in args)
        {
            if (arg.Equals("--smoke-startup", StringComparison.OrdinalIgnoreCase))
            {
                SmokeStartupMode = true;
            }
            else if (arg.StartsWith("--smoke-startup=", StringComparison.OrdinalIgnoreCase))
            {
                SmokeStartupMode = true;
                SmokeOutputPath = arg["--smoke-startup=".Length..];
            }
        }
        if (SmokeStartupMode)
        {
            var watchdog = new Thread(() =>
            {
                Thread.Sleep(TimeSpan.FromSeconds(10));
                Environment.Exit(2);
            })
            {
                IsBackground = true,
                Name = "SmokeStartupWatchdog"
            };
            watchdog.Start();
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();
}
