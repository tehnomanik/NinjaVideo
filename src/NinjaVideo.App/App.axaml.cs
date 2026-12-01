using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using NinjaVideo.App.ViewModels;
using NinjaVideo.Audio;
using NinjaVideo.Compositing;
using NinjaVideo.Core;
using NinjaVideo.Media;

namespace NinjaVideo.App;

public partial class App : Application
{
    private ProjectSession? _session;
    private CrashRecoveryService? _crashService;
    private MediaImportService? _mediaService;
    private MiniaudioOutput? _audioOutput;
    private AudioReaderCache? _audioReaders;
    private AudioFeeder? _audioFeeder;
    private GlobalFramePool? _framePool;
    private PreviewFrameResolver? _frameResolver;
    private PlaybackController? _playback;
    private bool _handlingCrash;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var paths = new AppDataPaths();
        paths.EnsureDirectoriesExist();

        _crashService = new CrashRecoveryService(paths);
        _session = new ProjectSession(paths);
        _mediaService = new MediaImportService(
            paths,
            action =>
            {
                if (Dispatcher.UIThread.CheckAccess())
                    action();
                else
                    Dispatcher.UIThread.Post(action);
            });

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var pendingRecovery = _crashService.CheckPendingRecovery();
            var vm = new MainWindowViewModel(_session, _crashService, _mediaService, playback: null, pendingRecovery);
            var mainWindow = new MainWindow
            {
                DataContext = vm
            };

            mainWindow.Opened += (_, _) =>
            {
                var elapsedMs = Stopwatch.GetElapsedTime(Program.StartupTimestamp).TotalMilliseconds;
                vm.ColdStartMs = elapsedMs;

                if (Program.SmokeStartupMode)
                {
                    if (!string.IsNullOrWhiteSpace(Program.SmokeOutputPath))
                    {
                        File.WriteAllText(Program.SmokeOutputPath, $"{elapsedMs:F1} ms");
                    }
                    Dispatcher.UIThread.Post(() => desktop.Shutdown(0));
                    return;
                }

                // Initialize audio/compositor playback engine off the cold-start critical path
                _ = Task.Run(() =>
                {
                    InitializePlaybackEngine();
                    if (_playback is not null)
                    {
                        Dispatcher.UIThread.Post(() => vm.AttachPlayback(_playback));
                    }
                });
            };

            desktop.MainWindow = mainWindow;
            desktop.ShutdownRequested += (_, _) =>
            {
                _playback?.Dispose();
                _frameResolver?.Dispose();
                _framePool?.Dispose();
                _audioFeeder?.Dispose();
                _audioReaders?.Dispose();
                _audioOutput?.Dispose();
                _mediaService?.Dispose();
                _session?.Dispose();
            };
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void InitializePlaybackEngine()
    {
        if (_session is null || _mediaService is null) return;
        _mediaService.WarmHardwareProbeInBackground();
        _audioOutput = new MiniaudioOutput(useNullDevice: false);
        var clock = new MasterClock(_audioOutput);
        _audioReaders = new AudioReaderCache(_mediaService.CachePaths);
        var mixer = new AudioMixer(_audioReaders);
        _audioFeeder = new AudioFeeder(_audioOutput, mixer, () => _session.PublishedSnapshot);
        _audioOutput.CalibrateLatency();

        _framePool = new GlobalFramePool();
        _frameResolver = new PreviewFrameResolver(
            _framePool,
            _mediaService.CachePaths,
            id => _mediaService.GetDecoderGeneration(id));
        var compositor = new Compositor();
        _playback = new PlaybackController(
            _audioOutput,
            clock,
            _audioFeeder,
            _frameResolver,
            compositor,
            () => _session.PublishedSnapshot);
    }

    private void WireGlobalExceptionHandlers()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
                HandleFatalOrUnhandled(ex, isTerminating: e.IsTerminating);
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            HandleFatalOrUnhandled(e.Exception, isTerminating: false);
            e.SetObserved();
        };

        Dispatcher.UIThread.UnhandledException += (_, e) =>
        {
            HandleFatalOrUnhandled(e.Exception, isTerminating: false);
            e.Handled = true;
        };
    }

    private void HandleFatalOrUnhandled(Exception ex, bool isTerminating)
    {
        if (_handlingCrash) return;
        _handlingCrash = true;
        try
        {
            _session?.Autosave.TryAutosaveNow(out _);
            var info = _crashService?.RecordCrash(ex, _session?.PublishedSnapshot.Document, _session?.ProjectPath);

            if (!isTerminating && ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && desktop.MainWindow is not null)
            {
                Dispatcher.UIThread.Post(async () =>
                {
                    await ShowCrashDialogAsync(desktop.MainWindow, info);
                });
            }
        }
        catch
        {
            // Never throw from the crash handler itself.
        }
        finally
        {
            _handlingCrash = false;
        }
    }

    private static async Task ShowCrashDialogAsync(Window owner, CrashRecoveryInfo? info)
    {
        var msg = info is not null
            ? $"An unexpected error occurred and your project was autosaved.\n\nLog: {info.LogPath}\n\n{info.ExceptionSummary}"
            : "An unexpected error occurred and your project was autosaved.";

        var dialog = new Window
        {
            Title = "NinjaVideo — Error Recovery",
            Width = 480,
            Height = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false
        };

        var restartBtn = new Button { Content = "Restart App", Padding = new Thickness(14, 6) };
        var continueBtn = new Button { Content = "Continue", Padding = new Thickness(14, 6) };

        restartBtn.Click += (_, _) =>
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exe))
            {
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            }
            if (Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            {
                desktop.Shutdown();
            }
        };
        continueBtn.Click += (_, _) => dialog.Close();

        dialog.Content = new StackPanel
        {
            Margin = new Thickness(16),
            Spacing = 14,
            Children =
            {
                new TextBlock { Text = msg, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { continueBtn, restartBtn }
                }
            }
        };

        await dialog.ShowDialog(owner);
    }
}
