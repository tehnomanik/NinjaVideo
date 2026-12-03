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
    private Compositor? _compositor;
    private PlaybackController? _playback;
    private readonly object _engineLifecycleLock = new();
    private bool _shuttingDown;
    private bool _handlingCrash;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        WireGlobalExceptionHandlers();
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
                    var pb = InitializePlaybackEngine();
                    if (pb is not null)
                    {
                        Dispatcher.UIThread.Post(() =>
                        {
                            lock (_engineLifecycleLock)
                            {
                                if (_shuttingDown) return;
                            }
                            vm.AttachPlayback(pb, (assetId, fp, origPath) =>
                            {
                                _frameResolver?.ReleaseAsset(assetId, origPath);
                                if (!string.IsNullOrWhiteSpace(fp))
                                    _audioReaders?.InvalidateAsset(fp);
                            });
                        });
                    }
                });
            };

            desktop.MainWindow = mainWindow;
            desktop.ShutdownRequested += (_, _) => ShutdownServices();
            desktop.Exit += (_, _) => ShutdownServices();
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void ShutdownServices()
    {
        PlaybackController? playback;
        Compositor? compositor;
        PreviewFrameResolver? resolver;
        GlobalFramePool? pool;
        AudioFeeder? feeder;
        AudioReaderCache? readers;
        MiniaudioOutput? audioOut;
        MediaImportService? media;
        ProjectSession? session;

        lock (_engineLifecycleLock)
        {
            _shuttingDown = true;
            playback = Interlocked.Exchange(ref _playback, null);
            compositor = Interlocked.Exchange(ref _compositor, null);
            resolver = Interlocked.Exchange(ref _frameResolver, null);
            pool = Interlocked.Exchange(ref _framePool, null);
            feeder = Interlocked.Exchange(ref _audioFeeder, null);
            readers = Interlocked.Exchange(ref _audioReaders, null);
            audioOut = Interlocked.Exchange(ref _audioOutput, null);
            media = Interlocked.Exchange(ref _mediaService, null);
            session = Interlocked.Exchange(ref _session, null);
        }

        playback?.Dispose();
        compositor?.Dispose();
        resolver?.Dispose();
        pool?.Dispose();
        feeder?.Dispose();
        readers?.Dispose();
        audioOut?.Dispose();
        media?.Dispose();
        session?.Dispose();
    }

    private PlaybackController? InitializePlaybackEngine()
    {
        ProjectSession? session;
        MediaImportService? mediaService;
        lock (_engineLifecycleLock)
        {
            if (_shuttingDown) return null;
            session = _session;
            mediaService = _mediaService;
        }
        if (session is null || mediaService is null) return null;

        mediaService.WarmHardwareProbeInBackground();
        var audioOutput = new MiniaudioOutput(useNullDevice: false);
        var clock = new MasterClock(audioOutput);
        var audioReaders = new AudioReaderCache(mediaService.CachePaths);
        var mixer = new AudioMixer(audioReaders);
        var audioFeeder = new AudioFeeder(audioOutput, mixer, () => session.PublishedSnapshot);
        audioOutput.CalibrateLatency();

        var framePool = new GlobalFramePool();
        var frameResolver = new PreviewFrameResolver(
            framePool,
            mediaService.CachePaths,
            id => mediaService.GetDecoderGeneration(id));
        var compositor = new Compositor();
        var playback = new PlaybackController(
            audioOutput,
            clock,
            audioFeeder,
            frameResolver,
            compositor,
            () => session.PublishedSnapshot);

        lock (_engineLifecycleLock)
        {
            if (_shuttingDown)
            {
                playback.Dispose();
                compositor.Dispose();
                frameResolver.Dispose();
                framePool.Dispose();
                audioFeeder.Dispose();
                audioReaders.Dispose();
                audioOutput.Dispose();
                return null;
            }

            _audioOutput = audioOutput;
            _audioReaders = audioReaders;
            _audioFeeder = audioFeeder;
            _framePool = framePool;
            _frameResolver = frameResolver;
            _compositor = compositor;
            _playback = playback;
            return playback;
        }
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
