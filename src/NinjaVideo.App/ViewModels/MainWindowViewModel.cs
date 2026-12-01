using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NinjaVideo.Core;

namespace NinjaVideo.App.ViewModels;

public sealed partial class TrackHeaderViewModel : ObservableObject
{
    public TrackHeaderViewModel(Track track, Action<Track> onMuteToggle, Action<Track> onLockToggle)
    {
        Track = track;
        _onMuteToggle = onMuteToggle;
        _onLockToggle = onLockToggle;
    }

    private readonly Action<Track> _onMuteToggle;
    private readonly Action<Track> _onLockToggle;

    public Track Track { get; }
    public string Name => Track.Name;
    public int HeightPx => Track.HeightPx;
    public bool IsMuted => Track.Muted;
    public bool IsLocked => Track.Locked;
    public string KindBadge => Track.Kind == TrackKind.Video ? "V" : "A";

    [RelayCommand]
    private void ToggleMute() => _onMuteToggle(Track);

    [RelayCommand]
    private void ToggleLock() => _onLockToggle(Track);
}

public sealed partial class MainWindowViewModel : ObservableObject
{
    private readonly ProjectSession _session;
    private readonly CrashRecoveryService _crashRecovery;
    private CrashRecoveryInfo? _pendingRecovery;

    [ObservableProperty]
    private TimelineDocument _document;

    [ObservableProperty]
    private TimeCode _playhead = TimeCode.Zero;

    [ObservableProperty]
    private double _pixelsPerFrame = 2.0;

    [ObservableProperty]
    private double _scrollOffsetSeconds;

    [ObservableProperty]
    private bool _isRippleMode;

    [ObservableProperty]
    private bool _isSnapEnabled = true;

    [ObservableProperty]
    private bool _isPlaying;

    [ObservableProperty]
    private double _masterVolume = 1.0;

    [ObservableProperty]
    private bool _isInspectorVisible = true;

    [ObservableProperty]
    private string _binSearchText = string.Empty;

    [ObservableProperty]
    private string _statusMessage = "Ready";

    [ObservableProperty]
    private string? _toastMessage;

    [ObservableProperty]
    private double _coldStartMs;

    [ObservableProperty]
    private bool _hasPendingRecovery;

    [ObservableProperty]
    private string _recoverySummary = string.Empty;

    private CancellationTokenSource? _toastCts;

    public ObservableCollection<TrackHeaderViewModel> TrackHeaders { get; } = new();

    public MainWindowViewModel(
        ProjectSession session,
        CrashRecoveryService crashRecovery,
        CrashRecoveryInfo? pendingRecovery = null)
    {
        _session = session;
        _crashRecovery = crashRecovery;
        _pendingRecovery = pendingRecovery;
        _document = session.Document;

        if (pendingRecovery is not null)
        {
            HasPendingRecovery = true;
            RecoverySummary = $"Recovered unsaved state from {pendingRecovery.TimestampUtc.ToLocalTime():HH:mm:ss} ({pendingRecovery.ExceptionSummary})";
        }

        _session.StateChanged += OnSessionStateChanged;
        _session.Autosave.Autosaved += path =>
            Dispatcher.UIThread.Post(() => StatusMessage = $"Autosaved ({DateTime.Now:HH:mm:ss})");

        RebuildTrackHeaders();
    }

    public string WindowTitle
    {
        get
        {
            string name = _session.ProjectPath is not null
                ? Path.GetFileName(_session.ProjectPath)
                : "Untitled Project";
            string dirty = _session.IsDirty ? "*" : string.Empty;
            return $"{name}{dirty} — NinjaVideo";
        }
    }

    public string PlayheadTimecode => Playhead.ToTimecodeString(Document.Settings.Fps);
    public string PlayheadFramesText => $"Frame {Playhead.TotalFrames(Document.Settings.Fps)}";
    public string ProjectFpsText => $"{Document.Settings.Fps.ToDouble():0.##} fps";
    public string ProjectResolutionText => $"{Document.Settings.Width} × {Document.Settings.Height}";
    public string ProjectAudioText => $"{Document.Settings.SampleRate:N0} Hz stereo";
    public string ProjectDurationText => Document.TotalDuration.ToTimecodeString(Document.Settings.Fps);
    public string UndoLabel => _session.Commands.CanUndo ? $"Undo ({_session.Commands.UndoTitle})" : "Undo";
    public string RedoLabel => _session.Commands.CanRedo ? $"Redo ({_session.Commands.RedoTitle})" : "Redo";
    public bool CanUndo => _session.Commands.CanUndo;
    public bool CanRedo => _session.Commands.CanRedo;
    public string ColdStartText => ColdStartMs > 0 ? $"Start: {ColdStartMs:0} ms" : string.Empty;

    partial void OnPlayheadChanged(TimeCode value)
    {
        OnPropertyChanged(nameof(PlayheadTimecode));
        OnPropertyChanged(nameof(PlayheadFramesText));
    }

    partial void OnColdStartMsChanged(double value)
    {
        OnPropertyChanged(nameof(ColdStartText));
    }

    private void OnSessionStateChanged()
    {
        Document = _session.Document;
        RebuildTrackHeaders();
        NotifyCalculatedProperties();
    }

    private void NotifyCalculatedProperties()
    {
        OnPropertyChanged(nameof(WindowTitle));
        OnPropertyChanged(nameof(PlayheadTimecode));
        OnPropertyChanged(nameof(PlayheadFramesText));
        OnPropertyChanged(nameof(ProjectFpsText));
        OnPropertyChanged(nameof(ProjectResolutionText));
        OnPropertyChanged(nameof(ProjectAudioText));
        OnPropertyChanged(nameof(ProjectDurationText));
        OnPropertyChanged(nameof(UndoLabel));
        OnPropertyChanged(nameof(RedoLabel));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    private void RebuildTrackHeaders()
    {
        TrackHeaders.Clear();
        foreach (var track in Document.Tracks)
        {
            TrackHeaders.Add(new TrackHeaderViewModel(
                track,
                t => _session.Commands.Execute(new SetTrackPropsCommand(t.Id, t.Gain, !t.Muted, t.Locked, t.HeightPx)),
                t => _session.Commands.Execute(new SetTrackPropsCommand(t.Id, t.Gain, t.Muted, !t.Locked, t.HeightPx))));
        }
    }

    public void SaveCurrent()
    {
        _session.SaveProject();
        string name = Path.GetFileName(_session.ProjectPath ?? "project.nvp");
        StatusMessage = $"Saved {name}";
        ShowToast($"Saved {name}");
    }

    public void SaveToPath(string path)
    {
        _session.SaveProject(path);
        StatusMessage = $"Saved {Path.GetFileName(path)}";
        ShowToast($"Saved {Path.GetFileName(path)}");
    }

    public bool HasSavedPath => !string.IsNullOrWhiteSpace(_session.ProjectPath);

    public void OpenFromPath(string path)
    {
        var result = _session.OpenProject(path);
        Playhead = TimeCode.Zero;
        if (!string.IsNullOrWhiteSpace(result.Warning))
        {
            StatusMessage = $"Opened {Path.GetFileName(result.LoadedFrom)} (journal reset)";
            ShowToast(result.Warning);
        }
        else if (result.ReplayedCommands > 0)
        {
            StatusMessage = $"Opened {Path.GetFileName(path)} (+{result.ReplayedCommands} journaled ops)";
            ShowToast($"Recovered {result.ReplayedCommands} edit(s) from crash journal");
        }
        else
        {
            StatusMessage = $"Opened {Path.GetFileName(result.LoadedFrom)}";
        }
    }

    [RelayCommand]
    private void NewProject()
    {
        _session.NewProject();
        Playhead = TimeCode.Zero;
        ScrollOffsetSeconds = 0;
        StatusMessage = "New project created";
    }

    [RelayCommand]
    private void Undo()
    {
        if (!_session.Commands.CanUndo) return;
        _session.Commands.Undo();
        StatusMessage = "Undone";
    }

    [RelayCommand]
    private void Redo()
    {
        if (!_session.Commands.CanRedo) return;
        _session.Commands.Redo();
        StatusMessage = "Redone";
    }

    [RelayCommand]
    private void AddVideoTrack()
    {
        int count = Document.Tracks.Count(t => t.Kind == TrackKind.Video);
        if (count >= 4)
        {
            ShowToast("v1 UI supports up to 4 video tracks");
            return;
        }
        var track = new Track(Guid.NewGuid(), TrackKind.Video, $"V{count + 1}", 1.0, false, false, 72);
        _session.Commands.Execute(new AddTrackCommand(track));
    }

    [RelayCommand]
    private void AddAudioTrack()
    {
        int count = Document.Tracks.Count(t => t.Kind == TrackKind.Audio);
        if (count >= 4)
        {
            ShowToast("v1 UI supports up to 4 audio tracks");
            return;
        }
        var track = new Track(Guid.NewGuid(), TrackKind.Audio, $"A{count + 1}", 1.0, false, false, 56);
        _session.Commands.Execute(new AddTrackCommand(track));
    }

    [RelayCommand]
    private void ToggleRipple() => IsRippleMode = !IsRippleMode;

    [RelayCommand]
    private void ToggleSnap() => IsSnapEnabled = !IsSnapEnabled;

    [RelayCommand]
    private void ToggleInspector() => IsInspectorVisible = !IsInspectorVisible;

    [RelayCommand]
    private void TogglePlayPause()
    {
        IsPlaying = !IsPlaying;
        if (IsPlaying)
            ShowToast("Playback engine activates in M2");
    }

    [RelayCommand]
    private void StepFrame(int deltaFrames)
    {
        var step = TimeCode.FromFrames(deltaFrames, Document.Settings.Fps);
        Playhead = TimeCode.Max(TimeCode.Zero, Playhead + step);
    }

    [RelayCommand]
    private void SeekStart() => Playhead = TimeCode.Zero;

    [RelayCommand]
    private void SeekEnd() => Playhead = Document.TotalDuration;

    [RelayCommand]
    private void ZoomIn() => PixelsPerFrame = Math.Clamp(PixelsPerFrame * 1.25, 0.02, 8.0);

    [RelayCommand]
    private void ZoomOut() => PixelsPerFrame = Math.Clamp(PixelsPerFrame / 1.25, 0.02, 8.0);

    [RelayCommand]
    private void ZoomFit()
    {
        PixelsPerFrame = 2.0;
        ScrollOffsetSeconds = 0.0;
    }

    [RelayCommand]
    private void ImportPlaceholder() => ShowToast("Media import pipeline activates in M1");

    [RelayCommand]
    private void ExportPlaceholder() => ShowToast("Export pipeline activates in M5");

    [RelayCommand]
    private void RestoreCrashRecovery()
    {
        if (_pendingRecovery is null) return;
        var doc = _crashRecovery.LoadRecoveryDocument(_pendingRecovery);
        if (doc is not null)
        {
            _session.RestoreFromRecovery(doc, _pendingRecovery.OriginalProjectPath);
            ShowToast("Restored project from crash recovery snapshot");
        }
        _crashRecovery.ClearPendingRecovery();
        _pendingRecovery = null;
        HasPendingRecovery = false;
    }

    [RelayCommand]
    private void DismissCrashRecovery()
    {
        _crashRecovery.ClearPendingRecovery();
        _pendingRecovery = null;
        HasPendingRecovery = false;
    }

    public void ShowToast(string message)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();
        var token = _toastCts.Token;

        ToastMessage = message;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(3200, token);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!token.IsCancellationRequested)
                        ToastMessage = null;
                });
            }
            catch (OperationCanceledException)
            {
            }
        }, token);
    }
}
