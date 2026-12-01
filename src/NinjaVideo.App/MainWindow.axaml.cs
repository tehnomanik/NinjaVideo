using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using NinjaVideo.App.ViewModels;

namespace NinjaVideo.App;

public partial class MainWindow : Window
{
    private Point? _binDragStart;
    private MediaBinItemViewModel? _binDragItem;

    public MainWindow()
    {
        InitializeComponent();
        AddHandler(DragDrop.DropEvent, OnFileDrop);
        DragDrop.SetAllowDrop(this, true);

        Timeline.AssetDropped += (assetId, trackId, dropTime) =>
        {
            ViewModel?.InsertAssetAt(assetId, trackId, dropTime);
        };

        Timeline.SizeChanged += (_, e) =>
        {
            if (ViewModel is not null && e.NewSize.Width > 0)
                ViewModel.TimelineViewportWidth = e.NewSize.Width;
        };

        Timeline.ScrubStarted += () => ViewModel?.BeginScrub();
        Timeline.Scrubbed += t => ViewModel?.ScrubTo(t);
        Timeline.ScrubEnded += () => ViewModel?.EndScrub();

        DataContextChanged += (_, _) =>
        {
            if (ViewModel is not null)
                ViewModel.PreviewFrameInvalidated += () => PreviewImage.InvalidateVisual();
        };
    }

    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (ViewModel is null) return;
        if (FocusManager?.GetFocusedElement() is TextBox) return;

        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        bool shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        switch (e.Key)
        {
            case Key.Z when ctrl:
                ViewModel.UndoCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Y when ctrl:
                ViewModel.RedoCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.S when ctrl:
                _ = SaveAsync();
                e.Handled = true;
                break;
            case Key.O when ctrl:
                _ = OpenAsync();
                e.Handled = true;
                break;
            case Key.I when ctrl:
                _ = ImportAsync();
                e.Handled = true;
                break;
            case Key.E when ctrl:
                ViewModel.ExportPlaceholderCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.R when !ctrl:
                ViewModel.ToggleRippleCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Space when !ctrl:
                ViewModel.TogglePlayPauseCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Left:
                ViewModel.StepFrameCommand.Execute(shift ? -ViewModel.Document.Settings.Fps.NominalFpsInt : -1);
                e.Handled = true;
                break;
            case Key.Right:
                ViewModel.StepFrameCommand.Execute(shift ? ViewModel.Document.Settings.Fps.NominalFpsInt : 1);
                e.Handled = true;
                break;
            case Key.Home:
                ViewModel.SeekStartCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.End:
                ViewModel.SeekEndCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.F when !ctrl:
                ViewModel.ZoomFitCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.OemPlus:
            case Key.Add:
                ViewModel.ZoomInCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.OemMinus:
            case Key.Subtract:
                ViewModel.ZoomOutCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e) => _ = SaveAsync();
    private void OnOpenClick(object? sender, RoutedEventArgs e) => _ = OpenAsync();
    private void OnImportClick(object? sender, RoutedEventArgs e) => _ = ImportAsync();
    private void OnRelinkClick(object? sender, RoutedEventArgs e) => _ = RelinkAsync();

    private void OnMediaBinDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (ViewModel is null) return;
        if (MediaBinList.SelectedItem is MediaBinItemViewModel item)
        {
            ViewModel.InsertAssetAtPlayhead(item.AssetId);
        }
    }

    private void OnMediaBinPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var pt = e.GetCurrentPoint(MediaBinList);
        if (!pt.Properties.IsLeftButtonPressed) return;

        if ((e.Source as Control)?.DataContext is MediaBinItemViewModel item)
        {
            _binDragStart = pt.Position;
            _binDragItem = item;
        }
        else
        {
            _binDragStart = null;
            _binDragItem = null;
        }
    }

    private async void OnMediaBinPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_binDragStart is null || _binDragItem is null) return;
        var pt = e.GetCurrentPoint(MediaBinList);
        if (!pt.Properties.IsLeftButtonPressed)
        {
            _binDragStart = null;
            _binDragItem = null;
            return;
        }

        var delta = pt.Position - _binDragStart.Value;
        if (Math.Abs(delta.X) < 6 && Math.Abs(delta.Y) < 6) return;

        var item = _binDragItem;
        _binDragStart = null;
        _binDragItem = null;

        var data = new DataObject();
        data.Set("NinjaVideo.AssetId", item.AssetId.ToString("D"));
        await DragDrop.DoDragDrop(e, data, DragDropEffects.Copy);
    }

    private async Task ImportAsync()
    {
        if (ViewModel is null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import Media",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Media Files")
                {
                    Patterns = new[]
                    {
                        "*.mp4", "*.mov", "*.mkv", "*.avi", "*.webm", "*.m4v",
                        "*.wav", "*.mp3", "*.m4a", "*.aac", "*.flac", "*.ogg",
                        "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"
                    }
                },
                new FilePickerFileType("All Files") { Patterns = new[] { "*" } }
            }
        });

        var paths = files
            .Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .ToList();

        if (paths.Count > 0)
        {
            ViewModel.ImportFiles(paths);
        }
    }

    private async Task RelinkAsync()
    {
        if (ViewModel?.FirstMissingAsset is not { } missing) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = $"Relink {Path.GetFileName(missing.Asset.OriginalPath)}",
            AllowMultiple = false
        });

        string? path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            await ViewModel.RelinkAssetAsync(missing.Asset.Id, path);
        }
    }

    private async Task SaveAsync()
    {
        if (ViewModel is null) return;
        if (ViewModel.HasSavedPath)
        {
            ViewModel.SaveCurrent();
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save NinjaVideo Project",
            DefaultExtension = "nvp",
            SuggestedFileName = "project.nvp",
            FileTypeChoices = new[]
            {
                new FilePickerFileType("NinjaVideo Project") { Patterns = new[] { "*.nvp" } }
            }
        });

        string? chosen = file?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(chosen))
        {
            ViewModel.SaveToPath(chosen);
        }
    }

    private async Task OpenAsync()
    {
        if (ViewModel is null) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open NinjaVideo Project",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("NinjaVideo Project") { Patterns = new[] { "*.nvp" } }
            }
        });

        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
        {
            ViewModel.OpenFromPath(path);
        }
    }

    private void OnFileDrop(object? sender, DragEventArgs e)
    {
        if (ViewModel is null) return;
        if (e.Data.Contains("NinjaVideo.AssetId")) return;

        var files = e.Data.GetFiles();
        if (files is null) return;

        var paths = files
            .Select(f => f.TryGetLocalPath())
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Cast<string>()
            .ToList();

        if (paths.Count == 0) return;

        string? nvp = paths.FirstOrDefault(p => p.EndsWith(".nvp", StringComparison.OrdinalIgnoreCase));
        if (nvp is not null && paths.Count == 1)
        {
            ViewModel.OpenFromPath(nvp);
            return;
        }

        ViewModel.ImportFiles(paths.Where(p => !p.EndsWith(".nvp", StringComparison.OrdinalIgnoreCase)));
    }
}
